using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;

namespace MusicPlayer.Views
{
    /// <summary>
    /// 曲一覧（ListView）のドラッグ並べ替えを、サイドバーのプレイリストと同じ見せ方で行う。
    /// <para>
    /// - ListView の標準のドラッグ（CanDragItems・CanReorderItems）は使わず、押したまま一定距離動いたら自分でドラッグを始める
    ///   （標準のドラッグでは、複数の曲をドラッグしたときの 2 曲目以降を ListView が終わるまで隠すため、離した直後に数コマ空いて見えた）。
    /// - ドラッグ中は、つかんだ行そのものをポインターに合わせて縦に動かし、ほかの行は上下へよけて入る場所を空ける。
    ///   OS が描くドラッグの絵は一覧の上では透明にする（その絵は離した瞬間に消え、落とした処理が届くまで 1 コマほど入る場所が空いて見えるため）。
    /// - 複数の曲をドラッグしたときは、つかんだ行の前後に一緒に動かす曲を並べたまとまりでポインターに付いて動き、離した場所にまとめて入れる。
    /// - 一覧の上端・下端に近づくと自動でスクロールする。
    /// </para>
    /// 行をずらすのは描画側（Composition）の Translation だけで、並びは離したときに 1 回だけ変える（作り直さないので点滅しない）。
    /// 並べ替えの反映（元のコレクションの更新）は呼び出し側の apply に任せる。元に戻す履歴などは started / completed で行う。
    /// </summary>
    public sealed class ListReorder
    {
        private readonly ListViewBase _list;
        private readonly Action<List<object>> _apply;
        private readonly Action? _started;
        private readonly Action? _completed;

        /// <summary>透明な 1×1 の画像（OS のドラッグの絵の代わり）。新しく作った画像は全部 0 = 透明。</summary>
        private static SoftwareBitmap? s_transparent;

        // ───── 押したときの記録（どの行をつかんだか） ─────
        private SelectorItem? _pressedContainer;
        private double _pressedY;                      // 行の中で押した位置（行の上端からの Y）
        private Windows.Foundation.Point _pressPoint;  // 押した位置（ウィンドウの座標）。動いた距離でドラッグを始めるかを決める

        // ───── 選択の記録（押した瞬間に選択が 1 曲に変わっても、押す前に選んでいた曲をまとめて動かすため） ─────
        private List<object> _selection = new();          // 今の選択
        private List<object> _previousSelection = new();  // 1 つ前の選択
        private long _selectionChangedAt;                 // 最後に選択が変わった時刻（Environment.TickCount64）
        private List<object> _selectionBeforePress = new();

        // ───── ドラッグ中の状態 ─────
        private bool _active;
        private bool _applying;
        private bool _dropped;
        private List<object> _items = new();           // ドラッグを始めたときの全項目（並び順）
        private HashSet<object> _dragged = new(ReferenceEqualityComparer.Instance);
        private List<object> _draggedInOrder = new();  // ドラッグした項目（一覧の並び順）
        private int[] _restIndex = Array.Empty<int>();  // 項目の番号 → ドラッグした項目を抜いた並びでの番号（ドラッグした項目は -1）
        private object? _grabbed;                      // つかんだ項目（ポインターに付いて動く）
        private int _grabbedInBlock;                   // つかんだ項目が、ドラッグした項目のまとまりの何番目か
        private double _grabY;                         // つかんだ位置（行の上端からポインターまでの Y）
        private double _base, _pitch;                  // 番号 i の行の上端 = _base + i × _pitch（一覧の中の座標）
        private int _insert = -1;                      // ドラッグした項目を入れる位置（抜いた並びでの番号）
        private Windows.Foundation.Point? _pointerInViewer; // 自動スクロール中に、ポインターの位置を一覧の座標へ直すため
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _scrollTimer;

        /// <summary>今ずらしている量（行の部品ごと）。目標が変わったときだけ動かし直す。部品が使い回されたら付け直す。</summary>
        private readonly Dictionary<UIElement, (object? Item, double Shift)> _applied = new();

