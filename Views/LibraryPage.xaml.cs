using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using MusicPlayer.Models;
using MusicPlayer.Services;

namespace MusicPlayer.Views
{
    /// <summary>音楽ライブラリ（曲 / アルバム / アーティスト）。形式フィルタと検索で絞り込む。</summary>
    public sealed partial class LibraryPage : Page
    {
        private readonly AppState _state = App.Runtime.AppState;
        private bool _initializing;

        // 現在の絞り込み結果（右クリックの「再生」で一覧の続きを再生するのに使う）
        private List<Track> _visibleTracks = new();

        /// <summary>曲一覧から再生しているとき、再生中の曲の行を選ぶ（ほかのページから戻ってきたときも青い線を出す）。</summary>
        private readonly NowPlayingSelection? _nowPlaying;

        public LibraryPage()
        {
            InitializeComponent();
            A11y.Label(RescanButton, Strings.Get("Library_Rescan"));
            TrackMenu.Attach(SongsList, this, () => _visibleTracks, o => o as Track, () => PlaybackSources.LibrarySongs);
            _nowPlaying = new NowPlayingSelection(this, SongsList, () => PlaybackSources.LibrarySongs, () => _visibleTracks, o => o as Track);
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _state.Library.Changed += Library_Changed;
            _state.Library.ScanStateChanged += UpdateScanState;

            _initializing = true;
            ViewSelector.SelectedItem = _state.Settings.LibraryView switch
            {
                "Songs" => SongsTab,
                "Artists" => ArtistsTab,
                _ => AlbumsTab
            };
            _initializing = false;

            RefreshFormatCombo();
            AttachSortMenu();
            ApplyFilter();
            UpdateScanState();
            // アルバム・アーティストを開いて「戻る」で帰ってきたら、開く前のスクロール位置に戻す
            ScrollMemory.Restore(this, e, null, CurrentView, CurrentList);
        }

        /// <summary>今表示している一覧（曲／アルバム／アーティスト）。</summary>
        private ListViewBase CurrentList => CurrentView switch
        {
            "Songs" => SongsList,
            "Artists" => ArtistsGrid,
            _ => AlbumsGrid
        };

        // ───────── 並べ替え ─────────

        /// <summary>一覧ごとに選べる並べ替えの基準。</summary>
        private static readonly SortKey[] AlbumKeys = { SortKey.Name, SortKey.Artist, SortKey.Year, SortKey.Added };
        private static readonly SortKey[] ArtistKeys = { SortKey.Name, SortKey.Added };

        /// <summary>曲一覧の見出し（押して並べ替え）。</summary>
        private SortHeader? _songsHeader;

        /// <summary>
        /// 表示中の一覧に合わせて、上部の並べ替えメニューを作り直す。
        /// 曲は見出しを押して並べ替えるので、曲を表示中は上部のボタンを隠す。
        /// </summary>
        private void AttachSortMenu()
        {
            var settings = _state.Settings;
            _songsHeader ??= new SortHeader(SongsHeader, () => settings.SongsSort, s =>
            {
                settings.SongsSort = s;
                SortChanged();
                ListScroll.ToTop(SongsList); // 並べ替えたら一番上から見せる
            });
            SortButton.Visibility = CurrentView == "Songs" ? Visibility.Collapsed : Visibility.Visible;
            switch (CurrentView)
            {
                case "Songs":
                    break;
                case "Artists":
                    SortMenu.Attach(SortButton, ArtistKeys, false, () => settings.ArtistsSort, s => { settings.ArtistsSort = s; SortChanged(); });
                    break;
                default:
                    SortMenu.Attach(SortButton, AlbumKeys, false, () => settings.AlbumsSort, s => { settings.AlbumsSort = s; SortChanged(); });
                    break;
            }
        }

        private void SortChanged()
        {
            _state.Settings.Save();
            ApplyFilter();
        }

