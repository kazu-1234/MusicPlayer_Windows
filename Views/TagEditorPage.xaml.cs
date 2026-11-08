using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using MusicPlayer.Controls;
using MusicPlayer.Models;
using MusicPlayer.Services;
using Windows.Storage.Streams;

namespace MusicPlayer.Views
{
    /// <summary>
    /// タグ編集の曲一覧の 1 行（1 ファイル）。番号・曲名・アーティストは行で直接編集する。
    /// アルバム共通の項目（アルバム名など）は左の欄で編集するので、ここでは読み込んだ値（Tags）を持つだけ。
    /// </summary>
    public sealed class TagFileItem : INotifyPropertyChanged
    {
        public TagFileItem(string path) => Path = path;

        public string Path { get; }
        public string FileName => System.IO.Path.GetFileName(Path);

        /// <summary>ファイルから読んだタグ（読み込み前は null）。左の欄の値と「(複数の値)」の判定に使う。</summary>
        public Track? Tags { get; set; }

        /// <summary>ディスク数（タグに無ければ 0）。</summary>
        public uint DiscCount { get; set; }

        /// <summary>CD の目次（WM/MCDI）。画面には出さないが、CD 取り込みと同じ項目なので保存時にそのまま書き戻す。</summary>
        public string CdToc { get; set; } = "";

        /// <summary>ディスク番号（オンラインで取得した値で曲ごとに変わることがあるので、行ごとに持つ）。</summary>
        public uint DiscNumber { get; set; }

        private bool _isSelected = true;
        /// <summary>チェック（保存・左の欄の対象）。追加した曲は最初からチェックする。</summary>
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

        private string _numberText = "";
        public string NumberText
        {
            get => _numberText;
            set { _numberText = value; Notify(nameof(NumberText)); }
        }

        private string _title = "";
        public string Title
        {
            get => _title;
            set { _title = value; Notify(nameof(Title)); }
        }

