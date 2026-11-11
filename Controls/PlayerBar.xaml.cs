using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.Views;

namespace MusicPlayer.Controls
{
    /// <summary>
    /// 画面下部に常に表示する再生バー。PlaybackService のイベントで表示を更新し、
    /// 再生位置だけはタイマーで定期的に読み直す（MediaPlayer は位置変化のイベントを出さないため）。
    /// </summary>
    public sealed partial class PlayerBar : UserControl
    {
        private PlaybackService? _playback;
        private readonly DispatcherTimer _positionTimer = new()
        {
            Interval = TimeSpan.FromMilliseconds(AppConfig.PositionUpdateIntervalMs)
        };

        /// <summary>タイマーがスライダーを動かしている最中（ユーザー操作によるシークと区別する）。</summary>
        private bool _updatingSlider;

        /// <summary>つまみをドラッグ中（離したときにまとめてシークする）。</summary>
        private bool _seekDragging;

        // ── シークバーの見た目 ──
        // つまみと塗りは SmoothSeekOverlay が描画側（Composition）のアニメーションで動かす。
        // ここでは「基準にした位置（_anchorSeconds）と、その時点からの経過時間」で今の位置を推定し、
        // 250ms ごとに読む実際の位置と大きくずれたときだけ、アニメーションを作り直す。

        /// <summary>基準にした再生位置（秒）。</summary>
        private double _anchorSeconds;

        /// <summary>基準にした時点からの経過時間を測る。</summary>
        private readonly Stopwatch _sinceAnchor = new();

        /// <summary>再生中か（状態変化のイベントで覚えておく）。</summary>
        private bool _isPlaying;

        /// <summary>シークバーの塗り・つまみを描く部品。</summary>
        private readonly SmoothSeekOverlay _seekOverlay;

        /// <summary>アニメーションを作ったときの曲の長さ（秒）。長さが分かった・変わったら作り直す。</summary>
        private double _overlayDuration = -1;

        /// <summary>マウスがシークバーの上にあるか・押しているか（つまみの見た目を変える）。</summary>
        private bool _seekPointerOver;

        /// <summary>ミュート前の音量（ミュート解除で戻す）。</summary>
        private double _volumeBeforeMute = AppConfig.DefaultVolume;

        private bool _initializing;

        /// <summary>左側の曲情報がクリックされた（MainWindow が再生中画面へ移動する）。</summary>
        public event EventHandler? NowPlayingRequested;

        /// <summary>アーティスト名が押された（MainWindow がそのアーティストのページへ移動する）。</summary>
        public event Action<Track>? ArtistRequested;

        /// <summary>アルバム名が押された（MainWindow がそのアルバムのページへ移動する）。</summary>
        public event Action<Track>? AlbumRequested;

