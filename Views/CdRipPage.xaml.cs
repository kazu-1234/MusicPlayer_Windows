using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using MusicPlayer.Models;
using MusicPlayer.Services;
using Windows.Storage.Streams;

namespace MusicPlayer.Views
{
    /// <summary>取り込みリストの 1 トラック（曲名・アーティストは画面から直接編集できる）。</summary>
    public sealed class RipTrackItem : INotifyPropertyChanged
    {
        public int Index { get; init; }
        public int Number { get; init; }
        public string NumberText => Number.ToString("00");
        public string LengthText { get; init; } = "";

        public bool IsSelected { get; set; } = true;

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
    /// CD 取り込み。目次を読む → MusicBrainz で曲名を取得 → 選んだ形式で書き出し → タグとジャケットを書き込む。
    /// CD の読み取り（ドライブ）と変換（CPU）は同時に進められるので、読み終えた曲から順に裏で変換する。
    /// </summary>
    public sealed partial class CdRipPage : Page
    {
        private static readonly AudioFormat[] Formats =
            { AudioFormat.Flac, AudioFormat.Mp3, AudioFormat.Aac, AudioFormat.Wav };

        private readonly AppState _state = App.Runtime.AppState;
        private readonly ObservableCollection<RipTrackItem> _tracks = new();
        private List<CdReleaseInfo> _releases = new();
        private CdDisc? _disc;
        private byte[]? _cover;

        /// <summary>_cover の元の幅・高さ（px）。読めない・画像なしは 0。</summary>
        private uint _coverOriginalWidth, _coverOriginalHeight;

        /// <summary>指定できる大きさの上限（＝初期値）。元の大きさ、長辺が 2000 を超える画像はそこまで縮めた大きさ。</summary>
        private uint _coverMaxWidth, _coverMaxHeight;

        /// <summary>埋め込む大きさ（入力欄の「幅×高さ」を確定した値）。</summary>
        private uint _coverWidth, _coverHeight;

        /// <summary>「幅×高さ」の入力を読む。区切りは ×・x・X・*（全角の ｘ・Ｘ・＊ も）。数字の前後の空白は無視する。</summary>
        private static readonly Regex CoverSizeRegex = new(@"^\s*(\d+)\s*[×xX*ｘＸ＊]\s*(\d+)\s*$");

        private CancellationTokenSource? _cts;
        private bool _initializing;

        /// <summary>「CD ドライブが見つかりません」を出しているか（ドライブが見つかったら消すため）。</summary>
        private bool _noDriveShown;

        /// <summary>
        /// ドライブが 1 台も無いあいだ、AppConfig.CdDrivePollMs ごとに探し直すタイマー。
        /// USB ドライブを後からつないだときや認識が遅れたときに、画面を開き直さなくても使えるようにする。
        /// </summary>
        private readonly DispatcherTimer _drivePollTimer = new() { Interval = TimeSpan.FromMilliseconds(AppConfig.CdDrivePollMs) };

        /// <summary>保存先の履歴（OutputCombo の中身。新しい順）。</summary>
        private readonly ObservableCollection<string> _folderHistory = new();

        public CdRipPage()
        {
            InitializeComponent();
            TracksList.ItemsSource = _tracks;
            OutputCombo.ItemsSource = _folderHistory;
            // 左側の幅とアートの表示の大きさは AppConfig で調整する（XAML からは AppConfig を直接参照できないため）
            LeftPaneColumn.Width = new GridLength(AppConfig.RipLeftPaneWidth);
            CoverHost.Width = CoverHost.Height = AppConfig.RipCoverPreviewSize;
            _drivePollTimer.Tick += (_, _) => RefreshDrives();
            // 表示していないあいだは探さない（ページはキャッシュされて残るため、離れたら止める）
            Unloaded += (_, _) => _drivePollTimer.Stop();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (_cts != null)
                return; // 取り込み中に戻ってきたときは表示をそのまま保つ

            _initializing = true;
            FormatCombo.Items.Clear();
            foreach (var f in Formats)
                FormatCombo.Items.Add(AudioFormatInfo.DisplayName(f));
            FormatCombo.SelectedIndex = Math.Max(0, Array.IndexOf(Formats, _state.Settings.RipFormat));
            RefreshPresets();
            _initializing = false;

            RefreshFolderHistory();
            _initializing = true;
            AutoCoverCheck.IsChecked = _state.Settings.RipAutoCover;
            _initializing = false;
            RefreshDrives();
            UpdateRipButton();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _drivePollTimer.Stop();
        }