        private string _artist = "";
        public string Artist
        {
            get => _artist;
            set { _artist = value; Notify(nameof(Artist)); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// タグ編集（画面の形とタグの書き方は CD 取り込みと同じ）。
    /// - 右の行で曲ごとの番号・曲名・アーティスト、左の欄でチェックした曲に共通の項目（アルバム名など）とアートを編集する。
    /// - 左の欄で値が曲ごとに違うものは空欄＋「(複数の値)」。触らなければ、保存しても曲ごとの値のまま。
    /// - 保存は CD 取り込みと同じ項目・同じ形だけをファイルに書く（TagService.WriteLikeRip）。それ以外のタグは消える。
    ///   読み（並べ替え用）はファイルには書かず、アプリのデータとして持つ（ReadingOverrides）。
    /// </summary>
    public sealed partial class TagEditorPage : Page
    {
        private readonly AppState _state = App.Runtime.AppState;
        private readonly ObservableCollection<TagFileItem> _files = new();

        /// <summary>左の入力欄 1 つ分の「読み込み時の値」と「バラバラだったか」。保存時の変更判定に使う。</summary>
        private sealed class Field
        {
            public Field(TextBox box, Func<TagFileItem, string> read)
            {
                Box = box;
                Read = read;
            }

            public TextBox Box { get; }

            /// <summary>1 曲分の値を読む（チェックした曲で共通か判定し、触っていない欄の保存値にも使う）。</summary>
            public Func<TagFileItem, string> Read { get; }
            public string Initial { get; set; } = "";
            public bool Mixed { get; set; }

            /// <summary>読み込み時から書き換えられたか（バラバラの欄は何か入力された場合のみ変更扱い）。</summary>
            public bool Changed => Mixed ? Box.Text.Length > 0 : Box.Text != Initial;

            /// <summary>保存する値。書き換えた欄は入力値、触っていない欄はその曲の値。</summary>
            public string ValueFor(TagFileItem item) => Changed ? Box.Text.Trim() : Read(item);
        }

        private readonly List<Field> _fields;
        private readonly Field _album, _albumArtist, _year, _genre, _disc, _discCount;
        // 読み（並べ替え用）。曲名の読みは曲ごとに違うので左の欄には置かず、行の右クリックで変える（EditTitleReading_Click）
        private readonly Field _artistSort, _albumSort;

        /// <summary>アートをどうするか。Keep = 曲ごとに今のアートのまま / Replace = _newCover に替える / Remove = 消す。</summary>
        private enum CoverChange { Keep, Replace, Remove }

        private CoverChange _coverChange;
        private byte[]? _newCover;

        /// <summary>左に表示しているアート（Keep のときはチェックした先頭の曲のもの）。大きさを変えたときの元画像。</summary>
        private string? _coverShownFor;

        /// <summary>アートの大きさの入力欄（幅×高さ）。CD 取り込みと共通の処理。</summary>
        private readonly CoverSizeEditor _coverSize;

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

            static string Num(uint n) => n > 0 ? n.ToString() : "";
            _fields = new List<Field>
            {
                (_album = new Field(AlbumBox, i => i.Tags?.Album ?? "")),
                (_albumArtist = new Field(AlbumArtistBox, i => i.Tags?.AlbumArtist ?? "")),
                (_year = new Field(YearBox, i => Num(i.Tags?.Year ?? 0))),
                (_genre = new Field(GenreBox, i => i.Tags?.Genre ?? "")),
                (_disc = new Field(DiscBox, i => Num(i.DiscNumber))),
                (_discCount = new Field(DiscCountBox, i => Num(i.DiscCount))),
                // 読み（並べ替え用）。ほかの欄と同じく、曲ごとに違えば「(複数の値)」になる
                (_artistSort = new Field(ArtistSortBox, i => i.Tags?.ArtistSort ?? "")),
                (_albumSort = new Field(AlbumSortBox, i => i.Tags?.AlbumSort ?? ""))
            };
            UpdateEmpty();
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

        /// <summary>行のタグを読み込み、行の欄（番号・曲名・アーティスト）と左の欄を作り直す。</summary>
        private async Task LoadItemsAsync(IReadOnlyList<TagFileItem> items)
        {
            var tags = await Task.Run(() => items.Select(i => TagService.ReadForEdit(i.Path)).ToList());
            for (int k = 0; k < items.Count; k++)
            {
                var (track, discCount, toc) = tags[k];
                var item = items[k];
                item.Tags = track;
                item.DiscCount = discCount;
                item.CdToc = toc;
                item.DiscNumber = track.DiscNumber;
                item.NumberText = track.TrackNumber > 0 ? track.TrackNumber.ToString() : "";
                item.Title = track.Title;
                item.Artist = track.Artist;
            }
            SortFiles();
            await RefreshFormAsync(force: false);        }

        /// <summary>
        /// 行を フォルダ → ディスク番号 → トラック番号 → ファイル名 の順に並べ替える（番号の無い曲はそのフォルダの最後）。
        /// 読み込んだとき・オンラインで番号が入ったときに呼ぶ。入力中に行が動かないよう、番号を打つたびには並べ替えない。
        /// </summary>
        private void SortFiles()
        {
            static uint Number(TagFileItem i) => uint.TryParse(i.NumberText.Trim(), out uint n) && n > 0 ? n : uint.MaxValue;
            var sorted = _files
                .OrderBy(i => System.IO.Path.GetDirectoryName(i.Path) ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.DiscNumber == 0 ? 1u : i.DiscNumber)
                .ThenBy(Number)
                .ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            // ObservableCollection の Move で入れ替える（作り直すと行の表示がすべて作り直しになるため）
            for (int k = 0; k < sorted.Count; k++)
            {
                int current = _files.IndexOf(sorted[k]);
                if (current != k)
                    _files.Move(current, k);
            }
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
            // アーティスト・アルバムの読みは、その曲の今の値のまま残す（左の欄で書き換え中の値は「保存」で入る）
            var reading = new ReadingOverride { TitleSort = tags.TitleSort, ArtistSort = tags.ArtistSort, AlbumSort = tags.AlbumSort };
            await Task.Run(() => ReadingOverrides.SetMany(new[] { (item.Path, reading) }));
            await _state.Library.RefreshFilesAsync(new[] { item.Path });
            ShowResult(InfoBarSeverity.Success, Strings.Get("Tag_ReadingSaved"));
        }

        /// <summary>チェックを変えたら、左の欄（共通の値・アート）をチェックした曲で作り直す。</summary>
        private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TagFileItem.IsSelected))
                SafeAsync.Run(() => RefreshFormAsync(force: false), XamlRoot, "tag-check-changed");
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
            _files.Clear();
            ResultBar.IsOpen = false;
            ResetEdits();
            UpdateEmpty();
        }