        /// <summary>
        /// 実際に使う形式フィルタ。形式が 1 種類しか無いとき（フィルタを隠しているとき）や、
        /// 保存してある形式がもうライブラリに無いときは「すべて」扱いにする。
        /// </summary>
        private string EffectiveFormat
        {
            get
            {
                string f = _state.Settings.LibraryFormatFilter;
                var formats = _state.Library.Formats;
                return formats.Count >= 2 && formats.Contains(f) ? f : "";
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            ScrollMemory.Save(this, null, CurrentView, CurrentList);
            SaveScrollHeader();
            // キャッシュされたページでも、表示していない間は更新を受けない（無駄な再描画を避ける）
            _state.Library.Changed -= Library_Changed;
            _state.Library.ScanStateChanged -= UpdateScanState;
        }

        private void Library_Changed()
        {
            RefreshFormatCombo();
            ApplyFilter();
        }

        /// <summary>形式フィルタの選択肢（すべて + ライブラリにある形式）を作り直す。</summary>
        private void RefreshFormatCombo()
        {
            _initializing = true;
            FormatCombo.Items.Clear();
            FormatCombo.Items.Add(Strings.Get("Library_AllFormats"));
            foreach (string f in _state.Library.Formats)
                FormatCombo.Items.Add(f);

            int index = _state.Library.Formats.ToList().IndexOf(_state.Settings.LibraryFormatFilter);
            FormatCombo.SelectedIndex = index >= 0 ? index + 1 : 0;
            // 形式が混ざっているとき（2 種類以上）だけ表示する。1 種類なら絞る意味が無いので隠す
            FormatCombo.Visibility = _state.Library.Formats.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
            _initializing = false;
        }

        private string CurrentView => (ViewSelector.SelectedItem as SelectorBarItem)?.Tag as string ?? "Albums";

        /// <summary>形式フィルタと検索語で絞り込み、選択中のビューだけ表示する。</summary>
        private void ApplyFilter()
        {
            string format = EffectiveFormat;
            string query = SearchBox.Text.Trim();
            var settings = _state.Settings;

            bool Match(string s) => s.Contains(query, StringComparison.CurrentCultureIgnoreCase);
            bool TrackMatches(Track t) =>
                (format.Length == 0 || t.Format == format)
                && (query.Length == 0 || Match(t.DisplayTitle) || Match(t.DisplayArtist) || Match(t.DisplayAlbum));

            string view = CurrentView;
            SongsPanel.Visibility = view == "Songs" ? Visibility.Visible : Visibility.Collapsed;
            AlbumsGrid.Visibility = view == "Albums" ? Visibility.Visible : Visibility.Collapsed;
            ArtistsGrid.Visibility = view == "Artists" ? Visibility.Visible : Visibility.Collapsed;

            int count;
            switch (view)
            {
                case "Songs":
                    _visibleTracks = SortService.Sort(_state.Library.Tracks.Where(TrackMatches), settings.SongsSort);
                    _songsHeader?.Refresh();
                    SongsList.ItemsSource = _visibleTracks;
                    // 一覧を作り直すと選択が消えるので、曲一覧から再生中なら再生中の曲を選び直す（XAML 読み込み中はまだ null）
                    _nowPlaying?.Refresh();
                    count = _visibleTracks.Count;
                    break;
                case "Artists":
                    var artistSort = Supported(settings.ArtistsSort, ArtistKeys);
                    var artists = SortService.Sort(_state.Library.Artists
                        .Where(a => a.Tracks.Any(t => format.Length == 0 || t.Format == format))
                        .Where(a => query.Length == 0 || Match(a.Name)), artistSort);
                    // 並べた順のまま、頭文字（追加日順なら年月）ごとの見出しで区切って表示する
                    ArtistsGrid.ItemsSource = Grouped(SortService.GroupConsecutive(artists, a => SortService.HeaderOf(a, artistSort)));
                    count = artists.Count;
                    break;
                default:
                    var albumSort = Supported(settings.AlbumsSort, AlbumKeys);
                    var albums = SortService.Sort(_state.Library.Albums
                        .Where(a => format.Length == 0 || a.Format == format)
                        .Where(a => query.Length == 0 || Match(a.Title) || Match(a.Artist)), albumSort);
                    AlbumsGrid.ItemsSource = Grouped(SortService.GroupConsecutive(albums, a => SortService.HeaderOf(a, albumSort)));
                    count = albums.Count;
                    break;
            }

            EmptyText.Visibility = count == 0 && !_state.Library.IsScanning ? Visibility.Visible : Visibility.Collapsed;
            if (count > 0)
                RestoreStartupScroll();
        }

        // ───────── 起動時のスクロール位置（読みの見出し単位） ─────────

        /// <summary>
        /// 起動後にまだ戻していない、前回一番上に見えていた見出し（null = 戻し済み・戻さない）。
        /// キャッシュの読み込み前は一覧が空なので、最初に項目が入ったときに 1 回だけ戻す。
        /// </summary>
        private string? _pendingScrollHeader = StartupScrollHeader();

        /// <summary>保存してある見出しを、保存したときと同じタブを開いたときだけ使う。</summary>
        private static string? StartupScrollHeader()
        {
            var s = App.Runtime.Settings;
            return s.LibraryScrollHeader.Length > 0 && s.LibraryScrollView == s.LibraryView ? s.LibraryScrollHeader : null;
        }

        /// <summary>
        /// 今の一覧で一番上に見えている項目の見出しを設定に入れる（保存は終了時）。
        /// アルバム・アーティストは一覧の見出しと同じ区切り、曲は名前・アーティスト・アルバム順のときの頭文字。
        /// 起動直後の位置を戻す前（まだ一覧が空など）は、前回の値をそのまま残す。
        /// </summary>
        public void SaveScrollHeader()
        {
            if (_pendingScrollHeader != null)
                return;
            var list = CurrentList;
            int first = list.ItemsPanelRoot switch
            {
                ItemsStackPanel stack => stack.FirstVisibleIndex,
                ItemsWrapGrid grid => grid.FirstVisibleIndex,
                _ => -1
            };
            string header = first >= 0 && first < list.Items.Count ? HeaderOf(list.Items[first]) ?? "" : "";
            _state.Settings.LibraryScrollHeader = header;
            _state.Settings.LibraryScrollView = CurrentView;
        }

        /// <summary>前回の見出しを持つ最初の項目が一番上に来るようにスクロールする（起動後に 1 回だけ）。</summary>
        private void RestoreStartupScroll()
        {
            if (_pendingScrollHeader is not { } header)
                return;
            _pendingScrollHeader = null;

            var list = CurrentList;
            object? target = list.Items.FirstOrDefault(item => HeaderOf(item) == header);
            if (target == null)
                return;
            // 一覧の配置が終わってから動かす（ItemsSource を入れた直後はまだ行が無い）
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => list.ScrollIntoView(target, ScrollIntoViewAlignment.Leading));
        }