        public PlayerBar()
        {
            InitializeComponent();
            _positionTimer.Tick += (_, _) => UpdatePosition();

            A11y.Label(ShuffleButton, Strings.Get("Player_Shuffle"));
            A11y.Label(PreviousButton, Strings.Get("Player_Previous"));
            A11y.Label(PlayPauseButton, Strings.Get("Player_PlayPause"));
            A11y.Label(NextButton, Strings.Get("Player_Next"));
            A11y.Label(MuteButton, Strings.Get("Player_Mute"));
            A11y.Label(NowPlayingButton, Strings.Get("Player_OpenNowPlaying"));
            ApplySizes();
            ArtistAlbum.ArtistClick += track => ArtistRequested?.Invoke(track);
            ArtistAlbum.AlbumClick += track => AlbumRequested?.Invoke(track);

            _seekOverlay = new SmoothSeekOverlay(SeekSlider, SeekOverlay, SeekFill, SeekThumb, SeekThumbInner);

            // Slider は内部でポインター操作を処理済み（Handled）にするため、handledEventsToo で受け取る
            SeekSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) =>
            {
                _seekDragging = true;
                _seekOverlay.SetPointerState(over: true, pressed: true);
            }), true);
            SeekSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => EndSeekDrag()), true);
            SeekSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndSeekDrag()), true);
            // 重ねたつまみは Slider の見た目の変化を受けないので、マウスが乗ったときの拡大はここで行う
            SeekSlider.AddHandler(PointerEnteredEvent, new PointerEventHandler((_, _) => SetSeekPointerOver(true)), true);
            SeekSlider.AddHandler(PointerExitedEvent, new PointerEventHandler((_, _) => SetSeekPointerOver(false)), true);
            SeekSlider.IsEnabledChanged += (_, _) => UpdateSeekOverlayEnabled();
            UpdateSeekOverlayEnabled();
        }

        private void SetSeekPointerOver(bool over)
        {
            _seekPointerOver = over;
            _seekOverlay.SetPointerState(over, pressed: _seekDragging);
        }

        /// <summary>曲が無い（シークバーが押せない）ときは、重ねた塗り・つまみを薄くする（Slider の無効表示に合わせる）。</summary>
        private void UpdateSeekOverlayEnabled() =>
            SeekOverlay.Opacity = SeekSlider.IsEnabled ? 1 : AppConfig.SeekOverlayDisabledOpacity;

        /// <summary>
        /// Windows 11 メディア プレーヤーの下部バーと同じ寸法にする。
        /// 数値は AppConfig に集めてあり、XAML に直書きしないことで後から 1 か所で調整できる。
        /// </summary>
        private void ApplySizes()
        {
            // 高さは MinHeight にする（拡大表示などで中身が大きくなったときに切れないように）
            RootPanel.MinHeight = AppConfig.PlayerBarHeight;

            ArtHost.Width = ArtHost.Height = AppConfig.PlayerBarArtSize;
            var corner = new CornerRadius(AppConfig.PlayerBarArtCornerRadius);
            ArtPlaceholder.CornerRadius = corner;
            ArtClip.CornerRadius = corner;

            // ジャケットをシークバーの時間表示より左（ウィンドウ端から PlayerBarArtLeftMargin）に寄せる。
            // 外枠の左余白（RootPanel.Padding.Left）の分だけ負の余白で戻す
            NowPlayingButton.Margin = new Thickness(AppConfig.PlayerBarArtLeftMargin - RootPanel.Padding.Left, 0, 0, 0);
            TrackInfoPanel.Spacing = AppConfig.PlayerBarArtTextSpacing;
            TrackTextPanel.MaxWidth = AppConfig.PlayerBarTextMaxWidth;

            TitleText.FontSize = AppConfig.PlayerBarTitleFontSize;
            ArtistAlbum.FontSize = AppConfig.PlayerBarArtistFontSize;
            ArtistAlbum.LineMaxWidth = AppConfig.PlayerBarTextMaxWidth;

            PlayPauseButton.Width = PlayPauseButton.Height = AppConfig.PlayerBarPlayButtonSize;
            PlayPauseButton.CornerRadius = new CornerRadius(AppConfig.PlayerBarPlayButtonSize / 2);
            foreach (Control button in new Control[] { ShuffleButton, PreviousButton, NextButton, RepeatButton, MuteButton })
            {
                button.Width = button.Height = AppConfig.PlayerBarIconButtonSize;
                button.CornerRadius = new CornerRadius(AppConfig.PlayerBarIconButtonSize / 2);
            }
        }

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            _playback = App.Runtime.AppState.Playback;
            _playback.CurrentTrackChanged += UpdateTrack;
            _playback.PlaybackStateChanged += UpdatePlayState;
            _playback.ModesChanged += UpdateModes;

            _initializing = true;
            VolumeSlider.Value = _playback.Volume;
            _initializing = false;

            UpdateTrack();
            UpdatePlayState();
            UpdateModes();
            UpdateVolumeIcon();
            _positionTimer.Start();
        }

        /// <summary>ウィンドウを閉じたときにイベントを外す（古いウィンドウを参照し続けないため）。</summary>
        private void UserControl_Unloaded(object sender, RoutedEventArgs e)
        {
            _positionTimer.Stop();
            if (_playback == null)
                return;

            _playback.CurrentTrackChanged -= UpdateTrack;
            _playback.PlaybackStateChanged -= UpdatePlayState;
            _playback.ModesChanged -= UpdateModes;
        }

        private void UpdateTrack() => SafeAsync.Run(() => UpdateTrackAsync(), null, "UpdateTrack");

        private async Task UpdateTrackAsync()
        {
            Track? track = _playback?.CurrentTrack;
            TitleText.Text = track?.DisplayTitle ?? "";
            // WMP と同じく 2 行目は「アーティスト • アルバム」（それぞれ押せる）
            ArtistAlbum.Track = track;
            SeekSlider.IsEnabled = track != null;
            ArtImage.Source = null;

            if (track == null)
                return;

            string? art = await ArtworkCache.GetOrCreateAsync(ArtworkCache.KeyFor(track.Path), track.Path);
            // 待っている間に次の曲へ進んでいたら古い画像は出さない
            if (art != null && ReferenceEquals(track, _playback?.CurrentTrack))
                ArtImage.Source = new BitmapImage(new Uri(art)) { DecodePixelWidth = 104 };
        }

        private void UpdatePlayState()
        {
            bool playing = _playback?.IsPlaying == true;
            _isPlaying = playing;
            // 再生・一時停止が切り替わったら、補間の基準を実際の位置で取り直す
            UpdatePosition(forceAnchor: true);
            PlayPauseIcon.Glyph = playing ? "" : "";
        }

        private void UpdateModes()
        {
            if (_playback == null)
                return;

            ShuffleButton.IsChecked = _playback.Shuffle;
            RepeatButton.IsChecked = _playback.Repeat != RepeatMode.Off;
            // 1 曲リピートは「1」付きのアイコン
            RepeatIcon.Glyph = _playback.Repeat == RepeatMode.One ? "" : "";
            A11y.Label(RepeatButton, Strings.Get(_playback.Repeat switch
            {
                RepeatMode.All => "Player_RepeatAll",
                RepeatMode.One => "Player_RepeatOne",
                _ => "Player_RepeatOff"
            }));
        }

        /// <summary>
        /// タイマー（PositionUpdateIntervalMs ごと）で実際の再生位置を読み、時刻の文字と Slider の値（読み上げ・ツールチップ用）を更新する。
        /// 推定の位置と実際の位置が大きくずれた・曲の長さが変わったときだけ、塗り・つまみのアニメーションを作り直す。
        /// </summary>
        /// <param name="forceAnchor">true なら差が小さくても実際の位置を基準にし直す（再生・一時停止の切り替え時）。</param>
        private void UpdatePosition(bool forceAnchor = false)
        {
            if (_playback == null || _seekDragging)
                return;

            double duration = _playback.Duration.TotalSeconds;
            double actual = Math.Min(_playback.Position.TotalSeconds, duration);

            // 推定と実際がほぼ合っていればアニメーションをそのまま続ける（読み取りの揺れで作り直さない）。
            // 一時停止中・シーク・曲替わりなどで差が開いたら、実際の位置から作り直す
            bool reanchor = forceAnchor || !_isPlaying
                || Math.Abs(actual - EstimatedSeconds()) > AppConfig.SeekBarResyncThresholdSeconds;
            if (reanchor)
            {
                _anchorSeconds = actual;
                _sinceAnchor.Restart();
            }
            if (reanchor || duration != _overlayDuration)
                ApplySeekOverlay(duration);

            double shown = Math.Clamp(EstimatedSeconds(), 0, Math.Max(0, duration));
            _updatingSlider = true;
            SeekSlider.Maximum = Math.Max(1, duration);
            SeekSlider.Value = shown;
            _updatingSlider = false;

            PositionText.Text = Track.FormatDuration(shown);
            DurationText.Text = Track.FormatDuration(duration);
        }

        /// <summary>今の再生位置の推定（秒）。再生中は基準位置に経過時間を足す。</summary>
        private double EstimatedSeconds() =>
            _isPlaying ? _anchorSeconds + _sinceAnchor.Elapsed.TotalSeconds : _anchorSeconds;

        /// <summary>
        /// 塗り・つまみのアニメーションを、基準の位置から作り直す。再生中は曲の終わりまで一定の速さで進ませ、
        /// 止まっているときはその位置で止める。
        /// </summary>
        private void ApplySeekOverlay(double duration)
        {
            _overlayDuration = duration;
            if (duration <= 0)
            {
                _seekOverlay.Hold(0);
                return;
            }
            double fraction = _anchorSeconds / duration;
            if (_isPlaying && !_seekDragging)
                _seekOverlay.Play(fraction, TimeSpan.FromSeconds(Math.Max(0, duration - _anchorSeconds)));
            else
                _seekOverlay.Hold(fraction);
        }

        private void SeekSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_updatingSlider || _playback == null)
                return;

            PositionText.Text = Track.FormatDuration(e.NewValue);
            // ドラッグ中は離したときにシークする（ドラッグ中に何十回もシークすると音が途切れるため）。
            // その間、重ねたつまみはドラッグしている位置に止めて表示する
            if (_seekDragging)
                _seekOverlay.Hold(SeekSlider.Maximum > 0 ? e.NewValue / SeekSlider.Maximum : 0);
            else
                SeekTo(e.NewValue);
        }

        /// <summary>
        /// シークして、基準もシーク先にしてアニメーションを作り直す（基準が古いままだと、次にタイマーで読み直すまで
        /// つまみが元の位置へ一瞬戻って見えるため）。
        /// </summary>
        private void SeekTo(double seconds)
        {
            _playback?.Seek(TimeSpan.FromSeconds(seconds));
            _anchorSeconds = seconds;
            _sinceAnchor.Restart();
            ApplySeekOverlay(_playback?.Duration.TotalSeconds ?? 0);
        }

        private void EndSeekDrag()
        {
            if (!_seekDragging)
                return;

            _seekDragging = false;
            _seekOverlay.SetPointerState(_seekPointerOver, pressed: false);
            SeekTo(SeekSlider.Value);
        }

        private void PlayPauseButton_Click(object sender, RoutedEventArgs e) => _playback?.PlayPause();

        private void PreviousButton_Click(object sender, RoutedEventArgs e) => _playback?.Previous();

        private void NextButton_Click(object sender, RoutedEventArgs e) => _playback?.Next();

        private void ShuffleButton_Click(object sender, RoutedEventArgs e)
        {
            if (_playback != null)
                _playback.Shuffle = !_playback.Shuffle;
        }

        /// <summary>リピートは オフ → 全曲 → 1 曲 → オフ の順に切り替える。</summary>
        private void RepeatButton_Click(object sender, RoutedEventArgs e)
        {
            if (_playback == null)
                return;

            _playback.Repeat = _playback.Repeat switch
            {
                RepeatMode.Off => RepeatMode.All,
                RepeatMode.All => RepeatMode.One,
                _ => RepeatMode.Off
            };
        }

        private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_initializing || _playback == null)
                return;

            _playback.Volume = e.NewValue;
            UpdateVolumeIcon();
        }

        private void MuteButton_Click(object sender, RoutedEventArgs e)
        {
            if (VolumeSlider.Value > 0)
            {
                _volumeBeforeMute = VolumeSlider.Value;
                VolumeSlider.Value = 0;
            }
            else
            {
                VolumeSlider.Value = _volumeBeforeMute > 0 ? _volumeBeforeMute : AppConfig.DefaultVolume;
            }
        }

        private void UpdateVolumeIcon()
        {
            double v = VolumeSlider.Value;
            // 音量に応じてスピーカーの波の数を変える（0 はミュートのアイコン）
            VolumeIcon.Glyph = v <= 0 ? "" : v < 34 ? "" : v < 67 ? "" : "";
        }

        /// <summary>
        /// 音量の上でホイールを回したら、AppConfig.VolumeWheelStep ずつ上げ下げする。
        /// 値はスライダーに入れるので、あとは VolumeSlider_ValueChanged（再生音量・アイコンの更新）に任せる。
        /// </summary>
        private void VolumePanel_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            // MouseWheelDelta は 1 ノッチで ±120。向き（正＝奥へ回した＝上げる）だけを使う
            int delta = e.GetCurrentPoint(VolumeSlider).Properties.MouseWheelDelta;
            if (delta == 0)
                return;

            double step = delta > 0 ? AppConfig.VolumeWheelStep : -AppConfig.VolumeWheelStep;
            VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + step, VolumeSlider.Minimum, VolumeSlider.Maximum);
            e.Handled = true; // ページ側がスクロールしないようにする
        }

        private void NowPlayingButton_Click(object sender, RoutedEventArgs e) =>
            NowPlayingRequested?.Invoke(this, EventArgs.Empty);
    }
}