        /// <summary>チェックしていて、タグを読み終えた曲。</summary>
        private List<TagFileItem> CheckedItems => _files.Where(f => f.IsSelected && f.Tags != null).ToList();

        // ───────── 左の欄 ─────────

        /// <summary>アートの変更と候補を取り消す（保存の後・一覧のクリア）。左の欄の値は RefreshFormAsync(force: true) で戻す。</summary>
        private void ResetEdits()
        {
            _coverChange = CoverChange.Keep;
            _newCover = null;
            _coverShownFor = null;
            ResetCandidates();
        }

        /// <summary>
        /// 左の欄をチェックした曲で作り直す。欄ごとに「全曲共通の値」か「バラバラ」かを判定する。
        /// force でないときは、書き換え中の欄（Changed）の入力はそのまま残す（チェックを変えただけで入力が消えないように）。
        /// </summary>
        private async Task RefreshFormAsync(bool force)
        {
            var items = CheckedItems;
            bool any = items.Count > 0;
            AlbumCard.IsHitTestVisible = any;
            AlbumCard.Opacity = any ? 1 : 0.5;
            SaveButton.IsEnabled = any;
            LookupButton.IsEnabled = any;
            SelectionText.Text = any ? Strings.Format("Tag_SelectionCount", items.Count) : "";

            foreach (var f in _fields)
                RefreshField(f, items, force);

            // アート: 替える・消すと決めていなければ、チェックした先頭の曲のアートを出す
            if (_coverChange == CoverChange.Keep)
            {
                string? first = items.FirstOrDefault()?.Path;
                if (!string.Equals(first, _coverShownFor, StringComparison.OrdinalIgnoreCase) || force)
                {
                    _coverShownFor = first;
                    byte[]? cover = first == null ? null : await Task.Run(() => TagService.ReadCover(first));
                    // 読んでいる間にチェックが変わっていたら、新しい方の読み込みに任せる
                    if (!string.Equals(first, _coverShownFor, StringComparison.OrdinalIgnoreCase))
                        return;
                    await ShowCoverAsync(cover);
                }
            }
        }

        private static void RefreshField(Field f, List<TagFileItem> items, bool force)
        {
            var values = items.Select(f.Read).Distinct().ToList();
            bool keepInput = !force && f.Changed;
            f.Mixed = values.Count > 1;
            f.Initial = f.Mixed || values.Count == 0 ? "" : values[0];
            if (!keepInput)
                f.Box.Text = f.Initial;
            f.Box.PlaceholderText = f.Mixed ? Strings.Get("Tag_MultipleValues") : "";
        }

        private async Task ShowCoverAsync(byte[]? cover)
        {
            CoverImage.Source = cover == null ? null : await ToBitmapAsync(cover);
            _coverSize.SetImage(cover);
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
            string? path = await PickerHelper.PickImageAsync();
            if (path == null)
                return;

            // 選んだ画像は元のまま持ち、大きさの欄で縮めるかを決める（CD 取り込みと同じ。長辺 2000 超は 2000 に縮む）
            await SetNewCoverAsync(await File.ReadAllBytesAsync(path));
        }

        private async Task SetNewCoverAsync(byte[] cover)
        {
            _coverChange = CoverChange.Replace;
            _newCover = cover;
            await ShowCoverAsync(cover);
        }

