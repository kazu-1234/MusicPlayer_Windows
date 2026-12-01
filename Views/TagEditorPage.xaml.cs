using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using MusicPlayer.Controls;
using MusicPlayer.Models;
using MusicPlayer.Services;
using Windows.Storage.Streams;

namespace MusicPlayer.Views
{
    /// <summary>アートをどうするか。Keep = 今のアートのまま / Replace = 新しい画像に替える / Remove = 消す。</summary>
    public enum TagCoverChange { Keep, Replace, Remove }

    /// <summary>
    /// タグ編集の曲一覧の 1 行（1 ファイル）。
    /// 全項目の「編集中の値」を曲ごとに持つ（左の欄でまとめて変えても、1 曲だけ変えても、ここに入る）。
    /// 保存すると、この値をそのままファイルに書く。読み込んだときの値と比べて、保存していない変更があるかも分かる。
    /// </summary>
    public sealed class TagFileItem : INotifyPropertyChanged
    {
        public TagFileItem(string path) => Path = path;

        public string Path { get; }
        public string FileName => System.IO.Path.GetFileName(Path);

        /// <summary>ファイルから読んだタグ（読み込み前は null）。曲名の読み（TitleSort）はここに持つ。</summary>
        public Track? Tags { get; set; }

        /// <summary>CD の目次（WM/MCDI）。画面には出さないが、CD 取り込みと同じ項目なので保存時にそのまま書き戻す。</summary>
        public string CdToc { get; set; } = "";