        /// <summary>ドライブの一覧を開いたときも探し直す（後からつないだドライブを選べるように）。</summary>
        private void DriveCombo_DropDownOpened(object? sender, object e) => RefreshDrives();

        /// <summary>
        /// CD ドライブの一覧を作り直す（選んでいたドライブはそのまま）。
        /// 以前はページを開いたときにしか作っておらず、そのとき見つからないと「見つかりません」が出たまま
        /// 読み込みボタンも押せなかった。見つかったらメッセージを消してボタンを有効にする。
        /// </summary>
        private void RefreshDrives()
        {
            if (_cts != null)
                return; // 取り込み中はドライブの選択を変えない

            var drives = CdRipService.GetDrives().Select(d => $"{d}:").ToList();
            var current = DriveCombo.Items.Cast<string>().ToList();
            if (!drives.SequenceEqual(current))
            {
                var selectedDrive = DriveCombo.SelectedItem as string;
                DriveCombo.Items.Clear();
                foreach (string d in drives)
                    DriveCombo.Items.Add(d);
                DriveCombo.SelectedItem = selectedDrive != null && drives.Contains(selectedDrive) ? selectedDrive : null;
            }
            if (DriveCombo.SelectedIndex < 0 && DriveCombo.Items.Count > 0)
                DriveCombo.SelectedIndex = 0;

            bool hasDrive = DriveCombo.Items.Count > 0;
            ReadButton.IsEnabled = EjectButton.IsEnabled = hasDrive;
            if (!hasDrive)
            {
                if (!_noDriveShown)
                    ShowMessage(InfoBarSeverity.Warning, Strings.Get("Rip_NoDrive"));
                _noDriveShown = true;
                // 見つかるまで探し続ける
                if (!_drivePollTimer.IsEnabled)
                    _drivePollTimer.Start();
            }
            else
            {
                _drivePollTimer.Stop();
                if (_noDriveShown)
                {
                    _noDriveShown = false;
                    MessageBar.IsOpen = false;
                }
            }
        }

        private AudioFormat SelectedFormat => Formats[Math.Max(0, FormatCombo.SelectedIndex)];

        private char? SelectedDrive => (DriveCombo.SelectedItem as string)?[0];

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
            PresetCombo.SelectedIndex = (int)_state.Settings.RipPreset;
            PresetCombo.IsEnabled = true;
        }

        private void FormatCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || FormatCombo.SelectedIndex < 0)
                return;