        private void RemoveCoverButton_Click(object sender, RoutedEventArgs e) =>
            SafeAsync.Run(async () =>
            {
                _coverChange = CoverChange.Remove;
                _newCover = null;
                await ShowCoverAsync(null);
            }, XamlRoot, "RemoveCoverButton_Click");

        /// <summary>
        /// 左側の最小の高さを表示域（スクロールの内側）に合わせる。こうするとカードが余りの高さまで伸び、
        /// 下端が右の曲一覧の下端とそろう（CD 取り込みと同じ）。窓が低く中身が入りきらないときはスクロールする。
        /// </summary>
        private void LeftScroll_SizeChanged(object sender, SizeChangedEventArgs e)
            => LeftPanel.MinHeight = Math.Max(0, e.NewSize.Height - LeftScroll.Padding.Top - LeftScroll.Padding.Bottom);

        // ───────── 保存 ─────────

        private void SaveButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(SaveAsync, XamlRoot, "SaveButton_Click");

        /// <summary>
        /// チェックした曲へ、CD 取り込みと同じ項目・同じ形でタグを書く。読みはアプリのデータへ保存する。
        /// 項目: 曲名・WM/MCDI（読み込んだ値のまま）・アーティスト・アルバム・ジャンル・アルバムアーティスト・年・トラック番号、
        /// ディスク番号はディスク数が 1 のときは書かない。
        /// </summary>
        private async Task SaveAsync()
        {
            var items = CheckedItems;
            if (items.Count == 0)
                return;

            // 全曲に入れるアート（null = 曲ごと）。替えたとき、または今のアートの大きさを変えたときは、表示している画像を全曲に入れる
            bool coverForAll = _coverChange == CoverChange.Replace || (_coverChange == CoverChange.Keep && _coverSize.IsResized);
            byte[]? sharedCover = coverForAll ? await _coverSize.ForEmbeddingAsync() : null;
            bool removeCover = _coverChange == CoverChange.Remove;

            // 入力欄は UI スレッドでしか読めないので、書く内容を先に作っておく
            var jobs = items.Select(item =>
            {
                uint.TryParse(_year.ValueFor(item), out uint year);
                uint.TryParse(item.NumberText.Trim(), out uint number);
                uint.TryParse(_disc.ValueFor(item), out uint disc);
                uint.TryParse(_discCount.ValueFor(item), out uint discCount);
                var tags = new FlacWmpTags
                {
                    Title = item.Title.Trim(),
                    CdToc = item.CdToc,
                    Artist = item.Artist.Trim(),
                    Album = _album.ValueFor(item),
                    Genre = _genre.ValueFor(item),
                    AlbumArtist = _albumArtist.ValueFor(item),
                    Year = year,
                    TrackNumber = number,
                    // 1 枚ものはディスク番号を書かない（CD 取り込み・WMP と同じ）。ディスク数が分からない（0）ときは入力どおり書く
                    DiscNumber = discCount == 1 ? 0 : disc
                };
                var reading = new ReadingOverride
                {
                    // 曲名の読みは右クリックで保存済みの値（その曲の今の値）をそのまま残す
                    TitleSort = item.Tags?.TitleSort ?? "",
                    ArtistSort = _artistSort.ValueFor(item),
                    AlbumSort = _albumSort.ValueFor(item)
                };
                return (item.Path, Tags: tags, Reading: reading);
            }).ToList();

            SaveButton.IsEnabled = false;
            SaveRing.IsActive = true;
            var (saved, errors) = await Task.Run(() =>
            {
                var ok = new List<string>();
                var failed = new List<string>();
                foreach (var job in jobs)
                {
                    try
                    {
                        byte[]? cover = removeCover ? null : coverForAll ? sharedCover : TagService.ReadCover(job.Path);
                        TagService.WriteLikeRip(job.Path, job.Tags, cover);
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
            });
            SaveRing.IsActive = false;

            // アートのブロックは毎回作り直すので、縮小キャッシュも作り直させる
            foreach (string p in saved)
            {
                string key = ArtworkCache.KeyFor(p);
                ArtworkCache.Invalidate(key);
                TrackArt.Invalidate(key); // 一覧の行ジャケット（メモリ上の画像）も作り直させる
            }

            await _state.Library.RefreshFilesAsync(saved);

            // 保存後の値を「読み込み時の値」として取り直す
            ResetEdits();
            await LoadItemsAsync(items);
            await RefreshFormAsync(force: true);

            ShowResult(errors.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                errors.Count == 0 ? Strings.Format("Tag_Saved", saved.Count) : Strings.Get("Tag_SaveFailed"),
                string.Join(Environment.NewLine, errors.Take(5)));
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
        /// 「オンラインで取得」。1 曲なら曲名で、複数ならアルバム名で MusicBrainz を検索して候補を並べる。
        /// 先頭の候補を自動で選ぶので、そのまま欄と行に値が入る（違っていたら候補を選び直す）。
        /// </summary>
        private void LookupButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(LookupAsync, XamlRoot, "tag-lookup");

        private async Task LookupAsync()
        {
            var items = CheckedItems;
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
                    string artist = item.Artist.Trim(), album = AlbumBox.Text.Trim();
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

                // 検索している間にチェックが変わっていたら、結果は使わない
                if (!items.SequenceEqual(CheckedItems))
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
                LookupButton.IsEnabled = CheckedItems.Count > 0;
                LookupRing.IsActive = false;
            }
        }

        private void CandidateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            SafeAsync.Run(() => ApplyCandidateAsync(CandidateCombo.SelectedIndex), XamlRoot, "tag-apply-candidate");

        /// <summary>選んだ候補のアルバム詳細とアートを取得し、左の欄と行に入れる（保存はまだしない）。</summary>
        private async Task ApplyCandidateAsync(int index)
        {
            if (index < 0 || index >= _candidates.Count)
                return;

            var candidate = _candidates[index];
            var items = CheckedItems;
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

                // アルバム単位の欄（チェックした全曲で共通）
                AlbumBox.Text = release.Title;
                AlbumArtistBox.Text = release.Artist;
                YearBox.Text = release.Year;
                DiscCountBox.Text = release.DiscCount.ToString();
                if (release.Genre.Length > 0)
                    GenreBox.Text = release.Genre;

                // 曲ごとの値（番号・曲名・アーティスト・ディスク番号）は行に入れる
                int matched = 0;
                foreach (var item in items)
                {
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
                        int disc = item.DiscNumber == 0 ? 1 : (int)item.DiscNumber;
                        uint.TryParse(item.NumberText.Trim(), out uint number);
                        match = (number > 0 ? release.Tracks.FirstOrDefault(t => t.DiscNumber == disc && t.Number == number) : null)
                                ?? release.Tracks.FirstOrDefault(t => string.Equals(t.Title, item.Title.Trim(), StringComparison.CurrentCultureIgnoreCase));
                    }
                    if (match == null)
                        continue;
                    item.Title = match.Title;
                    item.Artist = match.Artist;
                    item.NumberText = match.Number.ToString();
                    item.DiscNumber = (uint)match.DiscNumber;
                    matched++;
                }
                // 番号が入ったので並べ直す。ディスク番号は行ごとに変わったので、欄を作り直す（全曲同じならその値、違えば「(複数の値)」）
                SortFiles();
                RefreshField(_disc, items, force: true);
                if (items.Count > 1)
                    ShowResult(InfoBarSeverity.Informational, Strings.Format("Tag_LookupMatched", matched, items.Count));

                // アート（Cover Art Archive。版に無ければリリースグループ）。大きさは欄で決めるので、ここでは縮めずに取る
                byte[]? cover = await MusicBrainzClient.GetCoverAsync(candidate.ReleaseId, CancellationToken.None, fitForEmbedding: false,
                    releaseGroupId: release.ReleaseGroupId);
                if (cover != null && CandidateCombo.SelectedIndex == index)
                    await SetNewCoverAsync(cover);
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