        private bool _isSelected = true;
        /// <summary>チェック（保存とまとめて編集の対象）。追加した曲は最初からチェックする。</summary>
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                    return;
                _isSelected = value;
                Notify(nameof(IsSelected));
            }
        }

        // ───────── 編集中の値（数値の項目も入力のまま文字で持つ） ─────────

        private string _numberText = "", _title = "", _artist = "", _album = "", _albumArtist = "", _yearText = "",
                       _genre = "", _discText = "", _discCountText = "", _artistSort = "", _albumSort = "";

        public string NumberText { get => _numberText; set => Set(ref _numberText, value); }
        public string Title { get => _title; set => Set(ref _title, value); }
        public string Artist { get => _artist; set => Set(ref _artist, value); }
        public string Album { get => _album; set => Set(ref _album, value); }
        public string AlbumArtist { get => _albumArtist; set => Set(ref _albumArtist, value); }
        public string YearText { get => _yearText; set => Set(ref _yearText, value); }
        public string Genre { get => _genre; set => Set(ref _genre, value); }
        public string DiscText { get => _discText; set => Set(ref _discText, value); }
        public string DiscCountText { get => _discCountText; set => Set(ref _discCountText, value); }
        public string ArtistSort { get => _artistSort; set => Set(ref _artistSort, value); }
        public string AlbumSort { get => _albumSort; set => Set(ref _albumSort, value); }

        // ───────── アート（曲ごと） ─────────

        public TagCoverChange CoverAction { get; private set; }

        /// <summary>Replace のときに入れる画像（元のまま。縮めるのは保存のとき）。</summary>
        public byte[]? NewCover { get; private set; }

        /// <summary>Replace のときに埋め込む大きさ（0 = 上限の大きさ。長辺 EmbeddedCoverMaxSize まで）。</summary>
        public uint CoverWidth { get; private set; }
        public uint CoverHeight { get; private set; }

        public void SetCover(TagCoverChange action, byte[]? image = null, uint width = 0, uint height = 0)
        {
            CoverAction = action;
            NewCover = action == TagCoverChange.Replace ? image : null;
            CoverWidth = width;
            CoverHeight = height;
            UpdateDirty();
        }

        // ───────── 保存していない変更 ─────────

        /// <summary>読み込んだ（保存した）ときの値。今の値と比べて変更があるかを判定する。</summary>
        private string _loaded = "";
        private bool _dirty;

        /// <summary>タグを読み込んだ・保存したとき。今の値を「変更なし」の基準にし、アートの変更も取り消す。</summary>
        public void MarkLoaded()
        {
            _loaded = Snapshot();
            SetCover(TagCoverChange.Keep);
            UpdateDirty();
        }

        public bool IsDirty => _dirty;
        public Visibility DirtyVisibility => _dirty ? Visibility.Visible : Visibility.Collapsed;
        public string DirtyToolTip => Strings.Get("Tag_Unsaved");

        /// <summary>全項目を 1 つの文字列にまとめる（区切りは入力に出てこない制御文字 U+001F）。</summary>
        private string Snapshot() => string.Join('\u001F', _numberText, _title, _artist, _album, _albumArtist, _yearText,
            _genre, _discText, _discCountText, _artistSort, _albumSort);

        private void UpdateDirty()
        {
            bool dirty = Tags != null && (CoverAction != TagCoverChange.Keep || Snapshot() != _loaded);
            if (dirty == _dirty)
                return;
            _dirty = dirty;
            Notify(nameof(IsDirty));
            Notify(nameof(DirtyVisibility));
        }

        private void Set(ref string field, string value, [CallerMemberName] string name = "")
        {
            if (field == value)
                return;
            field = value;
            Notify(name);
            UpdateDirty();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// タグ編集（画面の形とタグの書き方は CD 取り込みと同じ）。
    /// - 左の欄は「編集の対象」の曲の値を出して編集する。右で行を選んでいなければチェックした曲をまとめて、
    ///   行を選んでいればその 1 曲だけが対象。今どちらかは左の上の見出しに出す。
    /// - 左の欄で値が曲ごとに違うものは空欄＋「(複数の値)」。空欄のままなら曲ごとの値のまま。× で対象の曲からその項目を消す。
    /// - 変えた値は曲ごと（TagFileItem）に入り、「保存」でチェックした曲（と選んでいる 1 曲）に書く。
    ///   CD 取り込みと同じ項目・同じ形だけをファイルに書く（TagService.WriteLikeRip）。それ以外のタグは消える。
    ///   読み（並べ替え用）はファイルには書かず、アプリのデータとして持つ（ReadingOverrides）。
    /// - 再生中の曲も保存できる（保存の間だけ再生側がファイルを手放す。PlaybackService.RunWithFilesReleasedAsync）。
    /// </summary>
    public sealed partial class TagEditorPage : Page
    {
        private readonly AppState _state = App.Runtime.AppState;
        private readonly ObservableCollection<TagFileItem> _files = new();

        /// <summary>左の入力欄 1 つ分。曲ごとの値の読み書きと、表示したときの値・バラバラだったかを持つ。</summary>
        private sealed class Field
        {
            public Field(TextBox box, Func<TagFileItem, string> get, Action<TagFileItem, string> set)
            {
                Box = box;
                Get = get;
                Set = set;
            }

            public TextBox Box { get; }
            public Func<TagFileItem, string> Get { get; }
            public Action<TagFileItem, string> Set { get; }

            /// <summary>表示した値（全曲共通の値。バラバラなら空）。</summary>
            public string Initial { get; set; } = "";
            public bool Mixed { get; set; }

            /// <summary>
            /// 入力を始めたときの対象の曲。確定（欄を離れる）より先に行の選択が変わっても、
            /// 入力を始めたときに見ていた曲へ入れるため。
            /// </summary>
            public List<TagFileItem>? EditTargets { get; set; }

            /// <summary>入力を始めたときの Initial と Mixed（確定より先に対象が変わって欄が作り直されても、入力前の値と比べるため）。</summary>
            public string EditInitial { get; set; } = "";
            public bool EditMixed { get; set; }
        }

        /// <summary>
        /// 左の入力欄すべて。読み（並べ替え用）も含む。曲名の読みは曲ごとに違うので左の欄には置かず、
        /// 行の右クリックで変える（EditTitleReading_Click）。
        /// </summary>
        private readonly List<Field> _fields;

        /// <summary>左の欄から曲の値を書き換えている間（行の値の変化で左の欄を作り直さないため）。</summary>
        private bool _applying;

        /// <summary>左に表示しているアートの元の画像（大きさを変えたときに対象の曲へ入れる画像）。</summary>
        private byte[]? _shownCover;

        /// <summary>左に表示しているアートが何か（同じなら読み直さない）。曲のパス・替える／消す・画像・大きさで決まる。</summary>
        private object? _shownCoverKey;

        /// <summary>アートの大きさの入力欄（幅×高さ）。CD 取り込みと共通の処理。</summary>
        private readonly CoverSizeEditor _coverSize;

        /// <summary>保存中か（保存中は「保存」を押せなくする。2 回続けて保存すると再生の戻し方が崩れるため）。</summary>
        private bool _saving;

        /// <summary>「オンラインで取得」の候補（CandidateCombo と同じ並び）。</summary>
        private List<OnlineCandidate> _candidates = new();

        public TagEditorPage()
        {
            InitializeComponent();
            FilesList.ItemsSource = _files;
            A11y.Label(ClearButton, Strings.Get("Tag_Clear"));
            // 左側の幅とアートの表示の大きさは CD 取り込みと同じ値（AppConfig）を使う
            LeftPaneColumn.Width = new GridLength(AppConfig.RipLeftPaneWidth);
            CoverHost.Width = CoverHost.Height = AppConfig.RipCoverPreviewSize;
            _coverSize = new CoverSizeEditor(CoverSizeBox);
            _coverSize.SizeCommitted += CoverSize_Committed;

            _fields = new List<Field>
            {
                new Field(TitleBox, i => i.Title, (i, v) => i.Title = v),
                new Field(ArtistBox, i => i.Artist, (i, v) => i.Artist = v),
                new Field(AlbumBox, i => i.Album, (i, v) => i.Album = v),
                new Field(AlbumArtistBox, i => i.AlbumArtist, (i, v) => i.AlbumArtist = v),
                new Field(YearBox, i => i.YearText, (i, v) => i.YearText = v),
                new Field(GenreBox, i => i.Genre, (i, v) => i.Genre = v),
                new Field(NumberBox, i => i.NumberText, (i, v) => i.NumberText = v),
                new Field(DiscBox, i => i.DiscText, (i, v) => i.DiscText = v),
                new Field(DiscCountBox, i => i.DiscCountText, (i, v) => i.DiscCountText = v),
                // 読み（並べ替え用）。ほかの欄と同じく、曲ごとに違えば「(複数の値)」になる
                new Field(ArtistSortBox, i => i.ArtistSort, (i, v) => i.ArtistSort = v),
                new Field(AlbumSortBox, i => i.AlbumSort, (i, v) => i.AlbumSort = v)
            };
            foreach (var f in _fields)
            {
                // 入力の確定は Enter か欄を離れたとき（1 文字ごとに全曲へ入れると、打ちかけの値が一瞬全曲に入るため）
                f.Box.GotFocus += (_, _) =>
                {
                    f.EditTargets = Targets;
                    f.EditInitial = f.Initial;
                    f.EditMixed = f.Mixed;
                };
                f.Box.LostFocus += (_, _) => CommitField(f);
                f.Box.KeyDown += (_, e) =>
                {
                    if (e.Key == Windows.System.VirtualKey.Enter)
                    {
                        CommitField(f);
                        e.Handled = true;
                    }
                };
                AddClearButton(f);
            }
            UpdateEmpty();
            SafeAsync.Run(() => RefreshFormAsync(force: true), null, "tag-init-form");

            // Ctrl+A: 全曲をチェックして「まとめて編集」に切り替える（1 曲だけの編集中でも戻す）。
            // ボタンにショートカットのツールチップは出さない
            var selectAll = new KeyboardAccelerator { Key = Windows.System.VirtualKey.A, Modifiers = Windows.System.VirtualKeyModifiers.Control };
            selectAll.Invoked += SelectAll_Invoked;
            KeyboardAccelerators.Add(selectAll);
            KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        }

        /// <summary>
        /// Ctrl+A で全曲をチェックし、行の選択を外してまとめて編集にする。
        /// 入力欄で文字を打っている間は、その欄の「全選択」（文字の選択）を優先して何もしない。
        /// </summary>
        private void SelectAll_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (XamlRoot != null
                && FocusManager.GetFocusedElement(XamlRoot) is TextBox or AutoSuggestBox or PasswordBox or RichEditBox)
                return;
            args.Handled = true;

            // チェックを 1 曲ずつ変えると、そのたびに左の欄を作り直してしまうので、
            // 書き換えている間は変更通知を無視し（_applying）、最後に 1 回だけ作り直す
            _applying = true;
            try
            {
                foreach (var item in _files)
                    item.IsSelected = true;
            }
            finally
            {
                _applying = false;
            }
            // 選択を外せば SelectionChanged から作り直される。もともと選択が無いときはそれが起きないので、ここで作り直す
            if (FilesList.SelectedItem != null)
                FilesList.SelectedItem = null;
            else
                SafeAsync.Run(() => RefreshFormAsync(force: true), XamlRoot, "tag-select-all");
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            // ライブラリ等の「タグを編集」から来た場合は、渡されたファイルだけを並べる（全部チェック済み）
            if (e.Parameter is List<string> paths && paths.Count > 0)
            {
                ClearFiles();
                AddPaths(paths);
            }
            UpdateEmpty();
        }

        // ───────── 編集の対象 ─────────

        /// <summary>右で選んでいる 1 曲（選んでいない・まだ読み込み中なら null）。選んでいる間は左の欄がこの曲だけの編集になる。</summary>
        private TagFileItem? SingleItem => FilesList.SelectedItem is TagFileItem { Tags: not null } item ? item : null;

        /// <summary>チェックしていて、タグを読み終えた曲。</summary>
        private List<TagFileItem> CheckedItems => _files.Where(f => f.IsSelected && f.Tags != null).ToList();

        /// <summary>左の欄の対象。1 曲を選んでいればその曲だけ、そうでなければチェックした曲。</summary>
        private List<TagFileItem> Targets => SingleItem is { } single ? new List<TagFileItem> { single } : CheckedItems;

        /// <summary>「保存」で書く曲。チェックした曲と、1 曲だけ編集中ならその曲（チェックを外していても、編集したので書く）。</summary>
        private List<TagFileItem> SaveTargets
        {
            get
            {
                var list = CheckedItems;
                if (SingleItem is { } single && !list.Contains(single))
                    list.Add(single);
                return list;
            }
        }

        private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            SafeAsync.Run(() => RefreshFormAsync(force: false), XamlRoot, "tag-target-changed");

        /// <summary>行の入力欄に入ったら、その行を選ぶ（チェックボックスでは選ばない。チェックはまとめて編集の対象を決める操作なので）。</summary>
        private void Row_GotFocus(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is TextBox && (sender as FrameworkElement)?.DataContext is TagFileItem item
                && !ReferenceEquals(FilesList.SelectedItem, item))
                FilesList.SelectedItem = item;
        }

        private void BackToBulkButton_Click(object sender, RoutedEventArgs e) => FilesList.SelectedItem = null;

        // ───────── 一覧（ファイルの追加・チェック） ─────────

        private void AddPaths(IEnumerable<string> paths)
        {
            var existing = new HashSet<string>(_files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            var added = new List<TagFileItem>();
            foreach (string p in paths.Where(LibraryService.IsAudioFile))
            {
                if (!existing.Add(p))
                    continue;
                var item = new TagFileItem(p);
                item.PropertyChanged += Item_PropertyChanged;
                _files.Add(item);
                added.Add(item);
            }
            UpdateEmpty();
            if (added.Count > 0)
                SafeAsync.Run(() => LoadItemsAsync(added), XamlRoot, "tag-load-items");
        }

        /// <summary>行のタグを読み込み、曲ごとの編集中の値を読み込んだ値にする（保存していない変更は消える）。</summary>
        private async Task LoadItemsAsync(IReadOnlyList<TagFileItem> items)
        {
            var tags = await Task.Run(() => items.Select(i => TagService.ReadForEdit(i.Path)).ToList());
            static string Num(uint n) => n > 0 ? n.ToString() : "";
            _applying = true;
            try
            {
                for (int k = 0; k < items.Count; k++)
                {
                    var (track, discCount, toc) = tags[k];
                    var item = items[k];
                    item.Tags = track;
                    item.CdToc = toc;
                    item.NumberText = Num(track.TrackNumber);
                    item.Title = track.Title;
                    item.Artist = track.Artist;
                    item.Album = track.Album;
                    item.AlbumArtist = track.AlbumArtist;
                    item.YearText = Num(track.Year);
                    item.Genre = track.Genre;
                    item.DiscText = Num(track.DiscNumber);
                    item.DiscCountText = Num(discCount);
                    item.ArtistSort = track.ArtistSort;
                    item.AlbumSort = track.AlbumSort;
                    item.MarkLoaded();
                }
            }
            finally
            {
                _applying = false;
            }
            SortFiles();
            await RefreshFormAsync(force: true);
        }

        /// <summary>
        /// 行を フォルダ → ディスク番号 → トラック番号 → ファイル名 の順に並べ替える（番号の無い曲はそのフォルダの最後）。
        /// 読み込んだとき・オンラインで番号が入ったときに呼ぶ。入力中に行が動かないよう、番号を打つたびには並べ替えない。
        /// </summary>
        private void SortFiles()
        {
            static uint Number(string text) => uint.TryParse(text.Trim(), out uint n) && n > 0 ? n : uint.MaxValue;
            var selected = FilesList.SelectedItem;
            var sorted = _files
                .OrderBy(i => System.IO.Path.GetDirectoryName(i.Path) ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => Number(i.DiscText) == uint.MaxValue ? 1u : Number(i.DiscText))
                .ThenBy(i => Number(i.NumberText))
                .ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            // ObservableCollection の Move で入れ替える（作り直すと行の表示がすべて作り直しになるため）
            for (int k = 0; k < sorted.Count; k++)
            {
                int current = _files.IndexOf(sorted[k]);
                if (current != k)
                    _files.Move(current, k);
            }
            // 動かした行の選択が外れることがあるので選び直す（1 曲だけの編集を続けるため）
            if (selected != null && !ReferenceEquals(FilesList.SelectedItem, selected))
                FilesList.SelectedItem = selected;
        }

        /// <summary>
        /// 行の右クリック「読みを変更」。曲名の読み（並べ替え用）を入れる。空にすると読みを消し、辞書で作った読みに戻る。
        /// 読みはファイルに書かないアプリのデータなので、「保存」を待たずにすぐ保存してライブラリに反映する。
        /// </summary>
        private void EditTitleReading_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is TagFileItem { Tags: { } tags } item)
                SafeAsync.Run(() => EditTitleReadingAsync(item, tags), XamlRoot, "tag-edit-title-reading");
        }

        private async Task EditTitleReadingAsync(TagFileItem item, Track tags)
        {
            // 空欄のときは、読みを入れない場合に使われる読み（辞書で作ったもの）を薄く出して参考にする。
            // ライブラリ外の曲は読みを作っていないので、ここで曲名から作る
            string autoReading = ReadingService.For(item.Title.Trim().Length > 0 ? item.Title.Trim() : tags.DisplayTitle);
            var box = new TextBox
            {
                Text = tags.TitleSort,
                PlaceholderText = autoReading,
                Header = Strings.Get("Tag_TitleSort/Header"),
                MinWidth = 320
            };
            // UI Automation（読み上げソフトや自動操作）から入力欄を一意に見つけられるようにする
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(box, "TitleReadingBox");
            box.SelectAll();
            var dialog = new ContentDialog
            {
                Title = item.Title.Trim().Length > 0 ? item.Title.Trim() : item.FileName,
                Content = box,
                PrimaryButtonText = Strings.Get("Common_OK"),
                CloseButtonText = Strings.Get("Common_Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            tags.TitleSort = box.Text.Trim();
            // アーティスト・アルバムの読みは、その曲のファイルにある今の値のまま残す（左の欄で書き換え中の値は「保存」で入る）
            var reading = new ReadingOverride { TitleSort = tags.TitleSort, ArtistSort = tags.ArtistSort, AlbumSort = tags.AlbumSort };
            await Task.Run(() => ReadingOverrides.SetMany(new[] { (item.Path, reading) }));
            await _state.Library.RefreshFilesAsync(new[] { item.Path });
            ShowResult(InfoBarSeverity.Success, Strings.Get("Tag_ReadingSaved"));
        }

        /// <summary>
        /// 行の値が変わったら左の欄を合わせる。チェックを変えたら対象（まとめて編集の曲）が変わるので作り直す。
        /// 左の欄から書き換えている最中（_applying）は、最後に 1 回だけ作り直すのでここでは何もしない。
        /// </summary>
        private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_applying || e.PropertyName is nameof(TagFileItem.IsDirty) or nameof(TagFileItem.DirtyVisibility))
                return;
            if (e.PropertyName == nameof(TagFileItem.IsSelected))
                SafeAsync.Run(() => RefreshFormAsync(force: false), XamlRoot, "tag-check-changed");
            else if (sender is TagFileItem item && Targets.Contains(item))
                RefreshFields(force: false); // 行で曲名などを打っている間も、左の同じ欄をその値に合わせる
        }

        private void UpdateEmpty() =>
            EmptyText.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void AddFilesButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => AddFilesButton_ClickAsync(sender, e), XamlRoot, "AddFilesButton_Click");

        private async Task AddFilesButton_ClickAsync(object sender, RoutedEventArgs e) =>
            AddPaths(await PickerHelper.PickFilesAsync(AppConfig.AudioExtensions));

        private void AddFolderButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => AddFolderButton_ClickAsync(sender, e), XamlRoot, "AddFolderButton_Click");

        private async Task AddFolderButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            string? folder = await PickerHelper.PickFolderAsync();
            if (folder == null)
                return;

            var files = await Task.Run(() => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList());
            AddPaths(files);
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e) =>
            SafeAsync.Run(async () => { ClearFiles(); await RefreshFormAsync(force: true); }, XamlRoot, "tag-clear");

        private void ClearFiles()
        {
            foreach (var item in _files)
                item.PropertyChanged -= Item_PropertyChanged;
            FilesList.SelectedItem = null;
            _files.Clear();
            ResultBar.IsOpen = false;
            ResetEdits();
            UpdateEmpty();
        }

        // ───────── 左の欄 ─────────

        /// <summary>アートの表示と候補を取り消す（保存の後・一覧のクリア）。曲ごとの値は LoadItemsAsync で読み込んだ値に戻る。</summary>
        private void ResetEdits()
        {
            _shownCoverKey = null;
            ResetCandidates();
        }

        /// <summary>
        /// 左の欄を今の対象の曲で作り直す（見出し・各欄・アート）。
        /// force でないときは、入力中の欄（フォーカスがある欄）は書き換えない（打っている途中の文字を消さないため）。
        /// </summary>
        private async Task RefreshFormAsync(bool force)
        {
            var targets = Targets;
            bool any = targets.Count > 0;
            var single = SingleItem;

            // 見出し: 今どの曲を編集しているか
            if (single != null)
            {
                TargetTitle.Text = Strings.Get("Tag_TargetSingle");
                TargetHint.Text = single.FileName;
            }
            else if (any)
            {
                TargetTitle.Text = Strings.Get("Tag_TargetBulk");
                TargetHint.Text = Strings.Get("Tag_TargetBulkHint");
            }
            else
            {
                TargetTitle.Text = Strings.Get("Tag_TargetNone");
                TargetHint.Text = "";
            }
            BackToBulkButton.Visibility = single != null ? Visibility.Visible : Visibility.Collapsed;

            FieldsPanel.IsHitTestVisible = any;
            FieldsPanel.Opacity = any ? 1 : 0.5;
            int saveCount = SaveTargets.Count;
            SaveButton.IsEnabled = saveCount > 0 && !_saving;
            LookupButton.IsEnabled = any;
            SelectionText.Text = saveCount > 0 ? Strings.Format("Tag_SelectionCount", saveCount) : "";

            RefreshFields(force);
            await RefreshCoverAsync(force);
        }

        private void RefreshFields(bool force)
        {
            var targets = Targets;
            foreach (var f in _fields)
                RefreshField(f, targets, force);
        }

        private static void RefreshField(Field f, List<TagFileItem> items, bool force)
        {
            var values = items.Select(f.Get).Distinct().ToList();
            f.Mixed = values.Count > 1;
            f.Initial = f.Mixed || values.Count == 0 ? "" : values[0];
            if (force || f.Box.FocusState == FocusState.Unfocused)
            {
                f.Box.Text = f.Initial;
                f.EditTargets = null;
            }
            f.Box.PlaceholderText = f.Mixed ? Strings.Get("Tag_MultipleValues") : "";
        }

        /// <summary>
        /// 欄の入力を確定して、入力を始めたときの対象の曲すべてに入れる。
        /// 値がバラバラの欄を空欄のまま離れたときは何もしない（曲ごとの値のまま。消すときは × を使う）。
        /// </summary>
        private void CommitField(Field f)
        {
            string text = f.Box.Text;
            var targets = f.EditTargets;
            // 入力を始めたときの値と比べる（入力を始めていなければ、今の表示の値と比べる）
            string initial = targets != null ? f.EditInitial : f.Initial;
            bool mixed = targets != null ? f.EditMixed : f.Mixed;
            targets ??= Targets;
            f.EditTargets = null;
            if (text == initial || (mixed && text.Length == 0))
                return;
            ApplyToItems(f, targets, text.Trim());
        }

        /// <summary>欄の右の ×。対象の曲すべてから、その項目を消す（値がバラバラでも消す）。</summary>
        private void ClearField(Field f)
        {
            f.EditTargets = null;
            ApplyToItems(f, Targets, "");
        }

        private void ApplyToItems(Field f, List<TagFileItem> items, string value)
        {
            _applying = true;
            try
            {
                foreach (var item in items)
                    f.Set(item, value);
            }
            finally
            {
                _applying = false;
            }
            RefreshField(f, Targets, force: true);
        }

        /// <summary>
        /// 入力欄の右に「×（この項目を消す）」ボタンを付ける。XAML では欄だけを並べ、ここで欄とボタンを 1 つの枠に包み直す
        /// （11 個の欄に同じ形のボタンを書き並べないため）。枠は欄があった列にそのまま置く。
        /// </summary>
        private void AddClearButton(Field f)
        {
            var box = f.Box;
            if (box.Parent is not Panel parent)
                return;
            int index = parent.Children.IndexOf(box);
            int column = Grid.GetColumn(box);
            parent.Children.RemoveAt(index);

            var wrap = new Grid { ColumnSpacing = AppConfig.TagClearButtonSpacing };
            wrap.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            wrap.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(wrap, column);
            Grid.SetColumn(box, 0);
            wrap.Children.Add(box);

            var button = new Button
            {
                Width = AppConfig.TagClearButtonWidth,
                Height = AppConfig.TagClearButtonWidth,
                Padding = new Thickness(0),
                // 欄の見出し（アルバム など）の下の、入力部分の高さにそろえる
                VerticalAlignment = VerticalAlignment.Bottom,
                Content = new FontIcon { Glyph = "", FontSize = AppConfig.TagClearButtonIconSize }
            };
            A11y.Label(button, Strings.Format("Tag_ClearField", box.Header as string ?? ""));
            button.Click += (_, _) => ClearField(f);
            Grid.SetColumn(button, 1);
            wrap.Children.Add(button);

            parent.Children.Insert(index, wrap);
        }

        /// <summary>
        /// 左のアートを、対象の先頭の曲のアートにする（替える・消すと決めた曲はその画像・画像なし）。
        /// 表示が同じなら読み直さない。
        /// </summary>
        private async Task RefreshCoverAsync(bool force)
        {
            var first = Targets.FirstOrDefault();
            object? key = first == null ? null : (first.Path, first.CoverAction, first.NewCover, first.CoverWidth, first.CoverHeight);
            if (!force && Equals(key, _shownCoverKey))
                return;
            _shownCoverKey = key;

            byte[]? cover = first?.CoverAction switch
            {
                TagCoverChange.Replace => first.NewCover,
                TagCoverChange.Keep => await Task.Run(() => TagService.ReadCover(first.Path)),
                _ => null
            };
            // 読んでいる間に対象が変わっていたら、新しい方の表示に任せる
            if (!Equals(key, _shownCoverKey))
                return;
            await ShowCoverAsync(cover, first?.CoverWidth ?? 0, first?.CoverHeight ?? 0);
        }

        private async Task ShowCoverAsync(byte[]? cover, uint width = 0, uint height = 0)
        {
            _shownCover = cover;
            CoverImage.Source = cover == null ? null : await ToBitmapAsync(cover);
            _coverSize.SetImage(cover, width, height);
        }

        private static async Task<BitmapImage> ToBitmapAsync(byte[] data)
        {
            // 表示の大きさの 2 倍で読み込む（表示倍率 125〜200% でもぼやけないように。原寸で読むとメモリを使いすぎる）
            var image = new BitmapImage { DecodePixelWidth = (int)(AppConfig.RipCoverPreviewSize * 2) };
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(data.AsBuffer());
            stream.Seek(0);
            await image.SetSourceAsync(stream);
            return image;
        }

        private void ChangeCoverButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => ChangeCoverButton_ClickAsync(sender, e), XamlRoot, "ChangeCoverButton_Click");

        private async Task ChangeCoverButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            var targets = Targets;
            string? path = await PickerHelper.PickImageAsync();
            if (path == null)
                return;

            // 選んだ画像は元のまま持ち、大きさの欄で縮めるかを決める（CD 取り込みと同じ。長辺 2000 超は 2000 に縮む）
            await SetNewCoverAsync(targets, await File.ReadAllBytesAsync(path));
        }

        /// <summary>items のアートを cover に替える（大きさは上限の大きさから）。</summary>
        private async Task SetNewCoverAsync(List<TagFileItem> items, byte[] cover)
        {
            foreach (var item in items)
                item.SetCover(TagCoverChange.Replace, cover);
            await RefreshCoverAsync(force: true);
        }

        private void RemoveCoverButton_Click(object sender, RoutedEventArgs e) =>
            SafeAsync.Run(async () =>
            {
                foreach (var item in Targets)
                    item.SetCover(TagCoverChange.Remove);
                await RefreshCoverAsync(force: true);
            }, XamlRoot, "RemoveCoverButton_Click");

        /// <summary>
        /// アートの大きさを確定したら、表示している画像をその大きさで対象の曲すべてに入れる
        /// （前と同じ動き: 今のアートの大きさを変えたときも、表示している画像を対象の全曲に入れる）。
        /// </summary>
        private void CoverSize_Committed()
        {
            if (_shownCover == null)
                return;
            foreach (var item in Targets)
                item.SetCover(TagCoverChange.Replace, _shownCover, _coverSize.Width, _coverSize.Height);
            var first = Targets.FirstOrDefault();
            // 表示はそのままでよいので、表示中のものの印だけ合わせる（読み直して大きさの欄が戻らないように）
            _shownCoverKey = first == null ? null : (first.Path, first.CoverAction, first.NewCover, first.CoverWidth, first.CoverHeight);
        }

        /// <summary>
        /// 左側の最小の高さを表示域（スクロールの内側）に合わせる。こうするとカードが余りの高さまで伸び、
        /// 下端が右の曲一覧の下端とそろう（CD 取り込みと同じ）。窓が低く中身が入りきらないときはスクロールする。
        /// </summary>
        private void LeftScroll_SizeChanged(object sender, SizeChangedEventArgs e)
            => LeftPanel.MinHeight = Math.Max(0, e.NewSize.Height - LeftScroll.Padding.Top - LeftScroll.Padding.Bottom);

        // ───────── 保存 ─────────

        private void SaveButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(SaveAsync, XamlRoot, "SaveButton_Click");

        /// <summary>
        /// チェックした曲（と 1 曲だけ編集中の曲）へ、曲ごとの編集中の値を CD 取り込みと同じ項目・同じ形で書く。読みはアプリのデータへ保存する。
        /// 項目: 曲名・WM/MCDI（読み込んだ値のまま）・アーティスト・アルバム・ジャンル・アルバムアーティスト・年・トラック番号、
        /// ディスク番号はディスク数が 1 のときは書かない。
        /// </summary>
        private async Task SaveAsync()
        {
            if (_saving)
                return;
            // 入力中の欄があれば、その値を先に曲へ入れる（欄から離れる前に「保存」を押した場合）
            foreach (var f in _fields.Where(f => f.Box.FocusState != FocusState.Unfocused))
                CommitField(f);

            var items = SaveTargets;
            if (items.Count == 0)
                return;

            // 替えるアートは、同じ画像・同じ大きさなら 1 回だけ縮める（まとめて替えたとき全曲分を縮め直さない）
            var embedded = new Dictionary<(byte[], uint, uint), byte[]>();
            var jobs = new List<(string Path, FlacWmpTags Tags, ReadingOverride Reading, TagCoverChange Cover, byte[]? NewCover)>();
            foreach (var item in items)
            {
                byte[]? newCover = null;
                if (item.CoverAction == TagCoverChange.Replace && item.NewCover != null)
                {
                    var key = (item.NewCover, item.CoverWidth, item.CoverHeight);
                    if (!embedded.TryGetValue(key, out newCover))
                        embedded[key] = newCover = await CoverSizeEditor.EmbedAsync(item.NewCover, item.CoverWidth, item.CoverHeight);
                }

                uint.TryParse(item.YearText.Trim(), out uint year);
                uint.TryParse(item.NumberText.Trim(), out uint number);
                uint.TryParse(item.DiscText.Trim(), out uint disc);
                uint.TryParse(item.DiscCountText.Trim(), out uint discCount);
                var tags = new FlacWmpTags
                {
                    Title = item.Title.Trim(),
                    CdToc = item.CdToc,
                    Artist = item.Artist.Trim(),
                    Album = item.Album.Trim(),
                    Genre = item.Genre.Trim(),
                    AlbumArtist = item.AlbumArtist.Trim(),
                    Year = year,
                    TrackNumber = number,
                    // 1 枚ものはディスク番号を書かない（CD 取り込み・WMP と同じ）。ディスク数が分からない（0）ときは入力どおり書く
                    DiscNumber = discCount == 1 ? 0 : disc
                };
                var reading = new ReadingOverride
                {
                    // 曲名の読みは右クリックで保存済みの値（その曲の今の値）をそのまま残す
                    TitleSort = item.Tags?.TitleSort ?? "",
                    ArtistSort = item.ArtistSort.Trim(),
                    AlbumSort = item.AlbumSort.Trim()
                };
                jobs.Add((item.Path, tags, reading, item.CoverAction, newCover));
            }

            _saving = true;
            SaveButton.IsEnabled = false;
            SaveRing.IsActive = true;
            try
            {
                await WriteJobsAsync(jobs);
            }
            finally
            {
                _saving = false;
                SaveRing.IsActive = false;
                SaveButton.IsEnabled = SaveTargets.Count > 0;
            }
        }

        /// <summary>タグを書き、ライブラリ・表示を書いた後の値に合わせて、結果を知らせる。</summary>
        private async Task WriteJobsAsync(List<(string Path, FlacWmpTags Tags, ReadingOverride Reading, TagCoverChange Cover, byte[]? NewCover)> jobs)
        {
            var items = _files.Where(i => jobs.Any(j => string.Equals(j.Path, i.Path, StringComparison.OrdinalIgnoreCase))).ToList();
            // 再生中・先読み中の曲は、書いている間だけ再生側にファイルを手放してもらう（書き終えたら同じ位置から続ける）
            var (saved, errors) = await _state.Playback.RunWithFilesReleasedAsync(jobs.Select(j => j.Path).ToList(), () => Task.Run(() =>
            {
                var ok = new List<string>();
                var failed = new List<string>();
                foreach (var job in jobs)
                {
                    try
                    {
                        byte[]? cover = job.Cover switch
                        {
                            TagCoverChange.Remove => null,
                            TagCoverChange.Replace => job.NewCover,
                            _ => TagService.ReadCover(job.Path) // 触っていない曲は今のアートを入れ直す（再圧縮しない）
                        };
                        WriteWithRetry(job.Path, job.Tags, cover);
                        ok.Add(job.Path);
                    }
                    catch (Exception ex)
                    {
                        failed.Add($"{Path.GetFileName(job.Path)}: {ex.Message}");
                    }
                }
                // 読みはファイルに書かないので、書けた曲の分だけアプリのデータに保存する（ライブラリの読み直しより先に）
                ReadingOverrides.SetMany(jobs.Where(j => ok.Contains(j.Path)).Select(j => (j.Path, j.Reading)));
                return (ok, failed);
            }));

            // アートのブロックは毎回作り直すので、縮小キャッシュも作り直させる
            foreach (string p in saved)
            {
                string key = ArtworkCache.KeyFor(p);
                ArtworkCache.Invalidate(key);
                TrackArt.Invalidate(key); // 一覧の行ジャケット（メモリ上の画像）も作り直させる
            }

            await _state.Library.RefreshFilesAsync(saved);

            // 書けた曲は、書いた後の値を「読み込み時の値」として取り直す（書けなかった曲は編集中の値のまま残す）
            ResetEdits();
            var savedSet = new HashSet<string>(saved, StringComparer.OrdinalIgnoreCase);
            await LoadItemsAsync(items.Where(i => savedSet.Contains(i.Path)).ToList());

            ShowResult(errors.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                errors.Count == 0 ? Strings.Format("Tag_Saved", saved.Count) : Strings.Get("Tag_SaveFailed"),
                string.Join(Environment.NewLine, errors.Take(5)));
        }

        /// <summary>
        /// タグを書く。「別のプロセスが使用中」（IOException）のときは、少し待ってやり直す。
        /// 再生側がファイルを手放した直後は、閉じる処理が終わるまで少しかかることがあるため。
        /// </summary>
        private static void WriteWithRetry(string path, FlacWmpTags tags, byte[]? cover)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    TagService.WriteLikeRip(path, tags, cover);
                    return;
                }
                // 使用中（IOException）のほか、差し替え先が削除待ちのときの UnauthorizedAccessException もやり直す
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < AppConfig.TagWriteRetryCount)
                {
                    Thread.Sleep(AppConfig.TagWriteRetryDelayMs);
                }
            }
        }

        private void ShowResult(InfoBarSeverity severity, string title, string message = "")
        {
            ResultBar.Severity = severity;
            ResultBar.Title = title;
            ResultBar.Message = message;
            ResultBar.IsOpen = true;
        }

        // ───────── オンライン取得（MusicBrainz） ─────────

        private void ResetCandidates()
        {
            _candidates = new List<OnlineCandidate>();
            CandidateCombo.Items.Clear();
            CandidateCombo.IsEnabled = false;
        }

        /// <summary>
        /// 「オンラインで取得」。対象が 1 曲なら曲名で、複数ならアルバム名で MusicBrainz を検索して候補を並べる。
        /// 先頭の候補を自動で選ぶので、そのまま欄と行に値が入る（違っていたら候補を選び直す）。
        /// </summary>
        private void LookupButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(LookupAsync, XamlRoot, "tag-lookup");

        private async Task LookupAsync()
        {
            var items = Targets;
            if (items.Count == 0)
                return;

            ResultBar.IsOpen = false;
            ResetCandidates();
            LookupButton.IsEnabled = false;
            LookupRing.IsActive = true;
            try
            {
                List<OnlineCandidate> found;
                if (items.Count == 1)
                {
                    // 曲名が空ならファイル名で探す
                    var item = items[0];
                    string title = item.Title.Trim();
                    if (title.Length == 0)
                        title = Path.GetFileNameWithoutExtension(item.Path);
                    string artist = item.Artist.Trim(), album = item.Album.Trim();
                    found = await MusicBrainzClient.SearchRecordingsAsync(title, artist, album, CancellationToken.None);
                    // アルバム名の表記ゆれで 0 件になることがあるので、アルバム名を外してもう一度探す
                    if (found.Count == 0 && album.Length > 0)
                        found = await MusicBrainzClient.SearchRecordingsAsync(title, artist, "", CancellationToken.None);
                }
                else
                {
                    string album = AlbumBox.Text.Trim();
                    if (album.Length == 0)
                    {
                        ShowResult(InfoBarSeverity.Informational, Strings.Get("Tag_LookupNeedAlbum"));
                        return;
                    }
                    string artist = AlbumArtistBox.Text.Trim().Length > 0 ? AlbumArtistBox.Text.Trim() : items[0].Artist.Trim();
                    found = await MusicBrainzClient.SearchReleasesAsync(album, artist, CancellationToken.None);
                }

                // 検索している間に対象が変わっていたら、結果は使わない
                if (!items.SequenceEqual(Targets))
                    return;
                if (found.Count == 0)
                {
                    ShowResult(InfoBarSeverity.Informational, Strings.Get("Tag_LookupNotFound"));
                    return;
                }

                _candidates = found;
                foreach (var c in found)
                    CandidateCombo.Items.Add(c.Display);
                CandidateCombo.IsEnabled = true;
                CandidateCombo.SelectedIndex = 0; // → CandidateCombo_SelectionChanged で欄に反映
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException
                                           or Newtonsoft.Json.JsonException)
            {
                ShowResult(InfoBarSeverity.Warning, Strings.Get("Tag_LookupFailed"), ex.Message);
            }
            finally
            {
                LookupButton.IsEnabled = Targets.Count > 0;
                LookupRing.IsActive = false;
            }
        }

        private void CandidateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            SafeAsync.Run(() => ApplyCandidateAsync(CandidateCombo.SelectedIndex), XamlRoot, "tag-apply-candidate");

        /// <summary>選んだ候補のアルバム詳細とアートを取得し、対象の曲の値に入れる（保存はまだしない）。</summary>
        private async Task ApplyCandidateAsync(int index)
        {
            if (index < 0 || index >= _candidates.Count)
                return;

            var candidate = _candidates[index];
            var items = Targets;
            LookupRing.IsActive = true;
            try
            {
                CdReleaseInfo? release = await MusicBrainzClient.GetReleaseAsync(candidate.ReleaseId, CancellationToken.None);
                // 待っている間に別の候補が選ばれていたら、この結果は捨てる
                if (CandidateCombo.SelectedIndex != index)
                    return;
                if (release == null)
                {
                    ShowResult(InfoBarSeverity.Informational, Strings.Get("Tag_LookupNotFound"));
                    return;
                }

                int matched = 0;
                _applying = true;
                try
                {
                    foreach (var item in items)
                    {
                        // アルバム単位の値（対象の全曲で共通）
                        item.Album = release.Title;
                        item.AlbumArtist = release.Artist;
                        item.YearText = release.Year;
                        item.DiscCountText = release.DiscCount.ToString();
                        if (release.Genre.Length > 0)
                            item.Genre = release.Genre;

                        // 曲ごとの値（番号・曲名・アーティスト・ディスク番号）
                        CdTrackInfo? match;
                        if (items.Count == 1)
                        {
                            // 検索で見つけた録音（RecordingId）が、アルバムの何曲目かを探す
                            match = release.Tracks.FirstOrDefault(t => t.RecordingId.Length > 0 && t.RecordingId == candidate.RecordingId)
                                    ?? release.Tracks.FirstOrDefault(t => string.Equals(t.Title, item.Title.Trim(), StringComparison.CurrentCultureIgnoreCase));
                        }
                        else
                        {
                            // 複数の曲: 各曲の「ディスク番号・トラック番号」でアルバムの曲と対応付ける。
                            // 番号が無い曲は曲名で探す（どちらでも見つからなければ変えない）
                            int disc = int.TryParse(item.DiscText.Trim(), out int d) && d > 0 ? d : 1;
                            uint.TryParse(item.NumberText.Trim(), out uint number);
                            match = (number > 0 ? release.Tracks.FirstOrDefault(t => t.DiscNumber == disc && t.Number == number) : null)
                                    ?? release.Tracks.FirstOrDefault(t => string.Equals(t.Title, item.Title.Trim(), StringComparison.CurrentCultureIgnoreCase));
                        }
                        if (match == null)
                            continue;
                        item.Title = match.Title;
                        item.Artist = match.Artist;
                        item.NumberText = match.Number.ToString();
                        item.DiscText = match.DiscNumber.ToString();
                        matched++;
                    }
                }
                finally
                {
                    _applying = false;
                }
                // 番号が入ったので並べ直し、左の欄を新しい値で作り直す（全曲同じならその値、違えば「(複数の値)」）
                SortFiles();
                RefreshFields(force: true);
                if (items.Count > 1)
                    ShowResult(InfoBarSeverity.Informational, Strings.Format("Tag_LookupMatched", matched, items.Count));

                // アート（Cover Art Archive。版に無ければリリースグループ）。大きさは欄で決めるので、ここでは縮めずに取る
                byte[]? cover = await MusicBrainzClient.GetCoverAsync(candidate.ReleaseId, CancellationToken.None, fitForEmbedding: false,
                    releaseGroupId: release.ReleaseGroupId);
                if (cover != null && CandidateCombo.SelectedIndex == index)
                    await SetNewCoverAsync(items, cover);
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException
                                           or Newtonsoft.Json.JsonException)
            {
                ShowResult(InfoBarSeverity.Warning, Strings.Get("Tag_LookupFailed"), ex.Message);
            }
            finally
            {
                LookupRing.IsActive = false;
            }
        }
    }
}