        /// <param name="list">並べ替える一覧（CanDragItems="False"・CanReorderItems="False"・AllowDrop="True" にしておく）。</param>
        /// <param name="apply">新しい並び（全項目）を、一覧の元のコレクションへ反映する。</param>
        /// <param name="started">ドラッグを始めたとき（元に戻す用に、動かす前の並びを覚えるなど）。</param>
        /// <param name="completed">ドラッグが終わったとき（落とした・やめたのどちらでも。apply の後に呼ぶ）。</param>
        public ListReorder(ListViewBase list, Action<List<object>> apply, Action? started = null, Action? completed = null)
        {
            _list = list;
            _apply = apply;
            _started = started;
            _completed = completed;
            // 行の中の部品が先に処理していても受け取る（handledEventsToo = true）
            list.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
            list.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
            list.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => _pressedContainer = null), true);
            list.AddHandler(UIElement.DragOverEvent, new DragEventHandler(OnDragOver), true);
            list.AddHandler(UIElement.DropEvent, new DragEventHandler(OnDrop), true);
            list.AddHandler(UIElement.DragLeaveEvent, new DragEventHandler(OnDragLeave), true);
            list.SelectionChanged += (_, _) =>
            {
                _previousSelection = _selection;
                _selection = SelectedItems();
                _selectionChangedAt = Environment.TickCount64;
            };
            // ドラッグ中に一覧の中身が変わったら（曲が進んだなど）、計算の前提が崩れるので並べ替えをやめて元に戻す
            list.Items.VectorChanged += (_, _) =>
            {
                if (_active && !_applying)
                    Cancel(animate: false);
            };
        }

        private Panel? ItemsPanel => _list.ItemsPanelRoot;

        private List<object> SelectedItems() =>
            _list.SelectionMode == ListViewSelectionMode.Single
                ? (_list.SelectedItem is { } one ? new List<object> { one } : new List<object>())
                : _list.SelectedItems.ToList();

        /// <summary>左ボタンで押した行と、行の中で押した位置・押す前の選択を覚える（ドラッグを始めたとき、どの行をつかんだかに使う）。</summary>
        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(null);
            _pressedContainer = point.Properties.IsLeftButtonPressed ? FindContainer(e.OriginalSource as DependencyObject) : null;
            if (_pressedContainer == null)
                return;
            _pressedY = e.GetCurrentPoint(_pressedContainer).Position.Y;
            _pressPoint = point.Position;
            // 押した瞬間に ListView が選択を変えていたら（直前に変わった）、変わる前の選択が「押す前の選択」
            bool changedByThisPress = Environment.TickCount64 - _selectionChangedAt < AppConfig.ReorderSelectionChangeWindowMs;
            _selectionBeforePress = changedByThisPress ? _previousSelection : _selection;
        }

        /// <summary>押したまま AppConfig.ReorderDragThreshold 以上動いたら、ドラッグを始める（クリックとの区別）。</summary>
        private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_pressedContainer is not { } container || _active)
                return;
            var point = e.GetCurrentPoint(null);
            if (!point.Properties.IsLeftButtonPressed)
            {
                _pressedContainer = null;
                return;
            }
            double dx = point.Position.X - _pressPoint.X, dy = point.Position.Y - _pressPoint.Y;
            if (Math.Sqrt(dx * dx + dy * dy) < AppConfig.ReorderDragThreshold)
                return;
            _pressedContainer = null;

            if (_list.ItemFromContainer(container) is not { } pressed)
                return;
            // 動かす曲: 押した曲が、押す前に選んでいた複数の曲の 1 つなら、その曲をまとめて。そうでなければ押した曲だけ
            var dragged = _selectionBeforePress.Count > 1 && _selectionBeforePress.Contains(pressed, ReferenceEqualityComparer.Instance)
                ? _selectionBeforePress.ToList()
                : new List<object> { pressed };
            if (dragged.Count > 1 && !dragged.SequenceEqual(SelectedItems(), ReferenceEqualityComparer.Instance))
            {
                // 押した瞬間に選択が 1 曲になっていたら、押す前の選択に戻す（まとめて動かすことが見て分かるように）
                _list.SelectedItems.Clear();
                foreach (var item in dragged)
                    _list.SelectedItems.Add(item);
            }
            if (!Prepare(dragged, pressed))
                return;

            _started?.Invoke();
            // ドラッグの絵は透明にし（行そのものを動かして見せる）、中身は空の文字だけにする（ほかのアプリに落とされても何も起きない）
            void OnStarting(UIElement s, DragStartingEventArgs args)
            {
                container.DragStarting -= OnStarting;
                s_transparent ??= new SoftwareBitmap(BitmapPixelFormat.Bgra8, 1, 1, BitmapAlphaMode.Premultiplied);
                args.DragUI.SetContentFromSoftwareBitmap(s_transparent);
                args.Data.SetText("");
                args.Data.RequestedOperation = DataPackageOperation.Move;
            }
            // 終わりの処理は 1 回だけ行う。DropCompleted が来ずに StartDragAsync が終わった（ドラッグが始まらなかった）ときも、
            // ここで後始末しないと _active が残り、次のドラッグやファイルのドロップを並べ替えとして横取りしてしまう
            bool ended = false;
            void End()
            {
                if (ended)
                    return;
                ended = true;
                container.DragStarting -= OnStarting;
                container.DropCompleted -= OnDropCompleted;
                OnDragCompleted();
            }
            void OnDropCompleted(UIElement s, DropCompletedEventArgs args) => End();
            container.DragStarting += OnStarting;
            container.DropCompleted += OnDropCompleted;
            StartDrag(container, e.GetCurrentPoint(container), End);
        }

        /// <summary>ドラッグを始め、ドラッグが終わる（または始まらなかった）まで待ってから end を呼ぶ。</summary>
        private static async void StartDrag(UIElement container, Microsoft.UI.Input.PointerPoint point, Action end)
        {
            try
            {
                // StartDragAsync は DragStarting を起こしてからドラッグを始め、ドラッグが終わると完了する
                await container.StartDragAsync(point);
            }
            catch (Exception)
            {
                // 始められなかったとき（ボタンを離した直後など）も、下の end で後始末する
            }
            end();
        }

        private SelectorItem? FindContainer(DependencyObject? from)
        {
            for (var d = from; d != null && !ReferenceEquals(d, _list); d = VisualTreeHelper.GetParent(d))
            {
                if (d is SelectorItem item)
                    return item;
            }
            return null;
        }

        /// <summary>ドラッグを始める前の準備: 並び・動かす曲・行の位置の決まりを覚える。準備できなければ false（ドラッグしない）。</summary>
        private bool Prepare(List<object> draggedItems, object grabbed)
        {
            _active = false;
            if (ItemsPanel is not Panel panel || draggedItems.Count == 0)
                return false;

            _items = _list.Items.ToList();
            _dragged = new HashSet<object>(draggedItems, ReferenceEqualityComparer.Instance);
            _draggedInOrder = _items.Where(_dragged.Contains).ToList();
            if (_draggedInOrder.Count != _dragged.Count)
                return false; // 一覧に無い項目が混ざっている
            int rest = 0;
            _restIndex = _items.Select(x => _dragged.Contains(x) ? -1 : rest++).ToArray();

            // つかんだ項目（押した行）と、行の中でつかんだ位置
            _grabbed = grabbed;
            _grabbedInBlock = _draggedInOrder.IndexOf(_grabbed);
            _grabY = _pressedY;

            // 行の位置の決まり（上端と間隔）を、今作られている行の配置から求める（行の高さはどれも同じ）
            var placed = Containers(panel)
                .Select(c => (Index: _list.IndexFromContainer(c), Top: LayoutInformation.GetLayoutSlot(c).Y, Height: c.ActualHeight))
                .Where(x => x.Index >= 0)
                .OrderBy(x => x.Index)
                .ToList();
            if (placed.Count == 0)
                return false;
            _pitch = placed[0].Height;
            for (int i = 0; i + 1 < placed.Count; i++)
            {
                if (placed[i + 1].Index == placed[i].Index + 1)
                {
                    _pitch = placed[i + 1].Top - placed[i].Top;
                    break;
                }
            }
            if (_pitch <= 0)
                return false;
            _base = placed[0].Top - placed[0].Index * _pitch;

            // 最初は「動かしていない」位置（つかんだ項目の元の場所）を入れる位置にする
            int grabbedIndex = _items.IndexOf(_grabbed);
            _insert = Math.Clamp(_restIndex.Take(grabbedIndex).Count(r => r >= 0) - _grabbedInBlock, 0, _items.Count - _dragged.Count);
            _applied.Clear();
            _dropped = false;
            _active = true;
            return true;
        }

        private static IEnumerable<SelectorItem> Containers(Panel panel) =>
            panel.Children.OfType<SelectorItem>();

        private void OnDragOver(object sender, DragEventArgs e)
        {
            if (!_active || ItemsPanel is not Panel panel)
                return;
            e.AcceptedOperation = DataPackageOperation.Move;
            // 一覧の上では OS のドラッグの絵を透明にし、行そのものを動かして見せる
            s_transparent ??= new SoftwareBitmap(BitmapPixelFormat.Bgra8, 1, 1, BitmapAlphaMode.Premultiplied);
            e.DragUIOverride.SetContentFromSoftwareBitmap(s_transparent);
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
            e.Handled = true;

            if (ListMotion.FindScrollViewer(_list) is ScrollViewer viewer)
                _pointerInViewer = e.GetPosition(viewer);
            UpdatePreview(e.GetPosition(panel).Y);
            UpdateAutoScroll();
        }

        /// <summary>ポインターの位置（一覧の中の Y）から入る位置を決め、行をずらし、つかんだ行をポインターに付ける。</summary>
        private void UpdatePreview(double pointerY)
        {
            if (ItemsPanel is not Panel panel)
                return;
            // つかんだ行の上端がどの行の位置に一番近いかで、まとまりを入れる位置を決める
            double rowTop = pointerY - _grabY;
            int slot = (int)Math.Round((rowTop - _base) / _pitch);
            int insert = Math.Clamp(slot - _grabbedInBlock, 0, _items.Count - _dragged.Count);
            bool changed = insert != _insert;
            _insert = insert;
            ApplyShifts(panel, animate: changed, rowTop);
        }

        /// <summary>
        /// 作られている行それぞれを、今の入る位置に合わせた場所へずらす。
        /// 目標が変わった行だけなめらかに動かし、使い回されて別の項目になった行はその場で合わせる。
        /// </summary>
        private void ApplyShifts(Panel panel, bool animate, double grabbedTop)
        {
            int count = _dragged.Count;
            // ドラッグしている曲のまとまりの上端（つかんだ行がまとまりの _grabbedInBlock 番目）
            double blockTop = grabbedTop - _grabbedInBlock * _pitch;
            foreach (var container in Containers(panel))
            {
                int index = _list.IndexFromContainer(container);
                object? item = index >= 0 && index < _items.Count ? _items[index] : null;
                if (item == null)
                {
                    SetShift(container, null, 0, animate: false);
                    continue;
                }

                if (_dragged.Contains(item))
                {
                    // ドラッグしている曲: つかんだ行を先頭からの順に並べたまとまりで、ポインターに付いて動く（横は動かさない）。手前に描く。
                    // 一緒に動かす曲を隠して離したときに出す方法では、出すのが数コマ遅れて場所が空いて見えたので、隠さずに連れて動かす
                    Canvas.SetZIndex(container, 1);
                    int inBlock = _draggedInOrder.IndexOf(item);
                    SetShift(container, item, blockTop + inBlock * _pitch - (_base + index * _pitch), animate: false);
                    continue;
                }
                Canvas.SetZIndex(container, 0);
                int rest = _restIndex[index];
                int slot = rest < _insert ? rest : rest + count; // 入れる位置より後ろの行は、まとまりの分だけ下へ
                bool same = _applied.TryGetValue(container, out var last) && ReferenceEquals(last.Item, item);
                SetShift(container, item, (slot - index) * _pitch, animate: animate && same);
            }
        }

        private void SetShift(UIElement container, object? item, double y, bool animate)
        {
            if (_applied.TryGetValue(container, out var last) && ReferenceEquals(last.Item, item) && Math.Abs(last.Shift - y) < 0.01)
                return;
            _applied[container] = (item, y);
            Shift(container, y, animate);
        }

        /// <summary>要素を縦に y だけずらして描く。animate のときは今の位置からなめらかに、そうでなければその場で決める。</summary>
        private static void Shift(UIElement element, double y, bool animate)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            var value = new Vector3(0, (float)y, 0);
            if (!animate)
            {
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", value);
                return;
            }
            Compositor compositor = visual.Compositor;
            // 再生キューの行の移動（ListMotion）と同じ「ゆっくり止まる」曲線
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));
            var move = compositor.CreateVector3KeyFrameAnimation();
            // 動いている途中で目標が変わっても、その時点の位置から続けて動く
            move.InsertExpressionKeyFrame(0f, "this.StartingValue");
            move.InsertKeyFrame(1f, value, easing);
            move.Duration = TimeSpan.FromMilliseconds(AppConfig.QueueMoveAnimationMs);
            visual.StartAnimation("Translation", move);
        }

        // ───── 自動スクロール ─────

        /// <summary>ポインターが一覧の上端・下端の近くにあれば、自動スクロールを動かす（離れたら止める）。</summary>
        private void UpdateAutoScroll()
        {
            if (ScrollStep() == 0)
            {
                _scrollTimer?.Stop();
                return;
            }
            if (_scrollTimer == null)
            {
                _scrollTimer = _list.DispatcherQueue.CreateTimer();
                _scrollTimer.Interval = TimeSpan.FromMilliseconds(AppConfig.ReorderAutoScrollIntervalMs);
                _scrollTimer.Tick += (_, _) => ScrollTick();
            }
            if (!_scrollTimer.IsRunning)
                _scrollTimer.Start();
        }

        /// <summary>今のポインターの位置での 1 回分のスクロール量（上は負、下は正、端から遠ければ 0）。</summary>
        private double ScrollStep()
        {
            if (_pointerInViewer is not { } p || ListMotion.FindScrollViewer(_list) is not ScrollViewer viewer)
                return 0;
            double edge = AppConfig.ReorderAutoScrollEdge;
            if (p.Y < edge && viewer.VerticalOffset > 0)
                return -AppConfig.ReorderAutoScrollMaxStep * (edge - Math.Max(p.Y, 0)) / edge;
            double bottom = viewer.ViewportHeight;
            if (p.Y > bottom - edge && viewer.VerticalOffset < viewer.ScrollableHeight)
                return AppConfig.ReorderAutoScrollMaxStep * (Math.Min(p.Y, bottom) - (bottom - edge)) / edge;
            return 0;
        }

        private void ScrollTick()
        {
            double step = ScrollStep();
            if (!_active || step == 0 || ListMotion.FindScrollViewer(_list) is not ScrollViewer viewer || ItemsPanel is not Panel panel
                || _pointerInViewer is not { } p)
            {
                _scrollTimer?.Stop();
                return;
            }
            viewer.ChangeView(null, Math.Clamp(viewer.VerticalOffset + step, 0, viewer.ScrollableHeight), null, disableAnimation: true);
            viewer.UpdateLayout();
            // スクロールで中身が動いたので、同じポインターの位置を一覧の座標へ直して入る位置を決め直す
            UpdatePreview(viewer.TransformToVisual(panel).TransformPoint(p).Y);
        }

        // ───── 落とす・やめる ─────

        private void OnDragLeave(object sender, DragEventArgs e)
        {
            if (!_active)
                return;
            // DragLeave は行から行へ動いただけでも中から伝わってくるので、本当に一覧の外へ出たときだけ戻す
            var p = e.GetPosition(_list);
            if (p.X >= 0 && p.Y >= 0 && p.X < _list.ActualWidth && p.Y < _list.ActualHeight)
                return;
            _scrollTimer?.Stop();
            _pointerInViewer = null;
            // 一覧の外ではつかんだ行を付いて動かせないので、元の並びの見た目に戻しておく（戻ってくれば DragOver がまた動かす）
            ResetVisuals(animate: true);
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            if (!_active || ItemsPanel is not Panel panel)
                return;
            e.Handled = true;
            _dropped = true;
            _scrollTimer?.Stop();
            UpdatePreview(e.GetPosition(panel).Y);
            double releasedTop = e.GetPosition(panel).Y - _grabY;

            // 新しい並び: ドラッグしなかった項目の _insert 番目の前に、ドラッグした項目をまとめて入れる
            var rest = _items.Where(x => !_dragged.Contains(x)).ToList();
            var order = rest.Take(_insert).Concat(_draggedInOrder).Concat(rest.Skip(_insert)).ToList();
            if (order.SequenceEqual(_items, ReferenceEqualityComparer.Instance))
            {
                Finish(animate: true); // 動かさずに離した
                return;
            }

            // 並べ替えで選択が外れることがあるので、選んでいた項目を覚えておいて選び直す
            var selected = _list.SelectionMode == ListViewSelectionMode.Single
                ? (_list.SelectedItem is { } s ? new List<object> { s } : new List<object>())
                : _list.SelectedItems.ToList();

            // 並びを変えると、行の部品に付いている自動のアニメーション（ItemContainerTransitions・Visual の ImplicitAnimations）が
            // 古い位置から動き直させる（サイドバーで実機で確認）。ずらして見せていた位置に入れるだけなので、変える間だけ外す
            var transitions = _list.ItemContainerTransitions;
            _list.ItemContainerTransitions = null;
            var implicits = Containers(panel)
                .Select(c => (Visual: ElementCompositionPreview.GetElementVisual(c), Saved: ElementCompositionPreview.GetElementVisual(c).ImplicitAnimations))
                .ToList();
            foreach (var (visual, _) in implicits)
                visual.ImplicitAnimations = null;

            // 先頭の行を動かすと、ListView がスクロール位置を 1 行分ずらすことがある（実機で 0 → 52.8 になった）。
            // ずらして見せていた位置とそろえるため、変える前の位置を覚えておき、ずれたらその場で戻す
            var viewer = ListMotion.FindScrollViewer(_list);
            double offset = viewer?.VerticalOffset ?? 0;

            _applying = true;
            try
            {
                _apply(order);
            }
            finally
            {
                _applying = false;
            }
            _list.UpdateLayout();
            if (viewer != null && Math.Abs(viewer.VerticalOffset - offset) > 0.5)
            {
                viewer.ChangeView(null, offset, null, disableAnimation: true);
                _list.UpdateLayout();
            }

            // 新しい配置はずらして見せていた位置と同じなので、ずらした分をその場で消す（見た目は動かない）
            foreach (var container in Containers(panel))
            {
                Shift(container, 0, animate: false);
                Canvas.SetZIndex(container, 0);
            }
            // ドラッグしていた曲は、離した位置（まとまりで付いて動いていた位置）から入る場所へなめらかに収める
            double releasedBlockTop = releasedTop - _grabbedInBlock * _pitch;
            for (int b = 0; b < _draggedInOrder.Count; b++)
            {
                if (_list.ContainerFromItem(_draggedInOrder[b]) is FrameworkElement moved)
                {
                    Shift(moved, releasedBlockTop + b * _pitch - LayoutInformation.GetLayoutSlot(moved).Y, animate: false);
                    Shift(moved, 0, animate: true);
                }
            }

            if (_list.SelectionMode == ListViewSelectionMode.Single)
            {
                if (selected.Count == 1 && !ReferenceEquals(_list.SelectedItem, selected[0]))
                    _list.SelectedItem = selected[0];
            }
            else if (!selected.SequenceEqual(_list.SelectedItems, ReferenceEqualityComparer.Instance))
            {
                _list.SelectedItems.Clear();
                foreach (var item in selected)
                    _list.SelectedItems.Add(item);
            }

            // 描画が 2 回済んでから、外した自動のアニメーションを戻す
            int renders = 0;
            void Restore(object? s, object a)
            {
                if (++renders < 2)
                    return;
                CompositionTarget.Rendering -= Restore;
                _list.ItemContainerTransitions = transitions;
                foreach (var (visual, saved) in implicits)
                    visual.ImplicitAnimations = saved;
            }
            CompositionTarget.Rendering += Restore;

            _applied.Clear();
            _active = false;
        }

        /// <summary>ドラッグの終わり（ドラッグを始めた行に来る）。落とされずに終わった（一覧の外・Esc）ときは元に戻す。</summary>
        private void OnDragCompleted()
        {
            if (_active && !_dropped)
                Finish(animate: true);
            _active = false;
            _pressedContainer = null;
            _completed?.Invoke();
        }

        /// <summary>並べ替えをやめる（一覧の中身が変わったときなど）。</summary>
        private void Cancel(bool animate) => Finish(animate);

        private void Finish(bool animate)
        {
            _scrollTimer?.Stop();
            _pointerInViewer = null;
            ResetVisuals(animate);
            _applied.Clear();
            _active = false;
        }

        /// <summary>ずらした行・手前に描いた行を、元の見た目に戻す。</summary>
        private void ResetVisuals(bool animate)
        {
            if (ItemsPanel is not Panel panel)
                return;
            foreach (var container in Containers(panel))
            {
                Canvas.SetZIndex(container, 0);
                Shift(container, 0, animate);
            }
            _applied.Clear();
            // 次の DragOver で入る位置を決め直させる
            _insert = -1;
        }
    }
}
