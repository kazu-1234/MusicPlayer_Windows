using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace MusicPlayer.Views
{
    /// <summary>
    /// 一覧（ListView）の行をなめらかに動かす小道具。
    /// <para>
    /// 並べ替えのアニメーションは「FLIP」という方法で行う: 並びを変える前に、画面に出ている行の位置を測っておき（First）、
    /// 並びを変えて配置し直した後の位置（Last）との差だけ、行を元の位置へずらして描き（Invert）、そこから 0 へ動かす（Play）。
    /// 動かすのは描画側（Composition）の Translation なので、レイアウトはやり直さず、UI スレッドも止めない。
    /// </para>
    /// </summary>
    public static class ListMotion
    {
        /// <summary>今、画面に出ている行の位置（一覧の表示枠の上端からの Y）を、行のキーごとに測る。</summary>
        /// <param name="keyOf">行の項目からキーを取り出す（再生キューなら QueueSlot.Id）。キーにできない項目は null を返す。</param>
        public static Dictionary<int, double> Snapshot(ListViewBase list, Func<object, int?> keyOf)
        {
            var result = new Dictionary<int, double>();
            if (list.ItemsPanelRoot is not Panel panel)
                return result;

            foreach (UIElement child in panel.Children)
            {
                // 使い回し待ちの行（画面外に置かれて Visibility が Collapsed のもの）は数えない
                if (child is not SelectorItem container || container.Visibility != Visibility.Visible)
                    continue;
                if (list.ItemFromContainer(container) is not { } item || keyOf(item) is not int key)
                    continue;
                result[key] = container.TransformToVisual(list).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            }
            return result;
        }

        /// <summary>
        /// 並びを変えた後に呼ぶ。配置を確定させ（UpdateLayout）、前に測った位置から今の位置へ行を動かす。
        /// 前には無かった行（新しく入った・画面外から入ってきた行）は、その場で薄い状態から表示する。
        /// </summary>
        public static void AnimateFrom(ListViewBase list, Dictionary<int, double> before, Func<object, int?> keyOf, TimeSpan duration)
        {
            if (list.ItemsPanelRoot is not Panel panel)
                return;

            // 並び替えの結果をこの場で配置まで済ませる（済ませないと「後」の位置が測れない）
            list.UpdateLayout();

            Compositor compositor = ElementCompositionPreview.GetElementVisual(list).Compositor;
            // 減速して止まる動き（標準の「ゆっくり止まる」曲線）。全行で同じものを使う
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));

            foreach (UIElement child in panel.Children)
            {
                if (child is not SelectorItem container || container.Visibility != Visibility.Visible)
                    continue;
                if (list.ItemFromContainer(container) is not { } item || keyOf(item) is not int key)
                    continue;

                double after = container.TransformToVisual(list).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                // Translation を使うには、要素ごとに一度だけ有効にしておく必要がある
                ElementCompositionPreview.SetIsTranslationEnabled(container, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(container);

                if (before.TryGetValue(key, out double from))
                {
                    float delta = (float)(from - after);
                    if (Math.Abs(delta) < 0.5f)
                        continue; // 動いていない行は何もしない
                    var move = compositor.CreateVector3KeyFrameAnimation();
                    move.InsertKeyFrame(0f, new Vector3(0, delta, 0));
                    move.InsertKeyFrame(1f, Vector3.Zero, easing);
                    move.Duration = duration;
                    visual.StartAnimation("Translation", move);
                }
                else
                {
                    // 新しく見えるようになった行は、その場でふわっと出す
                    var fade = compositor.CreateScalarKeyFrameAnimation();
                    fade.InsertKeyFrame(0f, 0f);
                    fade.InsertKeyFrame(1f, 1f, easing);
                    fade.Duration = duration;
                    visual.StartAnimation("Opacity", fade);
                }
            }
        }

        /// <summary>
        /// ListView 以外（サイドバーの項目など）で、要素そのものの位置を測る（root の左上からの Y）。
        /// まだ画面に作られていない（閉じている）要素は数えない。
        /// </summary>
        public static Dictionary<FrameworkElement, double> SnapshotElements(IEnumerable<FrameworkElement> elements, UIElement root)
        {
            var result = new Dictionary<FrameworkElement, double>();
            foreach (var element in elements)
            {
                if (element.IsLoaded && element.ActualHeight > 0)
                    result[element] = element.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            }
            return result;
        }

        /// <summary>
        /// SnapshotElements で測った位置から、並び替え後の今の位置へ要素を動かす（FLIP。AnimateFrom の要素版）。
        /// 前に測っていない要素・配置されていない要素は動かさない（その場に出るだけ）。
        /// </summary>
        public static void AnimateElementsFrom(IEnumerable<FrameworkElement> elements, UIElement root,
            Dictionary<FrameworkElement, double> before, TimeSpan duration)
        {
            // 並び替えの結果をこの場で配置まで済ませる（済ませないと「後」の位置が測れない）
            root.UpdateLayout();

            Compositor compositor = ElementCompositionPreview.GetElementVisual(root).Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));
            foreach (var element in elements)
            {
                if (!before.TryGetValue(element, out double from) || !element.IsLoaded || element.ActualHeight <= 0)
                    continue;
                double after = element.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                float delta = (float)(from - after);
                if (Math.Abs(delta) < 0.5f)
                    continue; // 動いていない要素は何もしない

                ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                var move = compositor.CreateVector3KeyFrameAnimation();
                move.InsertKeyFrame(0f, new Vector3(0, delta, 0));
                move.InsertKeyFrame(1f, Vector3.Zero, easing);
                move.Duration = duration;
                ElementCompositionPreview.GetElementVisual(element).StartAnimation("Translation", move);
            }
        }

        /// <summary>
        /// 項目の行を表示枠の一番上に合わせる。animate のときは、行が画面に作られていれば、その位置から ScrollViewer の目標位置を
        /// 計算してなめらかにスクロールする。アニメーションしないとき・行が作られていない（遠くの行）ときは ScrollIntoView で一度に合わせる
        /// （ページを開いた直後は行の位置がまだ仮の値で、計算した目標が 1 行近くずれることが実機であったため）。
        /// </summary>
        public static void ScrollItemToTop(ListViewBase list, object item, bool animate)
        {
            var viewer = FindScrollViewer(list);
            if (animate && viewer != null && list.ContainerFromItem(item) is UIElement container)
            {
                // 行の上端の、表示枠からの位置 + 今のスクロール量 = スクロールの目標位置
                double y = container.TransformToVisual(viewer).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                double target = Math.Clamp(viewer.VerticalOffset + y, 0, viewer.ScrollableHeight);

                // 並べ替えの直後などは、計算した目標が数行ずれることが実機であった（シャッフル切り替えで約 2 行手前で止まった）。
                // スクロールが止まったら行の実際の位置を測り、ずれていればもう一度だけなめらかに合わせ直す
                bool corrected = false;
                void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
                {
                    if (e.IsIntermediate)
                        return; // まだ動いている途中
                    if (corrected || list.ContainerFromItem(item) is not UIElement placed)
                    {
                        viewer.ViewChanged -= OnViewChanged;
                        return;
                    }
                    corrected = true;
                    double rest = placed.TransformToVisual(viewer).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                    if (Math.Abs(rest) > 0.5)
                        viewer.ChangeView(null, Math.Clamp(viewer.VerticalOffset + rest, 0, viewer.ScrollableHeight), null, disableAnimation: false);
                    else
                        viewer.ViewChanged -= OnViewChanged;
                }
                viewer.ViewChanged += OnViewChanged;
                // 目標が今の位置と同じならスクロールは起きず ViewChanged も来ないので、その場合は登録を外す
                if (!viewer.ChangeView(null, target, null, disableAnimation: false) || Math.Abs(target - viewer.VerticalOffset) < 0.5)
                    viewer.ViewChanged -= OnViewChanged;
                return;
            }
            list.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);

            // ScrollIntoView は行の高さを見積もりで計算することがあり、実機で 10px 余りずれて前の行の端が見えた。
            // 配置が済んでから行の実際の位置を測り、ずれていればその分だけ一度に直す
            if (viewer == null)
                return;
            list.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (list.ContainerFromItem(item) is not UIElement placed)
                    return;
                double y = placed.TransformToVisual(viewer).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                if (Math.Abs(y) > 0.5)
                    viewer.ChangeView(null, Math.Clamp(viewer.VerticalOffset + y, 0, viewer.ScrollableHeight), null, disableAnimation: true);
            });
        }

        /// <summary>一覧の中の ScrollViewer（テンプレートの部品）を探す。</summary>
        public static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer viewer)
                    return viewer;
                if (FindScrollViewer(child) is { } found)
                    return found;
            }
            return null;
        }
    }
}
