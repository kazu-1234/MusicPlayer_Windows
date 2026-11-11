using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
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

        /// <summary>プログラムから選択行を動かしている最中（クリック扱いしないため）。</summary>
        private bool _syncingSelection;

        /// <summary>ドラッグ並べ替えがそのまま反映されるよう ObservableCollection で表示する。</summary>
        private readonly ObservableCollection<QueueEntry> _queue = new();

        // 元に戻す履歴はページを離れても残す（このページは表示のたびに作り直されるので static にする）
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

        public NowPlayingPage()
        {
            InitializeComponent();
            ArtHost.Width = ArtHost.Height = AppConfig.NowPlayingArtSize;
            QueueList.ItemsSource = _queue;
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
            _state.Playback.QueueChanged += UpdateQueue;
            // UpdateCurrent の中でキューの表示も作るので、ここでは 1 回だけ呼ぶ
            UpdateCurrent();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _state.Playback.CurrentTrackChanged -= UpdateCurrent;
            _state.Playback.QueueChanged -= UpdateQueue;
        }

        private void UpdateQueue()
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
                ListDiff.ApplyOrder(_queue, visible.Select(s => new QueueEntry(s)).ToList(), x => x.Slot.Id);
            EmptyText.Visibility = _queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SyncSelection();
        }

        // ───────── 並べ替え・元に戻す ─────────

        /// <summary>キュー全体（表示していない先頭部分 + 表示中の行）。並べ替え・元に戻すはいつも全体で扱う。</summary>
        private System.Collections.Generic.List<QueueSlot> CurrentSlots() =>
            _hiddenHead.Concat(_queue.Select(x => x.Slot)).ToList();

        private void QueueList_DragItemsStarting(object sender, DragItemsStartingEventArgs e) => _dragSnapshot = CurrentSlots();

        /// <summary>ドラッグで行を動かし終えたら、その順序を再生キューへ反映する。</summary>
        private void QueueList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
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

        private void UpdateCurrent() => SafeAsync.Run(() => UpdateCurrentAsync(), null, "UpdateCurrent");

        private async Task UpdateCurrentAsync()
        {
            Track? track = _state.Playback.CurrentTrack;
            TitleText.Text = track?.DisplayTitle ?? "";
            // 再生バー（PlayerBar）と同じ「アーティスト • アルバム」の形式にそろえる（それぞれ押せる）
            ArtistAlbum.Track = track;
            ArtImage.Source = null;
            AudioInfoList.ItemsSource = null;
            // 曲が進むと表示する範囲（過去 30 曲 + 再生中以降）もずれるので、キューの表示を作り直す（中で選択・スクロールもする）
            UpdateQueue();

            if (track == null)
                return;

            // 詳細はファイルを開いて読むので別スレッドで。ジャケットの読み込みと並行して進める
            var infoTask = Task.Run(() => AudioInfoService.Read(track));

            string? art = await ArtworkCache.GetOrCreateAsync(ArtworkCache.KeyFor(track.Path), track.Path);
            if (art != null && ReferenceEquals(track, _state.Playback.CurrentTrack))
                ArtImage.Source = new BitmapImage(new Uri(art)) { DecodePixelWidth = (int)AppConfig.ArtworkCacheSize };

            var info = await infoTask;
            // 待っている間に次の曲へ進んでいたら古い曲の詳細は出さない
            if (!ReferenceEquals(track, _state.Playback.CurrentTrack))
                return;
            AudioInfoList.ItemsSource = AudioInfoService.FormatLines(info);
        }

        /// <summary>
        /// キューの中の再生中の行を選択状態にする。再生中の曲が変わったとき（ページを開いたときも）だけ、
        /// その行が表示の一番上に来るようにスクロールする（並べ替え・削除ではスクロール位置を動かさない）。
        /// </summary>
        private void SyncSelection()
        {
            // 表示の行番号 = 再生順の位置 − 隠している先頭部分の件数
            int index = _state.Playback.CurrentPlayOrderIndex - _hiddenHead.Count;
            bool valid = index >= 0 && index < _queue.Count;
            _syncingSelection = true;
            QueueList.SelectedIndex = valid ? index : -1;
            _syncingSelection = false;
            if (!valid)
                return;

            var entry = _queue[index];
            if (entry.Slot.Id == _scrolledToId)
                return;
            _scrolledToId = entry.Slot.Id;

            // ページを開いた直後はリストがまだ画面に載っておらず、ここでスクロールしても効かない
            // （実機で、再生中が 6 曲目のとき 1 行分しか動かなかった）。載るまで待ってから行う
            if (!QueueList.IsLoaded)
            {
                _pendingScroll = entry;
                return;
            }
            ScrollToTop(entry);
        }

        /// <summary>リストが画面に載る前に頼まれたスクロール（Loaded で行う）。</summary>
        private QueueEntry? _pendingScroll;

        private void QueueList_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateFooterHeight();
            if (_pendingScroll is { } entry)
            {
                _pendingScroll = null;
                ScrollToTop(entry);
            }
        }

        /// <summary>
        /// 行を表示の一番上に合わせる（Leading = 行の上端を表示の上端に。上の過去の曲はスクロールしたときだけ見える）。
        /// 行の追加直後は並べ終わっていないことがあるので、レイアウトが済んでから（優先度 Low で）行う。
        /// </summary>
        private void ScrollToTop(QueueEntry entry)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_queue.Contains(entry))
                    QueueList.ScrollIntoView(entry, ScrollIntoViewAlignment.Leading);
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

        private void QueueList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (_syncingSelection)
                return;

            if (e.ClickedItem is QueueEntry entry)
                _state.Playback.JumpToPlayOrderIndex(_hiddenHead.Count + _queue.IndexOf(entry));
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
            var remove = new MenuFlyoutItem { Text = Strings.Get("Menu_RemoveFromQueue"), Icon = new FontIcon { Glyph = "" } };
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
