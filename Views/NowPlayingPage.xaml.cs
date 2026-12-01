using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using MusicPlayer.Models;
using MusicPlayer.Services;

namespace MusicPlayer.Views
{
    /// <summary>
    /// 再生キューの 1 行。同じ曲がキューに 2 回入っていても別の行として扱えるよう、Track を直接並べずに包む
    /// （ListView のドラッグ並べ替えは「同じオブジェクトが 2 つある」と正しく動かないため）。
    /// </summary>
    public sealed class QueueEntry
    {
        public QueueEntry(QueueSlot slot) => Slot = slot;
        public QueueSlot Slot { get; }
        public Track Track => Slot.Track;
    }

    /// <summary>再生中の曲（大きなジャケット）と再生キュー。キューはドラッグで並べ替えでき、Ctrl+Z / Ctrl+Y で戻せる。</summary>
    public sealed partial class NowPlayingPage : Page
    {
        private readonly AppState _state = App.Runtime.AppState;

        /// <summary>行の増減・並べ替えを一覧に差分で伝えるため ObservableCollection で表示する（ドラッグ並べ替えは ListReorder が並びを反映する）。</summary>
        private readonly ObservableCollection<QueueEntry> _queue = new();

        /// <summary>再生キューのドラッグ並べ替え（行がポインターに付いて動く）。</summary>
        private readonly ListReorder _reorder;

        // 元に戻す履歴はページの外に置く（キャッシュが捨てられて作り直されても残るよう static にする）
        private static readonly UndoStack<QueueSlot> Undo = new();
        private static int _undoGeneration = -1;

        /// <summary>ドラッグ開始時点のキュー（並べ替えが確定したら元に戻す履歴に積む）。</summary>
        private System.Collections.Generic.List<QueueSlot>? _dragSnapshot;

        /// <summary>
        /// 再生順の先頭のうち、表示していない部分（再生中より AppConfig.QueueHistoryCount 曲以上前の曲）。
        /// 表示の行番号 + この件数 = 再生順の位置。並べ替え・元に戻すではこれを先頭に足して全体を渡す（隠れた曲を消さないため）。
        /// </summary>
        private System.Collections.Generic.List<QueueSlot> _hiddenHead = new();

        /// <summary>最後に「表示の一番上」へスクロールした再生中アイテムの ID（曲が変わったときだけスクロールするため）。-1 = まだ。</summary>
        private int _scrolledToId = -1;

        /// <summary>キューの下に置く余白。最後の曲でも表示の一番上まで持ち上げられるようにする。</summary>
        private readonly Border _queueFooter = new();

        /// <summary>ジャケット・詳細を表示している曲（同じ曲なら、ページに戻ってきても読み直さない）。</summary>
        private Track? _shownTrack;

        /// <summary>ジャケットの切り替え（ふわっと入れ替える）アニメーション。</summary>
        private Storyboard? _artFade;

        /// <summary>行の位置を測るときのキー（QueueSlot.Id）。</summary>
        private static int? KeyOf(object item) => item is QueueEntry entry ? entry.Slot.Id : null;

        public NowPlayingPage()
        {
            InitializeComponent();
            ArtHost.Width = ArtHost.Height = AppConfig.NowPlayingArtSize;
            QueueList.ItemsSource = _queue;
            // ドラッグ並べ替えはサイドバーのプレイリストと同じ見せ方（行がポインターに付いて動き、ほかの行がよける）。
            // 表示の並び（_queue）だけをここで変え、再生キューへの反映と元に戻す履歴は、ドラッグが終わったときに行う
            _reorder = new ListReorder(QueueList,
                order => ListDiff.ApplyOrder(_queue, order.Cast<QueueEntry>().ToList(), x => x.Slot.Id),
                QueueReorder_Started, QueueReorder_Completed);
            QueueList.Footer = _queueFooter;
            QueueList.SizeChanged += (_, _) => UpdateFooterHeight();
            QueueList.Loaded += QueueList_Loaded;
            ArtistAlbum.LineMaxWidth = AppConfig.NowPlayingArtSize;
            ArtistAlbum.ArtistClick += track => LibraryNavigation.GoToArtist(Frame, track);
            ArtistAlbum.AlbumClick += track => LibraryNavigation.GoToAlbum(Frame, track);
            UndoKeys.Attach(this, UndoQueue, RedoQueue);
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _state.Playback.CurrentTrackChanged += UpdateCurrent;
            _state.Playback.QueueChanged += OnQueueChanged;
            // ページは使い回すので、開くたびに「再生中の曲を一番上」に合わせ直す（前に開いたときのスクロール位置は使わない）
            _scrolledToId = -1;
            _lastShuffle = _state.Playback.Shuffle;
            UpdateCurrent();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _state.Playback.CurrentTrackChanged -= UpdateCurrent;
            _state.Playback.QueueChanged -= OnQueueChanged;
        }

