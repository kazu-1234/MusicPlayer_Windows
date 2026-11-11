using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace MusicPlayer.Controls
{
    /// <summary>
    /// シークバーの「見た目」（塗り・つまみ）を、描画側（Composition）のアニメーションで動かす。
    /// <para>
    /// Slider のつまみは UI スレッドのレイアウトで位置が決まるため、ピクセル単位でしか動かず、描画の回数も UI スレッドに縛られる。
    /// ここでは「今の位置 → 曲の終わり」を残り時間かけて一定の速さで進むアニメーションを描画側に渡すので、
    /// UI スレッドが何をしていても、モニターの描画ごと（144Hz なら毎秒 144 回）に小数の位置でなめらかに描かれる。
    /// </para>
    /// <para>
    /// 操作（クリック・ドラッグ・ツールチップ・読み上げ）は下にある本物の Slider が受け持つ。Slider の塗りとつまみは透明にしてあり、
    /// 寸法（線の位置・長さ、つまみの幅）は Slider の部品から読み取って合わせる。
    /// </para>
    /// </summary>
    public sealed class SmoothSeekOverlay
    {
        private readonly Slider _slider;
        private readonly FrameworkElement _host;
        private readonly FrameworkElement _fill;
        private readonly FrameworkElement _thumb;
        private readonly FrameworkElement _thumbInner;

        private readonly Compositor _compositor;

        /// <summary>
        /// アニメーションの値を入れておく入れ物。F = 進み具合（0〜1）、Left = 線の左端、Range = つまみの動く幅、
        /// Half = つまみの幅の半分、Width = 線の長さ。塗りとつまみは、この値から式（ExpressionAnimation）で位置を計算する。
        /// </summary>
        private readonly CompositionPropertySet _props;

        /// <summary>一定の速さで進ませる（途中で速くも遅くもならない）ための直線の曲線。</summary>
        private readonly CompositionEasingFunction _linear;

        /// <summary>寸法を Slider の部品から読み取れたか（読み取れるまでは何も描かない）。</summary>
        private bool _hasGeometry;

        public SmoothSeekOverlay(Slider slider, FrameworkElement host, FrameworkElement fill, FrameworkElement thumb, FrameworkElement thumbInner)
        {
            _slider = slider;
            _host = host;
            _fill = fill;
            _thumb = thumb;
            _thumbInner = thumbInner;

            _compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
            _linear = _compositor.CreateLinearEasingFunction();
            _props = _compositor.CreatePropertySet();
            _props.InsertScalar("F", 0f);
            _props.InsertScalar("Left", 0f);
            _props.InsertScalar("Range", 0f);
            _props.InsertScalar("Half", 0f);
            _props.InsertScalar("Width", 1f);

            // 塗り: 左端を軸に横へ伸び縮みさせる（長さ = つまみの中心まで）
            Visual fillVisual = ElementCompositionPreview.GetElementVisual(fill);
            fillVisual.CenterPoint = Vector3.Zero;
            var fillScale = _compositor.CreateExpressionAnimation("Vector3((p.Half + p.F * p.Range) / p.Width, 1, 1)");
            fillScale.SetReferenceParameter("p", _props);
            fillVisual.StartAnimation("Scale", fillScale);

            // つまみ: 横へずらす（Translation を使うには要素ごとに有効化が必要）
            ElementCompositionPreview.SetIsTranslationEnabled(thumb, true);
            var thumbMove = _compositor.CreateExpressionAnimation("Vector3(p.Left + p.F * p.Range, 0, 0)");
            thumbMove.SetReferenceParameter("p", _props);
            ElementCompositionPreview.GetElementVisual(thumb).StartAnimation("Translation", thumbMove);

            // 内側の丸は中心を軸に拡大・縮小する（マウスが乗ったとき・押したとき）
            thumbInner.SizeChanged += (_, _) => CenterInner();
            SetInnerScale(AppConfig.SeekThumbInnerScaleNormal, animate: false);

            slider.SizeChanged += (_, _) => UpdateGeometry();
            slider.Loaded += (_, _) => UpdateGeometry();
            slider.LayoutUpdated += Slider_LayoutUpdated;
        }

        /// <summary>テンプレートの部品ができるのは最初のレイアウトの後なので、寸法が取れるまでレイアウトのたびに試す。</summary>
        private void Slider_LayoutUpdated(object? sender, object e)
        {
            if (_hasGeometry)
            {
                _slider.LayoutUpdated -= Slider_LayoutUpdated;
                return;
            }
            UpdateGeometry();
        }

        /// <summary>
        /// Slider の線（HorizontalTrackRect）とつまみ（HorizontalThumb）の位置・大きさを読み取り、重ねる部品を同じ場所に置く。
        /// 窓の幅が変わったときにも呼ばれる（つまみの動く幅が変わるため）。
        /// </summary>
        public void UpdateGeometry()
        {
            if (FindChild<FrameworkElement>(_slider, "HorizontalTrackRect") is not { } track
                || FindChild<Thumb>(_slider, "HorizontalThumb") is not { } sliderThumb
                || track.ActualWidth <= 0)
                return;

            var origin = track.TransformToVisual(_host).TransformPoint(new Windows.Foundation.Point(0, 0));
            double width = track.ActualWidth;
            double thumbWidth = sliderThumb.ActualWidth;
            double centerY = origin.Y + track.ActualHeight / 2;

            // 塗りは線と同じ場所・同じ太さに置き、横の長さは式で伸び縮みさせる
            _fill.Width = width;
            _fill.Height = track.ActualHeight;
            _fill.Margin = new Thickness(origin.X, origin.Y, 0, 0);
            // つまみは左端に置き、横位置は式（Translation）で動かす。縦は線の中心に合わせる
            _thumb.Width = _thumb.Height = thumbWidth;
            _thumb.Margin = new Thickness(0, centerY - thumbWidth / 2, 0, 0);

            _props.InsertScalar("Left", (float)origin.X);
            _props.InsertScalar("Width", (float)Math.Max(1, width));
            _props.InsertScalar("Half", (float)(thumbWidth / 2));
            // つまみは左端が線の左端〜（線の右端 − つまみの幅）を動く。Slider と同じ動き方
            _props.InsertScalar("Range", (float)Math.Max(0, width - thumbWidth));
            _hasGeometry = true;
            _host.Opacity = 1;
        }

        /// <summary>
        /// 再生中: fraction（今の進み具合）から 1（曲の終わり）まで、remaining（残り時間）かけて一定の速さで進める。
        /// 途中で何も呼ばなくても描画側が勝手に進めるので、UI スレッドは触らない。
        /// </summary>
        public void Play(double fraction, TimeSpan remaining)
        {
            float from = (float)Math.Clamp(fraction, 0, 1);
            if (remaining <= TimeSpan.Zero || from >= 1f)
            {
                Hold(from);
                return;
            }
            var anim = _compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(0f, from);
            anim.InsertKeyFrame(1f, 1f, _linear);
            anim.Duration = remaining;
            _props.StartAnimation("F", anim);
        }

        /// <summary>一時停止中・ドラッグ中: その位置で止めて表示する。</summary>
        public void Hold(double fraction)
        {
            _props.StopAnimation("F");
            _props.InsertScalar("F", (float)Math.Clamp(fraction, 0, 1));
        }

        /// <summary>マウスが乗った・押されたときの、つまみの内側の丸の大きさ（Slider の標準の見た目に合わせる）。</summary>
        public void SetPointerState(bool over, bool pressed)
        {
            float scale = pressed ? AppConfig.SeekThumbInnerScalePressed
                : over ? AppConfig.SeekThumbInnerScaleOver
                : AppConfig.SeekThumbInnerScaleNormal;
            SetInnerScale(scale, animate: true);
        }

        private void SetInnerScale(float scale, bool animate)
        {
            Visual inner = ElementCompositionPreview.GetElementVisual(_thumbInner);
            if (!animate)
            {
                inner.Scale = new Vector3(scale, scale, 1);
                return;
            }
            var anim = _compositor.CreateVector3KeyFrameAnimation();
            anim.InsertKeyFrame(1f, new Vector3(scale, scale, 1));
            anim.Duration = TimeSpan.FromMilliseconds(AppConfig.SeekThumbScaleAnimationMs);
            inner.StartAnimation("Scale", anim);
        }

        /// <summary>拡大・縮小の軸を内側の丸の中心にする。</summary>
        private void CenterInner()
        {
            ElementCompositionPreview.GetElementVisual(_thumbInner).CenterPoint =
                new Vector3((float)_thumbInner.ActualWidth / 2, (float)_thumbInner.ActualHeight / 2, 0);
        }

        /// <summary>見た目の部品の中から、名前で要素を探す（Slider のテンプレートの部品を見つけるため）。</summary>
        private static T? FindChild<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T element && element.Name == name)
                    return element;
                if (FindChild<T>(child, name) is { } found)
                    return found;
            }
            return null;
        }
    }
}