        /// <summary>一覧の項目の見出し（並べ替えの区切りと同じもの）。見出しを決められない並べ方なら null。</summary>
        private string? HeaderOf(object item)
        {
            var settings = _state.Settings;
            switch (item)
            {
                case Album album:
                    return SortService.HeaderOf(album, Supported(settings.AlbumsSort, AlbumKeys));
                case Artist artist:
                    return SortService.HeaderOf(artist, Supported(settings.ArtistsSort, ArtistKeys));
                case Track t:
                    var spec = settings.SongsSort;
                    var mode = spec.NameMode ?? SortService.Mode;
                    return spec.Key switch
                    {
                        SortKey.Name => SortService.NameHeaderOf(t.DisplayTitle, t.TitleReading, mode),
                        SortKey.Artist => SortService.NameHeaderOf(t.DisplayArtist, t.ArtistReading, mode),
                        SortKey.Album => SortService.NameHeaderOf(t.DisplayAlbum, t.AlbumReading, mode),
                        _ => null // 年・追加日などは見出しが無いので、位置は戻さない
                    };
                default:
                    return null;
            }
        }

        /// <summary>見出し付きのグループ一覧を GridView に渡せる形（グループ化した CollectionView）にする。</summary>
        internal static object Grouped<T>(List<ItemGroup<T>> groups) =>
            new Microsoft.UI.Xaml.Data.CollectionViewSource { IsSourceGrouped = true, Source = groups }.View;

