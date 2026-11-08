using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using MusicPlayer.Models;
using MusicPlayer.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace MusicPlayer.Views
{
    /// <summary>変換リストの 1 件（曲の情報・チェック・進捗と状態を画面に通知する）。</summary>
    public sealed class ConvertItem : INotifyPropertyChanged
    {
        public ConvertItem(string path, string? baseFolder)
        {
            Path = path;
            BaseFolder = baseFolder;
            // タグを読み終えるまではファイル名を出しておく
            _title = System.IO.Path.GetFileNameWithoutExtension(path);
        }

        public string Path { get; }

        /// <summary>フォルダごと追加したときの起点（出力先でもサブフォルダ構成を保つため）。</summary>
        public string? BaseFolder { get; }

        public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";

        /// <summary>ディスク番号（並べ替え用。タグに無ければ 0）。</summary>
        public uint DiscNumber { get; set; }

        /// <summary>トラック番号（並べ替え用。タグに無ければ 0）。</summary>
        public uint TrackNumber { get; set; }

        /// <summary>チェック（変換する曲）。追加した曲は最初からチェックする。</summary>
        public bool IsSelected { get; set; } = true;

        private string _title;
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

        private string _numberText = "";
        public string NumberText
        {
            get => _numberText;
            set { _numberText = value; Notify(nameof(NumberText)); }
        }

        private string _lengthText = "";
        public string LengthText
        {
            get => _lengthText;
            set { _lengthText = value; Notify(nameof(LengthText)); }
        }

        private double _progress;
        public double Progress
        {
            get => _progress;
            set { _progress = value; Notify(nameof(Progress)); }
        }

        private string _status = "";
        public string Status
        {
            get => _status;
            set { _status = value; Notify(nameof(Status)); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// 音声ファイルの形式変換（FLAC・WAV → MP3・AAC など）。画面の形は CD 取り込みと同じ
    /// （上部に出力先とファイルの追加、左に形式・品質、右に開始・キャンセルと曲の一覧）。
    /// </summary>
    public sealed partial class ConvertPage : Page
    {
        private static readonly AudioFormat[] Formats =
            { AudioFormat.Mp3, AudioFormat.Aac, AudioFormat.Flac, AudioFormat.Alac, AudioFormat.Wav };

        private readonly AppState _state = App.Runtime.AppState;
        private readonly ObservableCollection<ConvertItem> _items = new();
        private CancellationTokenSource? _cts;
        private bool _initializing;

        /// <summary>出力先の履歴（OutputCombo の中身。新しい順）。</summary>
        private readonly ObservableCollection<string> _folderHistory = new();

        public ConvertPage()
        {
            InitializeComponent();
            ItemsList.ItemsSource = _items;
            OutputCombo.ItemsSource = _folderHistory;
            // 「元と同じフォルダ」のとき（何も選んでいない）は、欄にその旨を薄く出す
            OutputCombo.PlaceholderText = Strings.Get("Convert_SameFolderText");
            // 左側の幅は CD 取り込みと同じ値（AppConfig）を使う
            LeftPaneColumn.Width = new GridLength(AppConfig.RipLeftPaneWidth);
            A11y.Label(ClearButton, Strings.Get("Tag_Clear"));
            UpdateEmpty();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _initializing = true;
            FormatCombo.Items.Clear();
            foreach (var f in Formats)
                FormatCombo.Items.Add(AudioFormatInfo.DisplayName(f));
            FormatCombo.SelectedIndex = Math.Max(0, Array.IndexOf(Formats, _state.Settings.ConvertFormat));
            RefreshPresets();
            _initializing = false;

            RefreshFolderHistory();
            FfmpegBar.IsOpen = !TranscodeService.IsAvailable;
            // ページはキャッシュされるので、変換中に戻ってきた場合は実行中の表示を保つ
            UpdateButtons(running: _cts != null);
        }

        private AudioFormat SelectedFormat => Formats[Math.Max(0, FormatCombo.SelectedIndex)];

        // ───────── 形式・品質 ─────────

        /// <summary>品質の選択肢を作り直す。可逆形式（WAV / FLAC / ALAC）は品質が選べないので無効にする。</summary>
        private void RefreshPresets()
        {
            var format = SelectedFormat;
            PresetCombo.Items.Clear();
            if (AudioFormatInfo.IsLossless(format))
            {
                PresetCombo.Items.Add(Strings.Get("Preset_Lossless"));
                PresetCombo.SelectedIndex = 0;
                PresetCombo.IsEnabled = false;
                return;
            }

            foreach (QualityPreset p in Enum.GetValues<QualityPreset>())
                PresetCombo.Items.Add(AudioFormatInfo.PresetDisplayName(format, p));
            PresetCombo.SelectedIndex = (int)_state.Settings.ConvertPreset;
            PresetCombo.IsEnabled = true;
        }

        private void FormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || FormatCombo.SelectedIndex < 0)
                return;

            _state.Settings.ConvertFormat = SelectedFormat;
            _state.Settings.Save();
            _initializing = true;
            RefreshPresets();
            _initializing = false;
        }

        private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || PresetCombo.SelectedIndex < 0 || AudioFormatInfo.IsLossless(SelectedFormat))
                return;

            _state.Settings.ConvertPreset = (QualityPreset)PresetCombo.SelectedIndex;
            _state.Settings.Save();
        }

        // ───────── 出力先（履歴） ─────────

        private void BrowseButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => BrowseButton_ClickAsync(sender, e), XamlRoot, "BrowseButton_Click");

        private async Task BrowseButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            string? folder = await PickerHelper.PickFolderAsync();
            if (folder == null)
                return;

            _state.Settings.ConvertOutputFolder = folder;
            RefreshFolderHistory();
            _state.Settings.Save();
        }

        /// <summary>「元と同じフォルダ」: 出力先を空にする（履歴は残すので、あとで一覧から選び直せる）。</summary>
        private void SameFolderButton_Click(object sender, RoutedEventArgs e)
        {
            _state.Settings.ConvertOutputFolder = "";
            _state.Settings.Save();
            RefreshFolderHistory();
        }

        /// <summary>
        /// 履歴を設定から作り直し、今の出力先を選ぶ。今の出力先が履歴に無ければ先頭に足す。
        /// 「元と同じフォルダ」（空）は履歴に入れず、何も選んでいない状態にする。件数は AppConfig.RipFolderHistoryMax まで（CD 取り込みと同じ）。
        /// </summary>
        private void RefreshFolderHistory()
        {
            var settings = _state.Settings;
            var history = settings.ConvertFolderHistory;
            string current = settings.ConvertOutputFolder;
            if (current.Length > 0)
            {
                history.RemoveAll(p => string.Equals(p, current, StringComparison.OrdinalIgnoreCase));
                history.Insert(0, current);
            }
            if (history.Count > AppConfig.RipFolderHistoryMax)
                history.RemoveRange(AppConfig.RipFolderHistoryMax, history.Count - AppConfig.RipFolderHistoryMax);

            _initializing = true;
            _folderHistory.Clear();
            foreach (string p in history)
                _folderHistory.Add(p);
            OutputCombo.SelectedItem = current.Length > 0 ? current : null;
            _initializing = false;
        }

        /// <summary>履歴から出力先を選んだ。</summary>
        private void OutputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || OutputCombo.SelectedItem is not string folder)
                return;
            _state.Settings.ConvertOutputFolder = folder;
            _state.Settings.Save();
        }

        /// <summary>
        /// × は開いた一覧の行にだけ出す（閉じた欄の × は「欄を消す」ボタンに見えて紛らわしいので隠す。CD 取り込みと同じ）。
        /// 一覧の行かどうかは ComboBoxItem の中かで見分ける。
        /// </summary>
        private void RemoveFolderButton_Loaded(object sender, RoutedEventArgs e)
        {
            var element = (FrameworkElement)sender;
            DependencyObject? parent = element;
            while (parent != null && parent is not ComboBoxItem)
                parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent);
            element.Visibility = parent is ComboBoxItem ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 履歴の行の × を押した: その出力先を履歴から消す（フォルダ自体は消さない）。
        /// 選んでいた出力先を消したときは「元と同じフォルダ」に戻す（別のフォルダへ勝手に出力しないように）。
        /// </summary>
        private void RemoveFolderButton_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not string folder)
                return;
            var settings = _state.Settings;
            settings.ConvertFolderHistory.RemoveAll(p => string.Equals(p, folder, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(settings.ConvertOutputFolder, folder, StringComparison.OrdinalIgnoreCase))
                settings.ConvertOutputFolder = "";
            settings.Save();
            RefreshFolderHistory();
        }

        // ───────── 一覧（ファイルの追加） ─────────

        private void AddPaths(IEnumerable<string> paths, string? baseFolder)
        {
            var existing = new HashSet<string>(_items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
            var added = new List<ConvertItem>();
            foreach (string p in paths.Where(LibraryService.IsAudioFile))
            {
                if (!existing.Add(p))
                    continue;
                var item = new ConvertItem(p, baseFolder);
                _items.Add(item);
                added.Add(item);
            }
            UpdateEmpty();
            if (added.Count > 0)
                SafeAsync.Run(() => LoadInfoAsync(added), XamlRoot, "convert-load-info");
        }

        /// <summary>曲の情報（番号・曲名・アーティスト・長さ）を読んで行に出し、トラック番号順に並べ直す。</summary>
        private async Task LoadInfoAsync(IReadOnlyList<ConvertItem> items)
        {
            // ライブラリ外のファイルはタグ読み取りが入るため UI スレッドの外で読む
            var tracks = await Task.Run(() => items.Select(i => _state.Library.GetOrRead(i.Path)).ToList());
            for (int k = 0; k < items.Count; k++)
            {
                var (item, track) = (items[k], tracks[k]);
                item.DiscNumber = track.DiscNumber;
                item.TrackNumber = track.TrackNumber;
                item.NumberText = track.TrackNumber > 0 ? track.TrackNumber.ToString("00") : "";
                item.Title = track.DisplayTitle;
                item.Artist = track.Artist;
                item.LengthText = track.DurationSeconds > 0 ? track.DurationText : "";
            }
            SortItems();
        }

        /// <summary>
        /// 行を フォルダ → ディスク番号 → トラック番号 → ファイル名 の順に並べる（番号の無い曲はそのフォルダの最後。タグ編集と同じ）。
        /// 変換中は並べ替えない（進捗の行が動かないように）。
        /// </summary>
        private void SortItems()
        {
            if (_cts != null)
                return;
            var sorted = _items
                .OrderBy(i => i.Folder, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.DiscNumber == 0 ? 1u : i.DiscNumber)
                .ThenBy(i => i.TrackNumber == 0 ? uint.MaxValue : i.TrackNumber)
                .ThenBy(i => Path.GetFileName(i.Path), StringComparer.OrdinalIgnoreCase)
                .ToList();
            // ObservableCollection の Move で入れ替える（作り直すと行の表示がすべて作り直しになるため）
            for (int k = 0; k < sorted.Count; k++)
            {
                int current = _items.IndexOf(sorted[k]);
                if (current != k)
                    _items.Move(current, k);
            }
        }

        private void UpdateEmpty() =>
            EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private void AddFilesButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => AddFilesButton_ClickAsync(sender, e), XamlRoot, "AddFilesButton_Click");

        private async Task AddFilesButton_ClickAsync(object sender, RoutedEventArgs e) =>
            AddPaths(await PickerHelper.PickFilesAsync(AppConfig.AudioExtensions), null);

        private void AddFolderButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => AddFolderButton_ClickAsync(sender, e), XamlRoot, "AddFolderButton_Click");

        private async Task AddFolderButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            string? folder = await PickerHelper.PickFolderAsync();
            if (folder == null)
                return;

            var files = await Task.Run(() => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList());
            AddPaths(files, folder);
        }

        private void ClearButton_Click(object sender, RoutedEventArgs e)
        {
            if (_cts != null)
                return;
            _items.Clear();
            MessageBar.IsOpen = false;
            SummaryText.Text = "";
            UpdateEmpty();
        }

        private void ItemsList_DragOver(object sender, DragEventArgs e)
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
                e.AcceptedOperation = DataPackageOperation.Copy;
        }

        /// <summary>エクスプローラーからファイル・フォルダをドロップして追加する。</summary>
        private void ItemsList_Drop(object sender, DragEventArgs e) => SafeAsync.Run(() => ItemsList_DropAsync(sender, e), XamlRoot, "ItemsList_Drop");

        private async Task ItemsList_DropAsync(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                return;

            foreach (var item in await e.DataView.GetStorageItemsAsync())
            {
                if (item is StorageFolder folder)
                {
                    var files = await Task.Run(() => Directory.EnumerateFiles(folder.Path, "*", SearchOption.AllDirectories).ToList());
                    AddPaths(files, folder.Path);
                }
                else
                {
                    AddPaths(new[] { item.Path }, null);
                }
            }
        }

        // ───────── 変換 ─────────

        /// <summary>
        /// 出力先パスを決める。出力フォルダ指定時はフォルダ追加の起点からのサブフォルダ構成を再現する。
        /// 同名ファイルがあれば「名前 (2)」のように別名にして、既存ファイルを上書きしない。
        /// </summary>
        private string OutputPathFor(ConvertItem item, AudioFormat format)
        {
            string root = _state.Settings.ConvertOutputFolder;
            string dir = item.Folder;
            if (root.Length > 0)
            {
                dir = root;
                if (item.BaseFolder != null)
                {
                    string rel = Path.GetRelativePath(Path.GetDirectoryName(item.BaseFolder.TrimEnd('\\')) ?? item.BaseFolder, item.Folder);
                    dir = Path.Combine(root, rel);
                }
            }

            string name = Path.GetFileNameWithoutExtension(item.Path);
            string ext = AudioFormatInfo.Extension(format);
            string path = Path.Combine(dir, name + ext);
            for (int i = 2; File.Exists(path) || string.Equals(path, item.Path, StringComparison.OrdinalIgnoreCase); i++)
                path = Path.Combine(dir, $"{name} ({i}){ext}");
            return path;
        }

        private void StartButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => StartButton_ClickAsync(sender, e), XamlRoot, "StartButton_Click");

        private async Task StartButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            // チェックした曲のうち、まだ変換していないものだけ（終わった曲をもう一度押しても作り直さない）
            var targets = _items.Where(i => i.IsSelected && i.Progress < 100).ToList();
            if (targets.Count == 0 || !TranscodeService.IsAvailable)
                return;

            var format = SelectedFormat;
            var preset = _state.Settings.ConvertPreset;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            UpdateButtons(running: true);
            MessageBar.IsOpen = false;

            foreach (var item in targets)
            {
                item.Progress = 0;
                item.Status = Strings.Get("Rip_Waiting");
            }

            var outputs = new List<string>();
            // 最後まで終わった（完了・失敗）曲。キャンセルしたとき、これ以外の曲の「待機中」などの表示を消すのに使う
            var finished = new HashSet<ConvertItem>();
            int done = 0, failed = 0;
            SummaryText.Text = Strings.Format("Convert_Progress", 0, targets.Count);

            // 同時実行数を絞る（ffmpeg 自体もマルチスレッドなので全部同時に走らせない）
            using var gate = new SemaphoreSlim(AppConfig.ConvertParallelism);
            var tasks = targets.Select(async item =>
            {
                await gate.WaitAsync();
                try
                {
                    if (token.IsCancellationRequested)
                        return;

                    item.Status = Strings.Get("Convert_Running");
                    string output = OutputPathFor(item, format);
                    // ライブラリ外のファイルはタグ読み取りが入るため UI スレッドの外で曲情報を得る
                    Track known = await Task.Run(() => _state.Library.GetOrRead(item.Path));
                    var progress = new Progress<double>(p => item.Progress = p * 100);
                    await TranscodeService.ConvertAsync(item.Path, output, format, preset, known.DurationSeconds, progress, token);
                    // タグが無い元ファイルでも、ライブラリがフォルダ名から補った情報を変換後に残す
                    await Task.Run(() => { try { TagService.FillMissing(output, known); } catch { } });
                    item.Progress = 100;
                    item.Status = Strings.Get("Convert_Done");
                    lock (outputs) outputs.Add(output);
                    lock (finished) finished.Add(item);
                }
                catch (OperationCanceledException)
                {
                    // 表示は、全部終わったあとにまとめて消す（下の「キャンセルしたとき」）
                }
                catch (Exception ex)
                {
                    item.Progress = 0;
                    item.Status = Strings.Get("Convert_Failed") + ": " + ex.Message;
                    Interlocked.Increment(ref failed);
                    lock (finished) finished.Add(item);
                }
                finally
                {
                    gate.Release();
                    int n = Interlocked.Increment(ref done);
                    // ここは UI スレッドで動く（await が元のスレッドへ戻るため）。直接書き換えないと、後から届いた更新が
                    // 終了後に消した「n / 全体」の表示を上書きしてしまう
                    if (DispatcherQueue.HasThreadAccess)
                        SummaryText.Text = Strings.Format("Convert_Progress", n, targets.Count);
                    else
                        DispatcherQueue.TryEnqueue(() => { if (_cts != null) SummaryText.Text = Strings.Format("Convert_Progress", n, targets.Count); });
                }
            }).ToList();

            await Task.WhenAll(tasks);

            // キャンセルしたとき: 終わっていない曲（待機中・変換中）の状態の文字と進捗を消し、変換前の見た目に戻す（CD 取り込みと同じ）。
            // 完了・失敗した曲は結果が分かるように残す
            if (token.IsCancellationRequested)
            {
                foreach (var item in targets.Where(t => !finished.Contains(t)))
                {
                    item.Status = "";
                    item.Progress = 0;
                }
            }

            SummaryText.Text = "";
            if (token.IsCancellationRequested)
                ShowMessage(InfoBarSeverity.Informational, Strings.Get("Convert_Canceled"));
            else
                ShowMessage(failed == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                    Strings.Format("Convert_Finished", outputs.Count, failed));
            _cts.Dispose();
            _cts = null;
            UpdateButtons(running: false);

            // ライブラリのフォルダ内に出力したものはすぐ一覧に出す
            if (outputs.Count > 0)
                await _state.Library.RefreshFilesAsync(outputs);
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

        private void ShowMessage(InfoBarSeverity severity, string message)
        {
            MessageBar.Severity = severity;
            MessageBar.Message = message;
            MessageBar.IsOpen = true;
        }

        private void UpdateButtons(bool running)
        {
            StartButton.IsEnabled = !running && TranscodeService.IsAvailable;
            CancelButton.IsEnabled = running;
            FormatCombo.IsEnabled = !running;
            PresetCombo.IsEnabled = !running && !AudioFormatInfo.IsLossless(SelectedFormat);
        }
    }
}
