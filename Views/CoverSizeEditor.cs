using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using MusicPlayer.Services;

namespace MusicPlayer.Views
{
    /// <summary>
    /// アルバムアートを埋め込む大きさを「幅×高さ」で指定する入力欄（CD 取り込みとタグ編集で共通）。
    /// - 上限（＝初期値）は元の大きさ。長辺が AppConfig.EmbeddedCoverMaxSize を超える画像は、縦横比を保ってそこまで縮めた大きさ。
    /// - 片方だけ変えるともう片方は元の縦横比から計算し、両方変えたときはその大きさにする。確定は Enter か欄を離れたとき。
    /// - 元と同じ大きさなら画像はそのまま（再圧縮しない）、違うときだけその大きさの JPEG にする。
    /// </summary>
    public sealed class CoverSizeEditor
    {
        /// <summary>「幅×高さ」の入力を読む。区切りは ×・x・X・*（全角の ｘ・Ｘ・＊ も）。数字の前後の空白は無視する。</summary>
        private static readonly Regex SizeRegex = new(@"^\s*(\d+)\s*[×xX*ｘＸ＊]\s*(\d+)\s*$");

        private readonly TextBox _box;
        private byte[]? _image;

        /// <summary>画像の元の幅・高さ（px）。読めない・画像なしは 0。</summary>
        private uint _originalWidth, _originalHeight;

        /// <summary>指定できる大きさの上限（＝初期値）。</summary>
        private uint _maxWidth, _maxHeight;

        /// <summary>埋め込む大きさ（入力欄の「幅×高さ」を確定した値）。</summary>
        private uint _width, _height;

        /// <summary>
        /// 入力欄で大きさを確定して、値が変わったとき（Enter・欄を離れたとき）。
        /// タグ編集はこれを受けて、表示中の画像をその大きさで対象の曲に入れる（CD 取り込みは使わない）。
        /// </summary>
        public event Action? SizeCommitted;

        /// <summary>埋め込む大きさ（確定した幅・高さ。画像なしは 0）。</summary>
        public uint Width => _width;
        public uint Height => _height;

        public CoverSizeEditor(TextBox box)
        {
            _box = box;
            _box.LostFocus += (_, _) => Commit();
            _box.KeyDown += Box_KeyDown;
            SetImage(null);
        }

        /// <summary>元と違う大きさが指定されているか（埋め込むときに縮める必要があるか）。</summary>
        public bool IsResized
        {
            get
            {
                Apply();
                return _width > 0 && _height > 0 && (_width != _originalWidth || _height != _originalHeight);
            }
        }

        /// <summary>
        /// 対象の画像を替える。入力欄には上限の大きさを入れる（拡大はしない）。画像が無い・大きさが読めないときは入力欄を使えなくする。
        /// </summary>
        public void SetImage(byte[]? image)
        {
            _image = image;
            var (_, width, height, _) = image == null ? ("", 0u, 0u, 0u) : FlacWmpWriter.ReadImageInfo(image);
            _originalWidth = width;
            _originalHeight = height;

            // 上限: 長辺が AppConfig.EmbeddedCoverMaxSize を超える画像は縦横比を保ってそこまで縮めた大きさ。
            // 計算は ImageUtil.ResizeToJpegAsync と同じ切り捨てにして、出した数字と実際の大きさがずれないようにする
            uint longSide = Math.Max(width, height);
            double scale = longSide == 0 ? 1.0 : Math.Min(1.0, (double)AppConfig.EmbeddedCoverMaxSize / longSide);
            _maxWidth = width == 0 ? 0 : Math.Max(1, (uint)(width * scale));
            _maxHeight = height == 0 ? 0 : Math.Max(1, (uint)(height * scale));
            _width = _maxWidth;
            _height = _maxHeight;

            _box.IsEnabled = longSide > 0;
            Show();
        }

        /// <summary>
        /// 画像と、前に決めた大きさ（width×height）を出す。タグ編集で、曲ごとに覚えている大きさを表示し直すときに使う。
        /// 0 のときや上限を超えるときは SetImage(image) と同じ（上限の大きさ）。
        /// </summary>
        public void SetImage(byte[]? image, uint width, uint height)
        {
            SetImage(image);
            if (width == 0 || height == 0 || _maxWidth == 0)
                return;
            _width = ClampSide(width, _maxWidth);
            _height = ClampSide(height, _maxHeight);
            Show();
        }