        /// <summary>その一覧で選べない基準（例: アーティスト一覧で「年」）が保存されていたら名前順にする。</summary>
        private static SortSpec Supported(SortSpec spec, SortKey[] keys) =>
            keys.Contains(spec.Key) ? spec : new SortSpec { Descending = spec.Descending, NameMode = spec.NameMode };

        private void UpdateScanState()
        {
            var lib = _state.Library;
            ScanPanel.Visibility = lib.IsScanning ? Visibility.Visible : Visibility.Collapsed;
            ScanText.Text = Strings.Format("Library_Scanning", lib.ScanProcessed);
            RescanButton.IsEnabled = !lib.IsScanning;
        }

        private void ViewSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (_initializing)
                return;

            _state.Settings.LibraryView = CurrentView;
            _state.Settings.Save();
            // 起動時の位置を戻す前にタブを替えたら、もう戻さない（保存した見出しは前のタブのもの）
            _pendingScrollHeader = null;
            AttachSortMenu();
            ApplyFilter();
        }

        private void FormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || FormatCombo.SelectedIndex < 0)
                return;

            _state.Settings.LibraryFormatFilter = FormatCombo.SelectedIndex > 0 ? (string)FormatCombo.SelectedItem : "";
            _state.Settings.Save();
            ApplyFilter();
        }

        private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                ApplyFilter();
        }

        private void RescanButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => RescanButton_ClickAsync(sender, e), XamlRoot, "RescanButton_Click");

        private async Task RescanButton_ClickAsync(object sender, RoutedEventArgs e) => await _state.Library.ScanAsync();

        /// <summary>今表示中の絞り込み結果に含まれる全曲をシャッフル再生する。</summary>
        private void ShuffleAllButton_Click(object sender, RoutedEventArgs e)
        {
            string format = EffectiveFormat;
            var tracks = _state.Library.Tracks.Where(t => format.Length == 0 || t.Format == format).ToList();
            // 曲一覧に並ぶ曲の再生なので、再生元は曲一覧にする（曲一覧に切り替えると再生中の曲に青い線が出る）
            _state.Playback.PlayTracks(tracks, 0, shuffle: true, sourceKey: PlaybackSources.LibrarySongs);
        }

        private void SongsList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is Track track)
                _state.Playback.PlayTracks(_visibleTracks, _visibleTracks.IndexOf(track), sourceKey: PlaybackSources.LibrarySongs);
        }

        private void AlbumsGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is Album album)
                Frame.Navigate(typeof(AlbumDetailPage), album);
        }

        /// <summary>画面に入ったタイルのジャケットだけ読み込む（全アルバム分を一度に読まない）。</summary>
        private void AlbumsGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (!args.InRecycleQueue && args.Item is Album album)
                _ = album.EnsureCoverAsync();
        }

        private void AlbumsGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is Album album)
            {
                // 再生元はそのアルバム（アルバムを開くと再生中の曲に青い線が出る）
                TrackMenu.Create(this, () => album.Tracks, sourceKey: () => PlaybackSources.Album(album))
                    .ShowAt(AlbumsGrid, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(AlbumsGrid) });
                e.Handled = true;
            }
        }

        private void ArtistsGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is Artist artist)
                Frame.Navigate(typeof(ArtistDetailPage), artist);
        }

        private void ArtistsGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is Artist artist)
            {
                TrackMenu.Create(this, () => artist.Tracks, sourceKey: () => PlaybackSources.Artist(artist))
                    .ShowAt(ArtistsGrid, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = e.GetPosition(ArtistsGrid) });
                e.Handled = true;
            }
        }

        // ───────── アーティスト名・アルバム名のリンク ─────────

        /// <summary>行のアーティスト名を押したら、そのアーティストのページへ。</summary>
        private void ArtistLink_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is Track item)
                LibraryNavigation.GoToArtist(Frame, item);
        }

        /// <summary>行のアルバム名を押したら、そのアルバムのページへ。</summary>
        private void AlbumLink_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is Track item)
                LibraryNavigation.GoToAlbum(Frame, item);
        }
    }
}