        /// <summary>前回キューを表示したときのシャッフルの ON/OFF（切り替わったかを見分けるため）。</summary>
        private bool _lastShuffle;

        /// <summary>キューの中身が変わった（並べ替え・追加・削除・シャッフル切り替え・別の一覧で再生）。</summary>
        private void OnQueueChanged()
        {
            bool shuffleChanged = _lastShuffle != _state.Playback.Shuffle;
            _lastShuffle = _state.Playback.Shuffle;
            UpdateQueue(trackChanged: false);

            // シャッフルを切り替えると全体が並び直り、再生中の行が画面の外へ行くことがある（ON にすると再生中の曲が先頭に来る）。
            // そのときだけ、再生中の行が一番上に来るまでなめらかにスクロールする。
            // ドラッグなど自分で並べ替えたときは、見ている位置を動かさない
            if (shuffleChanged)
            {
                // 行が新しい位置へ動くアニメーションの間は、行が「元の位置」に描かれていて正しい目標が測れない
                // （実機で、再生中の行がもう一番上にあると見なされてスクロールしなかった）。動き終わってからスクロールする
                _followTimer ??= CreateFollowTimer();
                _followTimer.Stop();
                _followTimer.Start();
            }
        }

        /// <summary>シャッフル切り替えの後、行の移動が終わってから再生中の行へスクロールするためのタイマー。</summary>
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _followTimer;