        /// <summary>
        /// image を width×height で埋め込む形にする（ForEmbeddingAsync の画像を指定する版）。
        /// 0 なら上限の大きさ（長辺 EmbeddedCoverMaxSize まで）。元と同じ大きさなら手を加えずにそのまま返す。
        /// </summary>
        public static async Task<byte[]> EmbedAsync(byte[] image, uint width, uint height)
        {
            var (_, originalWidth, originalHeight, _) = FlacWmpWriter.ReadImageInfo(image);
            if (originalWidth == 0 || originalHeight == 0)
                return image; // 大きさが読めない画像は触らない
            if (width == 0 || height == 0)
            {
                double scale = Math.Min(1.0, (double)AppConfig.EmbeddedCoverMaxSize / Math.Max(originalWidth, originalHeight));
                width = Math.Max(1, (uint)(originalWidth * scale));
                height = Math.Max(1, (uint)(originalHeight * scale));
            }
            if (width == originalWidth && height == originalHeight)
                return image;
            return await ImageUtil.ResizeToJpegExactAsync(image, width, height, AppConfig.EmbeddedCoverJpegQuality);
        }

        /// <summary>
        /// 埋め込む画像。指定の大きさが元と同じなら手を加えずにそのまま（Mp3tag と同じく再圧縮しない）。
        /// 違うときだけ、その大きさにした JPEG にする（長辺 2000 超の画像は必ず縮む）。
        /// </summary>
        public async Task<byte[]?> ForEmbeddingAsync()
        {
            if (_image == null)
                return null;
            // 保存・取り込みの直前に入力欄を書き換えていた場合も、その値を使う
            if (!IsResized)
                return _image;
            return await ImageUtil.ResizeToJpegExactAsync(_image, _width, _height, AppConfig.EmbeddedCoverJpegQuality);
        }

        /// <summary>入力欄に今の「幅×高さ」を出す（画像が無ければ空にして PlaceholderText の — を見せる）。</summary>
        private void Show() => _box.Text = _width > 0 && _height > 0 ? $"{_width}×{_height}" : "";

        /// <summary>
        /// 入力欄の「幅×高さ」を読み取って確定する。片方だけ変えたときは、もう片方を元の縦横比から計算する。
        /// どちらも上限を超えず、AppConfig.RipCoverMinSize を下回らないようにそろえる。読めなければ前の値に戻す。
        /// </summary>
        private void Apply()
        {
            if (_maxWidth == 0 || _maxHeight == 0)
                return;
            var m = SizeRegex.Match(_box.Text);
            if (m.Success && uint.TryParse(m.Groups[1].Value, out uint w) && uint.TryParse(m.Groups[2].Value, out uint h))
            {
                bool widthChanged = w != _width, heightChanged = h != _height;
                if (widthChanged && !heightChanged)
                    h = (uint)Math.Round((double)w * _originalHeight / _originalWidth);
                else if (heightChanged && !widthChanged)
                    w = (uint)Math.Round((double)h * _originalWidth / _originalHeight);
                _width = ClampSide(w, _maxWidth);
                _height = ClampSide(h, _maxHeight);
            }
            Show();
        }

        /// <summary>入力を確定し、大きさが変わったら SizeCommitted で知らせる。</summary>
        private void Commit()
        {
            uint width = _width, height = _height;
            Apply();
            if (width != _width || height != _height)
                SizeCommitted?.Invoke();
        }

        /// <summary>1 辺を 下限〜上限 に収める（元が下限より小さい画像は、その元の大きさを下限にする）。</summary>
        private static uint ClampSide(uint value, uint max)
            => Math.Clamp(value, Math.Min((uint)AppConfig.RipCoverMinSize, max), max);

        private void Box_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            // Enter で確定する（TextBox は 1 行なので Enter で改行は入らない）
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                Commit();
                e.Handled = true;
            }
        }
    }
}