            _state.Settings.RipFormat = SelectedFormat;
            _state.Settings.Save();
            _initializing = true;
            RefreshPresets();
            _initializing = false;
            UpdateRipButton();
        }

        private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || PresetCombo.SelectedIndex < 0 || AudioFormatInfo.IsLossless(SelectedFormat))
                return;

            _state.Settings.RipPreset = (QualityPreset)PresetCombo.SelectedIndex;
            _state.Settings.Save();
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => BrowseButton_ClickAsync(sender, e), XamlRoot, "BrowseButton_Click");

        private async Task BrowseButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            string? folder = await PickerHelper.PickFolderAsync();
            if (folder == null)
                return;

            _state.Settings.RipFolder = folder;
            RefreshFolderHistory();
            _state.Settings.Save();
        }

        // ───────── 保存先の履歴 ─────────

        /// <summary>
        /// 履歴を設定から作り直し、今の保存先を選ぶ。今の保存先が履歴に無ければ先頭に足す
        /// （参照で選んだとき・設定画面で変えたとき・初めて開いたとき）。件数は AppConfig.RipFolderHistoryMax まで。
        /// </summary>
        private void RefreshFolderHistory()
        {
            var settings = _state.Settings;
            var history = settings.RipFolderHistory;
            string current = settings.RipFolder;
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
            UpdateRipButton();
        }

        /// <summary>履歴から保存先を選んだ。</summary>
        private void OutputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing || OutputCombo.SelectedItem is not string folder)
                return;
            _state.Settings.RipFolder = folder;
            _state.Settings.Save();
            UpdateRipButton();
        }

        /// <summary>
        /// × は開いた一覧の行にだけ出す。閉じた欄（今選んでいる保存先の表示）にも同じ見た目が使われるが、
        /// そこに × があると「欄を消す」ボタンに見えて紛らわしいので隠す（一覧の行かどうかは ComboBoxItem の中かで見分ける）。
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
        /// 履歴の行の × を押した: その保存先を履歴から消す（フォルダ自体は消さない）。
        /// 選んでいた保存先を消したときは、残っている履歴の先頭を選ぶ。履歴が空になったら保存先は未設定になる。
        /// </summary>
        private void RemoveFolderButton_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.Tag is not string folder)
                return;
            var settings = _state.Settings;
            settings.RipFolderHistory.RemoveAll(p => string.Equals(p, folder, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(settings.RipFolder, folder, StringComparison.OrdinalIgnoreCase))
                settings.RipFolder = settings.RipFolderHistory.FirstOrDefault() ?? "";
            settings.Save();
            RefreshFolderHistory();
        }

        private void ShowMessage(InfoBarSeverity severity, string message)
        {
            _noDriveShown = false; // 別のメッセージで上書きしたら、ドライブが見つかっても消さない
            MessageBar.Severity = severity;
            MessageBar.Message = message;
            MessageBar.IsOpen = true;
        }

        /// <summary>WAV 以外は ffmpeg が必要。ディスクを読んでいて、ffmpeg 条件を満たすときだけ開始できる。</summary>
        private void UpdateRipButton()
        {
            bool needsFfmpeg = SelectedFormat != AudioFormat.Wav;
            // 保存先が未設定（履歴を全部消した）ときも始められない
            RipButton.IsEnabled = _cts == null && _disc != null && _state.Settings.RipFolder.Length > 0
                                  && (!needsFfmpeg || TranscodeService.IsAvailable);
            if (needsFfmpeg && !TranscodeService.IsAvailable)
                ShowMessage(InfoBarSeverity.Warning, Strings.Get("Rip_FfmpegMissing"));
        }

        // ───────── ディスク読み込み・曲情報 ─────────

        private void ReadButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => ReadButton_ClickAsync(sender, e), XamlRoot, "ReadButton_Click");

        private async Task ReadButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            RefreshDrives(); // 押した時点のドライブで読む（つなぎ直したドライブにも対応）
            if (SelectedDrive is not char drive)
                return;

            MessageBar.IsOpen = false;
            ReadButton.IsEnabled = false;
            _tracks.Clear();
            _releases.Clear();
            ReleaseCombo.Items.Clear();
            ReleaseCombo.IsEnabled = false;
            _cover = null;
            CoverImage.Source = null;
            _disc = null;

            try
            {
                _disc = await CdRipService.ReadDiscAsync(drive);
                for (int i = 0; i < _disc.AudioTracks.Count; i++)
                {
                    _tracks.Add(new RipTrackItem
                    {
                        Index = i,
                        Number = _disc.AudioTracks[i].Number,
                        LengthText = Track.FormatDuration(_disc.TrackSeconds(i)),
                        Title = Strings.Format("Rip_TrackDefault", _disc.AudioTracks[i].Number)
                    });
                }
                EmptyText.Visibility = Visibility.Collapsed;
                DiscBox.Text = "1";
                DiscCountBox.Text = "1";
                await LookupAsync();
            }
            catch (Exception ex)
            {
                ShowMessage(InfoBarSeverity.Error, Strings.Get("Rip_ReadFailed") + " " + ex.Message);
                EmptyText.Visibility = Visibility.Visible;
            }
            finally
            {
                ReadButton.IsEnabled = true;
                UpdateRipButton();
            }
        }

        /// <summary>
        /// MusicBrainz で候補を探す。見つからない（または取得に失敗した）ときは gnudb を予備として探す。
        /// どちらにも無ければ手入力してもらう。
        /// </summary>
        private async Task LookupAsync()
        {
            if (_disc == null)
                return;

            string? mbError = null;
            try
            {
                _releases = await MusicBrainzClient.LookupAsync(_disc.DiscId, _disc.TocQuery, _disc.AudioTracks.Count, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _releases = new List<CdReleaseInfo>();
                mbError = ex.Message;
                AppRuntime.AppendLifetimeLog($"cd-lookup-musicbrainz-failed {ex.GetType().Name}: {ex.Message}");
            }

            if (_releases.Count == 0)
            {
                try
                {
                    _releases = await GnudbClient.LookupAsync(_disc, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    // 予備の取得先の失敗は記録だけ（MusicBrainz の結果に応じたメッセージを出す）
                    AppRuntime.AppendLifetimeLog($"cd-lookup-gnudb-failed {ex.GetType().Name}: {ex.Message}");
                }
            }

            else
            {
                await FillMissingGenreAsync();
            }

            if (_releases.Count == 0)
            {
                if (mbError != null)
                    ShowMessage(InfoBarSeverity.Warning, Strings.Get("Rip_LookupFailed") + " " + mbError);
                else
                    ShowMessage(InfoBarSeverity.Informational, Strings.Get("Rip_NotFound"));
                return;
            }

            foreach (var r in _releases)
                ReleaseCombo.Items.Add(r.Display);
            ReleaseCombo.IsEnabled = true;
            ReleaseCombo.SelectedIndex = 0; // → ReleaseCombo_SelectionChanged で反映
        }

        private void ReleaseCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => SafeAsync.Run(() => ReleaseCombo_SelectionChangedAsync(sender, e), XamlRoot, "ReleaseCombo_SelectionChanged");

        private async Task ReleaseCombo_SelectionChangedAsync(object sender, SelectionChangedEventArgs e)
        {
            int index = ReleaseCombo.SelectedIndex;
            if (index < 0 || index >= _releases.Count)
                return;

            var release = _releases[index];
            AlbumBox.Text = release.Title;
            AlbumArtistBox.Text = release.Artist;
            YearBox.Text = release.Year;
            DiscBox.Text = release.DiscNumber.ToString();
            DiscCountBox.Text = release.DiscCount.ToString();
            // ジャンルも MusicBrainz にあれば自動で入れる（無ければ手入力した値を残す）
            if (release.Genre.Length > 0)
                GenreBox.Text = release.Genre;

            // 曲番号で対応付ける（MusicBrainz 側の曲数がずれていても分かる範囲だけ埋める）
            foreach (var item in _tracks)
            {
                var info = release.Tracks.FirstOrDefault(t => t.Number == item.Index + 1);
                if (info != null)
                {
                    item.Title = info.Title;
                    item.Artist = info.Artist;
                }
            }

            // アルバムアートの自動取得がオフなら、今の画像（手で選んだもの・無し）のままにする
            if (_state.Settings.RipAutoCover)
                await LoadCoverAsync(index);
        }

        /// <summary>選んでいる候補のアルバムアートを取って表示する（取れなければ空）。</summary>
        private async Task LoadCoverAsync(int index)
        {
            if (index < 0 || index >= _releases.Count)
                return;
            var cover = await FindCoverAsync(_releases[index]);
            // 取っている間に別の候補を選んだ・自動取得を切ったときは、古い結果で上書きしない
            if (ReleaseCombo.SelectedIndex != index || !_state.Settings.RipAutoCover)
                return;
            await SetCoverAsync(cover);
        }

        /// <summary>
        /// 表示・取り込みに使うアルバムアートを替える。大きさの入力欄には、その画像の元の大きさ（長辺）を入れ、
        /// それより大きい値は入れられないようにする（拡大はしない）。画像が無ければ入力欄は使えなくする。
        /// </summary>
        private async Task SetCoverAsync(byte[]? cover)
        {
            _cover = cover;
            CoverImage.Source = cover == null ? null : await ToBitmapAsync(cover);
            var (_, width, height, _) = cover == null ? ("", 0u, 0u, 0u) : FlacWmpWriter.ReadImageInfo(cover);
            _coverOriginalWidth = width;
            _coverOriginalHeight = height;

            // 上限（＝初期値）: 長辺が AppConfig.EmbeddedCoverMaxSize を超える画像は、縦横比を保ってそこまで縮めた大きさ。
            // 計算は ImageUtil.ResizeToJpegAsync と同じ切り捨てにして、出した数字と実際の大きさがずれないようにする
            uint longSide = Math.Max(width, height);
            double scale = longSide == 0 ? 1.0 : Math.Min(1.0, (double)AppConfig.EmbeddedCoverMaxSize / longSide);
            _coverMaxWidth = width == 0 ? 0 : Math.Max(1, (uint)(width * scale));
            _coverMaxHeight = height == 0 ? 0 : Math.Max(1, (uint)(height * scale));
            _coverWidth = _coverMaxWidth;
            _coverHeight = _coverMaxHeight;

            // 大きさが読めない画像（未知の形式など）は指定できないので、そのまま埋め込む
            CoverSizeBox.IsEnabled = longSide > 0;
            ShowCoverSize();
        }

        /// <summary>入力欄に今の「幅×高さ」を出す（画像が無ければ空にして PlaceholderText の — を見せる）。</summary>
        private void ShowCoverSize()
            => CoverSizeBox.Text = _coverWidth > 0 && _coverHeight > 0 ? $"{_coverWidth}×{_coverHeight}" : "";

        /// <summary>
        /// 入力欄の「幅×高さ」を読み取って確定する。区切りは ×・x・X・*（全角も可）。
        /// 片方だけ変えたときは、もう片方を元の縦横比から計算する。両方変えたときはそのまま使う。
        /// どちらも 上限（初期値）を超えないように、AppConfig.RipCoverMinSize を下回らないようにそろえる。読めなければ前の値に戻す。
        /// </summary>
        private void ApplyCoverSizeText()
        {
            if (_coverMaxWidth == 0 || _coverMaxHeight == 0)
                return;
            var m = CoverSizeRegex.Match(CoverSizeBox.Text);
            if (m.Success && uint.TryParse(m.Groups[1].Value, out uint w) && uint.TryParse(m.Groups[2].Value, out uint h))
            {
                bool widthChanged = w != _coverWidth, heightChanged = h != _coverHeight;
                if (widthChanged && !heightChanged)
                    h = (uint)Math.Round((double)w * _coverOriginalHeight / _coverOriginalWidth);
                else if (heightChanged && !widthChanged)
                    w = (uint)Math.Round((double)h * _coverOriginalWidth / _coverOriginalHeight);
                _coverWidth = ClampCoverSide(w, _coverMaxWidth);
                _coverHeight = ClampCoverSide(h, _coverMaxHeight);
            }
            ShowCoverSize();
        }

        /// <summary>1 辺を 下限〜上限 に収める（元が下限より小さい画像は、その元の大きさを下限にする）。</summary>
        private static uint ClampCoverSide(uint value, uint max)
            => Math.Clamp(value, Math.Min((uint)AppConfig.RipCoverMinSize, max), max);

        private void CoverSizeBox_LostFocus(object sender, RoutedEventArgs e) => ApplyCoverSizeText();

        private void CoverSizeBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            // Enter で確定する（TextBox は 1 行なので Enter で改行は入らない）
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                ApplyCoverSizeText();
                e.Handled = true;
            }
        }

        /// <summary>
        /// 取り込みで埋め込む画像。指定の大きさが元の大きさと同じなら、画像は手を加えずにそのまま
        /// （Mp3tag と同じく再圧縮しない）。違うときだけ、その大きさにした JPEG にする（長辺 2000 超の画像は必ず縮む）。
        /// </summary>
        private async Task<byte[]?> CoverForEmbeddingAsync()
        {
            if (_cover == null)
                return null;
            // 取り込み開始を押す直前に入力欄を書き換えていた場合も、その値を使う
            ApplyCoverSizeText();
            if (_coverWidth == 0 || _coverHeight == 0
                || (_coverWidth == _coverOriginalWidth && _coverHeight == _coverOriginalHeight))
                return _cover;
            return await ImageUtil.ResizeToJpegExactAsync(_cover, _coverWidth, _coverHeight, AppConfig.EmbeddedCoverJpegQuality);
        }

        /// <summary>
        /// 左側の最小の高さを表示域（スクロールの内側）に合わせる。こうするとアルバムのカードが余りの高さまで伸び、
        /// 下端が右の曲一覧の下端とそろう。窓が低く中身が入りきらないときは、最小の高さより中身が大きくなってスクロールする。
        /// </summary>
        private void LeftScroll_SizeChanged(object sender, SizeChangedEventArgs e)
            => LeftPanel.MinHeight = Math.Max(0, e.NewSize.Height - LeftScroll.Padding.Top - LeftScroll.Padding.Bottom);

        /// <summary>
        /// 「アルバムアートを自動取得」の切り替え。オンにしたときは、選んでいる候補の画像をすぐ取る。
        /// オフにしても、取得済みの画像は消さない（そのまま取り込みに使うか、手で替えられる）。
        /// </summary>
        private void AutoCoverCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing)
                return;
            _state.Settings.RipAutoCover = AutoCoverCheck.IsChecked == true;
            _state.Settings.Save();
            if (_state.Settings.RipAutoCover && _cover == null)
                SafeAsync.Run(() => LoadCoverAsync(ReleaseCombo.SelectedIndex), XamlRoot, "AutoCoverCheck_Changed");
        }

        /// <summary>
        /// MusicBrainz にジャンルが登録されていない候補は、gnudb の同じ CD のジャンルで補う
        /// （WMP で取り込んだ曲と同じく、ジャンルも入れるため）。gnudb にも無い・失敗したときは空のまま。
        /// </summary>
        private async Task FillMissingGenreAsync()
        {
            if (_disc == null || _releases.All(r => r.Genre.Length > 0))
                return;
            try
            {
                var gnudb = await GnudbClient.LookupAsync(_disc, CancellationToken.None);
                string genre = gnudb.Select(r => r.Genre).FirstOrDefault(g => g.Length > 0) ?? "";
                if (genre.Length == 0)
                    return;
                foreach (var r in _releases.Where(r => r.Genre.Length == 0))
                    r.Genre = genre;
            }
            catch (Exception ex)
            {
                AppRuntime.AppendLifetimeLog($"cd-genre-gnudb-failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// 候補のジャケットを取る。gnudb の候補には MusicBrainz の ID が無いので、
        /// アルバム名とアーティストで MusicBrainz を検索し、最初に見つかったアルバムの表紙を使う。無ければ null。
        /// </summary>
        private static async Task<byte[]?> FindCoverAsync(CdReleaseInfo release)
        {
            // 取り込み時に大きさを選ぶので、ここでは縮めずに元の大きさのまま取る
            if (release.ReleaseId.Length > 0)
                return await MusicBrainzClient.GetCoverAsync(release.ReleaseId, CancellationToken.None, fitForEmbedding: false,
                    releaseGroupId: release.ReleaseGroupId);
            if (release.Title.Length == 0)
                return null;

            try
            {
                // 1 件目に表紙が無ければ諦める（別のアルバムの表紙を拾わないため）
                var found = await MusicBrainzClient.SearchReleasesAsync(release.Title, release.Artist, CancellationToken.None);
                if (found.Count > 0)
                    return await MusicBrainzClient.GetCoverAsync(found[0].ReleaseId, CancellationToken.None, fitForEmbedding: false);
            }
            catch (Exception ex)
            {
                AppRuntime.AppendLifetimeLog($"cd-cover-search-failed {ex.GetType().Name}: {ex.Message}");
            }
            return null;
        }

        private void ChangeCoverButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => ChangeCoverButton_ClickAsync(sender, e), XamlRoot, "ChangeCoverButton_Click");

        private async Task ChangeCoverButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            string? path = await PickerHelper.PickImageAsync();
            if (path == null)
                return;

            // 選んだ画像は元のまま持ち、大きさの入力欄にその元の大きさを出す（縮めるかは取り込み時に決める）
            await SetCoverAsync(await File.ReadAllBytesAsync(path));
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

        private void EjectButton_Click(object sender, RoutedEventArgs e)
        {
            if (SelectedDrive is not char drive)
                return;
            try { CdRipService.Eject(drive); }
            catch (Exception ex) { ShowMessage(InfoBarSeverity.Error, ex.Message); }
        }

        // ───────── 取り込み ─────────

        private void RipButton_Click(object sender, RoutedEventArgs e) => SafeAsync.Run(() => RipButton_ClickAsync(sender, e), XamlRoot, "RipButton_Click");

        private async Task RipButton_ClickAsync(object sender, RoutedEventArgs e)
        {
            if (_disc == null)
                return;

            var targets = _tracks.Where(t => t.IsSelected).ToList();
            if (targets.Count == 0)
                return;

            var format = SelectedFormat;
            var preset = _state.Settings.RipPreset;
            string album = AlbumBox.Text.Trim();
            string albumArtist = AlbumArtistBox.Text.Trim();
            uint.TryParse(YearBox.Text.Trim(), out uint year);
            uint.TryParse(DiscBox.Text.Trim(), out uint discNo);
            uint.TryParse(DiscCountBox.Text.Trim(), out uint discCount);
            string genre = GenreBox.Text.Trim();
            byte[]? cover = await CoverForEmbeddingAsync();

            // 保存先: <ルート>\<形式>\<アーティスト>\<アルバム>\曲名.ext
            // フォルダ名はアルバム名だけにする（複数枚組でも [Disc N] は付けない。ディスク番号はタグに入る）
            string albumFolderName = PlaylistService.SanitizeFileName(album.Length > 0 ? album : Strings.Get("Common_UnknownAlbum"));
            string folder = Path.Combine(_state.Settings.RipFolder, AudioFormatInfo.FolderName(format),
                PlaylistService.SanitizeFileName(albumArtist.Length > 0 ? albumArtist : Strings.Get("Common_UnknownArtist")),
                albumFolderName);
            string tempDir = Path.Combine(Path.GetTempPath(), "MusicPlayerRip");
            Directory.CreateDirectory(tempDir);

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            RipButton.IsEnabled = false;
            CancelButton.IsEnabled = true;
            ReadButton.IsEnabled = false;
            MessageBar.IsOpen = false;

            var outputs = new List<string>();
            // 最後まで終わった（完了・失敗）曲。キャンセルしたとき、これ以外の曲の「待機中」などの表示を消すのに使う
            var finished = new HashSet<RipTrackItem>();
            // この取り込みで使ったファイル名（同じ曲名が 2 曲あるとき、後の曲が前の曲を上書きしないように）
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var encodeTasks = new List<Task>();
            using var encodeGate = new SemaphoreSlim(AppConfig.ConvertParallelism);
            int errors = 0;

            foreach (var item in targets)
            {
                item.Progress = 0;
                item.Status = Strings.Get("Rip_Waiting");
            }

            try
            {
                foreach (var item in targets)
                {
                    token.ThrowIfCancellationRequested();
                    string title = item.Title.Trim().Length > 0 ? item.Title.Trim() : Strings.Format("Rip_TrackDefault", item.Number);
                    string dest = Path.Combine(folder, UniqueFileName(PlaylistService.SanitizeFileName(title), AudioFormatInfo.Extension(format), usedNames));
                    string wav = Path.Combine(tempDir, $"{Guid.NewGuid():N}.wav");
                    bool needsEncode = format != AudioFormat.Wav;

                    // 1) CD → WAV（変換ありなら進捗の前半 70% をこの工程に割り当てる）
                    item.Status = Strings.Get("Rip_Reading");
                    double readShare = needsEncode ? 70 : 100;
                    var readProgress = new Progress<double>(p => item.Progress = p * readShare);
                    int badSectors = await CdRipService.RipTrackToWavAsync(_disc, item.Index, wav, readProgress, token);

                    // WMP で取り込んで Mp3tag でジャケットを入れたファイルと同じ項目（全形式で共通）
                    var wmpTags = new FlacWmpTags
                    {
                        Title = title,
                        CdToc = _disc.WmpToc,
                        Artist = item.Artist.Trim().Length > 0 ? item.Artist.Trim() : albumArtist,
                        Album = album,
                        Genre = genre,
                        AlbumArtist = albumArtist,
                        Year = year,
                        TrackNumber = (uint)item.Number,
                        // 1 枚ものは WMP と同じくディスク番号を書かない
                        DiscNumber = discCount > 1 ? discNo : 0
                    };

                    // 2) 変換・タグ書き込み（CD の次の曲の読み取りと並行して裏で行う）
                    await encodeGate.WaitAsync(token);
                    encodeTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            Directory.CreateDirectory(folder);
                            if (needsEncode)
                            {
                                DispatcherQueue.TryEnqueue(() => item.Status = Strings.Get("Rip_Encoding"));
                                var encodeProgress = new Progress<double>(p => DispatcherQueue.TryEnqueue(() => item.Progress = readShare + p * (100 - readShare)));
                                await TranscodeService.ConvertAsync(wav, dest, format, preset, _disc.TrackSeconds(item.Index), encodeProgress, token);
                            }
                            else
                            {
                                File.Move(wav, dest, overwrite: true);
                            }

                            // どの形式でも同じ項目を書く（FLAC はブロックの並びまで合わせる専用の処理。WAV にはジャケットを入れない）
                            if (format == AudioFormat.Flac)
                                FlacWmpWriter.Write(dest, wmpTags, cover);
                            else
                                TagService.WriteRipTags(dest, wmpTags, cover);
                            lock (outputs) outputs.Add(dest);
                            lock (finished) finished.Add(item);
                            DispatcherQueue.TryEnqueue(() =>
                            {
                                item.Progress = 100;
                                item.Status = badSectors == 0 ? Strings.Get("Convert_Done") : Strings.Format("Rip_DoneWithErrors", badSectors);
                            });
                        }
                        catch (OperationCanceledException)
                        {
                            // 表示は、全部終わったあとにまとめて消す（下の「キャンセルしたとき」）
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref errors);
                            lock (finished) finished.Add(item);
                            DispatcherQueue.TryEnqueue(() => item.Status = Strings.Get("Convert_Failed") + ": " + ex.Message);
                        }
                        finally
                        {
                            try { if (File.Exists(wav)) File.Delete(wav); } catch { }
                            encodeGate.Release();
                        }
                    }));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                errors++;
                ShowMessage(InfoBarSeverity.Error, Strings.Get("Rip_ReadFailed") + " " + ex.Message);
            }

            await Task.WhenAll(encodeTasks);

            // キャンセルしたとき: 終わっていない曲（待機中・読み取り中・変換中）の状態の文字と進捗を消し、取り込み前の見た目に戻す。
            // 完了・失敗した曲は結果が分かるように残す
            if (token.IsCancellationRequested)
            {
                foreach (var item in targets.Where(t => !finished.Contains(t)))
                {
                    item.Status = "";
                    item.Progress = 0;
                }
            }

            if (!MessageBar.IsOpen)
            {
                if (token.IsCancellationRequested)
                    ShowMessage(InfoBarSeverity.Informational, Strings.Get("Convert_Canceled"));
                else
                    ShowMessage(errors == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                        Strings.Format("Rip_Finished", outputs.Count, folder));
            }

            _cts.Dispose();
            _cts = null;
            CancelButton.IsEnabled = false;
            ReadButton.IsEnabled = true;
            UpdateRipButton();

            if (outputs.Count > 0)
                await _state.Library.RefreshFilesAsync(outputs);
        }

        /// <summary>
        /// 取り込むファイルの名前（曲名だけ。トラック番号は付けない。番号はタグに入る）。
        /// 同じ取り込みの中で同じ名前が出たら「曲名 (2)」のように番号を付けて分ける。
        /// </summary>
        private static string UniqueFileName(string baseName, string extension, HashSet<string> used)
        {
            string name = baseName + extension;
            for (int n = 2; !used.Add(name); n++)
                name = $"{baseName} ({n}){extension}";
            return name;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();
    }
}