        private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateFollowTimer()
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(AppConfig.QueueMoveAnimationMs + AppConfig.QueueFollowAfterMoveMarginMs);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                _scrolledToId = -1;
                SyncSelection(animate: true);
            };
            return timer;
        }

        /// <summary>
        /// キューの表示を今の再生順に合わせる。
        /// </summary>
        /// <param name="trackChanged">
        /// 曲が進んだ（または別の曲へ飛んだ）ことによる更新か。このときは上の古い曲が外れても見えている行を動かさず、
        /// 再生中の行が一番上に来るまでなめらかにスクロールする。false（並べ替えなど）のときは、行を新しい位置へ動かすアニメーションを付ける。
        /// </param>
        private void UpdateQueue(bool trackChanged)
        {
            // 別の曲一覧で再生し直した（キューが丸ごと替わった）ら、前のキューの履歴は捨てる
            if (_undoGeneration != _state.Playback.QueueGeneration)
            {
                Undo.Clear();
                _undoGeneration = _state.Playback.QueueGeneration;
            }

            // 表示するのは「再生中より前は QueueHistoryCount 曲まで + 再生中 + その後ろ全部」。
            // それより前の曲は _hiddenHead に持っておき、表示はしない
            var slots = _state.Playback.QueueSlots;
            int current = _state.Playback.CurrentPlayOrderIndex;
            int start = current < 0 ? 0 : Math.Max(0, current - AppConfig.QueueHistoryCount);
            _hiddenHead = slots.Take(start).ToList();
            var visible = slots.Skip(start).ToList();

            // 全件作り直すと ListView が全行（とジャケット）を作り直して重いので、違うところだけ直す。
            // ドラッグ直後は表示がすでに新しい順序になっているので、ここでは何も起きない
            if (!ListDiff.SameOrder(_queue, visible, x => x.Slot.Id, x => x.Id))
            {
                var target = visible.Select(s => new QueueEntry(s)).ToList();
                if (!QueueList.IsLoaded)
                {
                    // 画面に出ていないときは動きを付ける意味がないので、そのまま入れ替える
                    ListDiff.ApplyOrder(_queue, target, x => x.Slot.Id);
                }
                else if (trackChanged && QueueList.ItemsPanelRoot is ItemsStackPanel panel)
                {
                    // 曲が進むと先頭の古い曲が外れる。既定（KeepScrollOffset）のままだと、外れた分だけ中身が上へ一瞬で跳ぶので、
                    // この更新の間だけ「見えている行をその場に留める」設定にする。続くスクロールのアニメーションで次の曲が上へ来る
                    panel.ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepItemsInView;
                    ListDiff.ApplyOrder(_queue, target, x => x.Slot.Id);
                    QueueList.UpdateLayout();
                    // ドラッグ並べ替えでは KeepScrollOffset の方が位置がずれないので戻す
                    panel.ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepScrollOffset;
                }
                else
                {
                    // 並べ替え・削除・追加: 変える前の行の位置を測っておき、新しい位置までなめらかに動かす
                    var before = ListMotion.Snapshot(QueueList, KeyOf);
                    ListDiff.ApplyOrder(_queue, target, x => x.Slot.Id);
                    ListMotion.AnimateFrom(QueueList, before, KeyOf, TimeSpan.FromMilliseconds(AppConfig.QueueMoveAnimationMs));
                }
            }
            EmptyText.Visibility = _queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SyncSelection(animate: trackChanged);
        }

        // ───────── 並べ替え・元に戻す ─────────

        /// <summary>キュー全体（表示していない先頭部分 + 表示中の行）。並べ替え・元に戻すはいつも全体で扱う。</summary>
        private System.Collections.Generic.List<QueueSlot> CurrentSlots() =>
            _hiddenHead.Concat(_queue.Select(x => x.Slot)).ToList();

        private void QueueReorder_Started() => _dragSnapshot = CurrentSlots();

        /// <summary>ドラッグで行を動かし終えたら、その順序を再生キューへ反映する。</summary>
        private void QueueReorder_Completed()
        {
            var before = _dragSnapshot;
            _dragSnapshot = null;
            var after = CurrentSlots();
            if (before == null || before.SequenceEqual(after))
                return; // 動かさずに離した

            Undo.Push(before);
            _state.Playback.ReorderQueue(after);
        }

        private void UndoQueue()
        {
            var state = Undo.Undo(CurrentSlots());
            if (state != null)
                _state.Playback.ReorderQueue(state);
        }

        private void RedoQueue()
        {
            var state = Undo.Redo(CurrentSlots());
            if (state != null)
                _state.Playback.ReorderQueue(state);
        }

        // ───────── 再生中の曲 ─────────

        private void UpdateCurrent() => SafeAsync.Run(() => UpdateCurrentAsync(), null, "UpdateCurrent");

        private async Task UpdateCurrentAsync()
        {
            Track? track = _state.Playback.CurrentTrack;
            TitleText.Text = track?.DisplayTitle ?? "";
            // 再生バー（PlayerBar）と同じ「アーティスト • アルバム」の形式にそろえる（それぞれ押せる）
            ArtistAlbum.Track = track;
            // 曲が進むと表示する範囲（過去 30 曲 + 再生中以降）もずれるので、キューの表示を合わせる（中で選択・スクロールもする）
            UpdateQueue(trackChanged: true);

            if (track == null)
            {
                _shownTrack = null;
                SetArt(null);
                AudioInfoList.ItemsSource = null;
                return;
            }
            // 同じ曲（ページに戻ってきただけ）なら、ジャケットも詳細も今の表示のままにする
            if (ReferenceEquals(track, _shownTrack))
                return;
            _shownTrack = track;

            // 前の曲のジャケット・詳細は、新しいものが読めるまで消さずに残す（一瞬空になって点滅して見えるのを防ぐ）。
            // 詳細はファイルを開いて読むので別スレッドで。ジャケットの読み込みと並行して進める
            var infoTask = Task.Run(() => AudioInfoService.Read(track));

            string? art = await ArtworkCache.GetOrCreateAsync(ArtworkCache.KeyFor(track.Path), track.Path);
            // 待っている間に次の曲へ進んでいたら古い曲の画像は出さない
            if (!ReferenceEquals(track, _state.Playback.CurrentTrack))
                return;
            SetArt(art == null ? null : new BitmapImage(new Uri(art)) { DecodePixelWidth = (int)AppConfig.ArtworkCacheSize });

            var info = await infoTask;
            if (!ReferenceEquals(track, _state.Playback.CurrentTrack))
                return;
            AudioInfoList.ItemsSource = AudioInfoService.FormatLines(info);
        }

        /// <summary>
        /// ジャケットを新しい画像へふわっと切り替える。今の画像を後ろ（ArtImageBack）へ移し、前（ArtImage）に新しい画像を透明で置いて、
        /// 画像の読み込みが済んだら（ImageOpened）前を濃く・後ろを薄くする。画像が無い曲は、後ろを薄くして下の仮の絵を見せる。
        /// </summary>
        private void SetArt(ImageSource? source)
        {
            _artFade?.Stop();
            ArtImageBack.Source = ArtImage.Source;
            ArtImageBack.Opacity = 1;
            ArtImage.Opacity = 0;
            ArtImage.Source = source;
            // 画像があるときは、読み込みが済んでから切り替える（済む前に切り替えると一瞬何も無い状態が見える）
            if (source == null)
                StartArtFade();
        }

        private void ArtImage_ImageOpened(object sender, RoutedEventArgs e) => StartArtFade();

        private void ArtImage_ImageFailed(object sender, ExceptionRoutedEventArgs e) => StartArtFade();

        private void StartArtFade()
        {
            var duration = new Duration(TimeSpan.FromMilliseconds(AppConfig.ArtCrossfadeMs));
            var fadeIn = new DoubleAnimation { To = 1, Duration = duration };
            var fadeOut = new DoubleAnimation { To = 0, Duration = duration };
            Storyboard.SetTarget(fadeIn, ArtImage);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");
            Storyboard.SetTarget(fadeOut, ArtImageBack);
            Storyboard.SetTargetProperty(fadeOut, "Opacity");

            var board = new Storyboard();
            board.Children.Add(fadeIn);
            board.Children.Add(fadeOut);
            // 切り替え終わったら後ろの画像は要らないので外す（メモリを持ち続けない）
            board.Completed += (_, _) =>
            {
                if (ReferenceEquals(_artFade, board))
                    ArtImageBack.Source = null;
            };
            _artFade = board;
            board.Begin();
        }

        // ───────── 再生中の行の選択とスクロール ─────────

        /// <summary>
        /// キューの中の再生中の行を選択状態にする。再生中の曲が変わったとき（ページを開いたときも）だけ、
        /// その行が表示の一番上に来るようにスクロールする（並べ替え・削除ではスクロール位置を動かさない）。
        /// </summary>
        /// <param name="animate">なめらかにスクロールするか（曲が変わったとき）。ページを開いた直後は一度に合わせる。</param>
        private void SyncSelection(bool animate)
        {
            // 表示の行番号 = 再生順の位置 − 隠している先頭部分の件数
            int index = _state.Playback.CurrentPlayOrderIndex - _hiddenHead.Count;
            bool valid = index >= 0 && index < _queue.Count;
            QueueList.SelectedIndex = valid ? index : -1;
            if (!valid)
                return;

            var entry = _queue[index];
            if (entry.Slot.Id == _scrolledToId)
                return;
            _scrolledToId = entry.Slot.Id;

            // ページを開いた直後はリストがまだ画面に載っておらず、ここでスクロールしても効かない
            // （実機で、再生中が 6 曲目のとき 1 行分しか動かなかった）。載るまで待ってから一度に合わせる
            if (!QueueList.IsLoaded)
            {
                _pendingScroll = entry;
                return;
            }
            ScrollToTop(entry, animate);
        }

        /// <summary>リストが画面に載る前に頼まれたスクロール（Loaded で行う）。</summary>
        private QueueEntry? _pendingScroll;

        private void QueueList_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateFooterHeight();
            if (_pendingScroll is { } entry)
            {
                _pendingScroll = null;
                ScrollToTop(entry, animate: false);
            }
        }

        /// <summary>
        /// 行を表示の一番上に合わせる（上の過去の曲はスクロールしたときだけ見える）。
        /// 行の追加直後は並べ終わっていないことがあるので、レイアウトが済んでから（優先度 Low で）行う。
        /// </summary>
        private void ScrollToTop(QueueEntry entry, bool animate)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_queue.Contains(entry))
                    ListMotion.ScrollItemToTop(QueueList, entry, animate);
            });
        }

        /// <summary>
        /// 下の余白を「リストの表示高さ − 1 行」にする。これで最後の曲も表示の一番上まで持ち上げられ、その下は余白になる。
        /// 行の高さは TrackRowHeight（実際の行は余白込みでこれ以上）で引くので、余白は足りなくなることがない。
        /// </summary>
        private void UpdateFooterHeight()
        {
            double row = Application.Current.Resources.TryGetValue("TrackRowHeight", out object? value) && value is double h ? h : 0;
            _queueFooter.Height = Math.Max(0, QueueList.ActualHeight - row);
        }

        // ───────── 行の操作 ─────────

        /// <summary>行のダブルクリックで、その曲へ飛んで再生する（1 クリックは選択だけ）。</summary>
        private void QueueList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not QueueEntry entry)
                return;
            int row = _queue.IndexOf(entry);
            if (row >= 0)
                _state.Playback.JumpToPlayOrderIndex(_hiddenHead.Count + row);
        }

        /// <summary>キューの行のアーティスト名を押したら、そのアーティストのページへ。</summary>
        private void ArtistLink_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is QueueEntry entry)
                LibraryNavigation.GoToArtist(Frame, entry.Track);
        }

        /// <summary>右クリックで「キューから削除」。</summary>
        private void QueueList_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not QueueEntry entry)
                return;

            // 再生順の位置で渡す（表示していない先頭部分の件数を足す）
            int index = _hiddenHead.Count + _queue.IndexOf(entry);
            var remove = new MenuFlyoutItem { Text = Strings.Get("Menu_RemoveFromQueue"), Icon = new FontIcon { Glyph = "" } };
            remove.Click += (_, _) =>
            {
                // 削除も Ctrl+Z で戻せるよう、消す前のキューを記録する
                Undo.Push(CurrentSlots());
                _state.Playback.RemoveFromQueue(index);
            };
            var flyout = new MenuFlyout();
            flyout.Items.Add(remove);
            flyout.ShowAt(QueueList, new FlyoutShowOptions { Position = e.GetPosition(QueueList) });
            e.Handled = true;
        }
    }
}
