using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MusicPlayer.Services
{
    /// <summary>CD 取り込みの FLAC に書くタグ（WMP で取り込んだ曲と同じ項目）。空の項目は書かない。</summary>
    public sealed class FlacWmpTags
    {
        public string Title { get; init; } = "";
        public string CdToc { get; init; } = "";
        public string Artist { get; init; } = "";
        public string Album { get; init; } = "";
        public string Genre { get; init; } = "";
        public string AlbumArtist { get; init; } = "";
        public uint Year { get; init; }
        public uint TrackNumber { get; init; }

        /// <summary>ディスク番号。0 なら書かない（1 枚ものは WMP と同じく書かない）。</summary>
        public uint DiscNumber { get; init; }
    }

    /// <summary>
    /// FLAC のメタデータ部分（ファイル先頭の「ブロック」の並び）を、WMP で取り込んで Mp3tag でジャケットを入れた
    /// ファイルと同じ形に書き直す。音声データ（フレーム）には一切触らない。
    /// <para>
    /// 並び: STREAMINFO → SEEKTABLE → VORBIS_COMMENT → PICTURE → PADDING。
    /// - SEEKTABLE: ffmpeg は書かないので、ここで作る（libFLAC の既定と同じく 10 秒ごと）。シークが速くなる。
    /// - VORBIS_COMMENT: WMP と同じ項目・並び（TITLE, WM/MCDI, ARTIST, ALBUM, GENRE, ALBUMARTIST, DATE, TRACKNUMBER）。
    ///   トラック番号は 0 を付けない。ffmpeg が付ける ENCODER は書かない。
    /// - PICTURE: Mp3tag と同じく、画像のバイト列はそのまま入れ、種類=表紙・説明=空・幅/高さ/色深度は画像から読んだ値。
    /// TagLib ではブロックの並びやシークテーブルを決められないため、自分で組み立てる。
    /// </para>
    /// </summary>
    public static class FlacWmpWriter
    {
        // ───────── 調整値 ─────────

        /// <summary>シークポイントの間隔（秒）。libFLAC（flac コマンドの既定 -S 10s）と同じ。</summary>
        private const int SeekPointIntervalSeconds = 10;

        /// <summary>
        /// 末尾に残す空き（PADDING）のバイト数。後からタグを書き足しても、ファイル全体を書き直さずに済むようにするため
        /// （TagLib の既定と同じ大きさ）。
        /// </summary>
        private const int PaddingBytes = 4096;

        // ───────── FLAC の決まった値 ─────────

        private const byte BlockStreamInfo = 0, BlockPadding = 1, BlockSeekTable = 3, BlockVorbisComment = 4, BlockPicture = 6;

        /// <summary>PICTURE の種類「表紙（Front cover）」。</summary>
        private const uint PictureTypeFrontCover = 3;

        /// <summary>1 つのシークポイントのバイト数（サンプル番号 8 + 位置 8 + サンプル数 2）。</summary>
        private const int SeekPointBytes = 18;

        /// <summary>
        /// タグとジャケットを書き直す。cover が null ならジャケットは入れない。
        /// 書き終えるまでは一時ファイルに書き、最後に入れ替える（途中で失敗しても元のファイルを壊さない）。
        /// </summary>
        public static void Write(string path, FlacWmpTags tags, byte[]? cover)
        {
            byte[] file = File.ReadAllBytes(path);
            if (file.Length < 4 || Encoding.ASCII.GetString(file, 0, 4) != "fLaC")
                throw new InvalidDataException("not a FLAC file");

            // 1) 今のブロックを読む（STREAMINFO・SEEKTABLE・VORBIS の vendor・ほかの種類のブロックを取り出す）
            byte[]? streamInfo = null, seekTable = null;
            string vendor = "";
            var others = new List<(byte Type, byte[] Data)>();
            int pos = 4;
            bool last = false;
            while (!last)
            {
                last = (file[pos] & 0x80) != 0;
                byte type = (byte)(file[pos] & 0x7F);
                int length = (file[pos + 1] << 16) | (file[pos + 2] << 8) | file[pos + 3];
                var data = file.AsSpan(pos + 4, length).ToArray();
                pos += 4 + length;
                switch (type)
                {
                    case BlockStreamInfo: streamInfo = data; break;
                    case BlockSeekTable: seekTable = data; break;
                    case BlockVorbisComment: vendor = ReadVendor(data); break;
                    case BlockPicture: case BlockPadding: break; // 作り直す
                    default: others.Add((type, data)); break; // CUESHEET などはそのまま残す
                }
            }
            if (streamInfo == null)
                throw new InvalidDataException("STREAMINFO not found");
            int audioStart = pos;

            seekTable ??= BuildSeekTable(file, audioStart, streamInfo);

            // 2) WMP と同じ並びで組み立てる
            var blocks = new List<(byte Type, byte[] Data)> { (BlockStreamInfo, streamInfo) };
            if (seekTable.Length > 0)
                blocks.Add((BlockSeekTable, seekTable));
            blocks.Add((BlockVorbisComment, BuildVorbisComment(vendor, tags)));
            if (cover != null)
                blocks.Add((BlockPicture, BuildPicture(cover)));
            blocks.AddRange(others);
            blocks.Add((BlockPadding, new byte[PaddingBytes]));

            string tmp = path + ".tmp";
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                output.Write(Encoding.ASCII.GetBytes("fLaC"));
                for (int i = 0; i < blocks.Count; i++)
                {
                    var (type, data) = blocks[i];
                    // 先頭 1 バイト = 最後のブロックかの印（最上位ビット）+ 種類、続く 3 バイト = 長さ
                    output.WriteByte((byte)((i == blocks.Count - 1 ? 0x80 : 0) | type));
                    output.WriteByte((byte)(data.Length >> 16));
                    output.WriteByte((byte)(data.Length >> 8));
                    output.WriteByte((byte)data.Length);
                    output.Write(data);
                }
                output.Write(file, audioStart, file.Length - audioStart);
            }
            File.Move(tmp, path, overwrite: true);
        }

        // ───────── VORBIS_COMMENT ─────────

        private static string ReadVendor(byte[] data)
        {
            int length = BitConverter.ToInt32(data, 0);
            return Encoding.UTF8.GetString(data, 4, length);
        }

        /// <summary>WMP と同じ項目・並びの Vorbis Comment（中の数値はリトルエンディアン）。</summary>
        private static byte[] BuildVorbisComment(string vendor, FlacWmpTags t)
        {
            var fields = new List<string>();
            void Add(string key, string value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    fields.Add($"{key}={value.Trim()}");
            }
            Add("TITLE", t.Title);
            Add("WM/MCDI", t.CdToc);
            Add("ARTIST", t.Artist);
            Add("ALBUM", t.Album);
            Add("GENRE", t.Genre);
            Add("ALBUMARTIST", t.AlbumArtist);
            Add("DATE", t.Year > 0 ? t.Year.ToString() : "");
            Add("TRACKNUMBER", t.TrackNumber > 0 ? t.TrackNumber.ToString() : ""); // 「2」のように 0 を付けない
            Add("DISCNUMBER", t.DiscNumber > 0 ? t.DiscNumber.ToString() : "");

            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            byte[] v = Encoding.UTF8.GetBytes(vendor);
            w.Write(v.Length);
            w.Write(v);
            w.Write(fields.Count);
            foreach (string f in fields)
            {
                byte[] b = Encoding.UTF8.GetBytes(f);
                w.Write(b.Length);
                w.Write(b);
            }
            return ms.ToArray();
        }

        // ───────── PICTURE（Mp3tag と同じ形） ─────────

        /// <summary>PICTURE ブロック（中の数値はビッグエンディアン）。画像のバイト列は手を加えずに入れる。</summary>
        private static byte[] BuildPicture(byte[] image)
        {
            var (mime, width, height, depth) = ReadImageInfo(image);
            using var ms = new MemoryStream();
            void U32(uint value)
            {
                ms.WriteByte((byte)(value >> 24));
                ms.WriteByte((byte)(value >> 16));
                ms.WriteByte((byte)(value >> 8));
                ms.WriteByte((byte)value);
            }
            byte[] m = Encoding.ASCII.GetBytes(mime);
            U32(PictureTypeFrontCover);
            U32((uint)m.Length);
            ms.Write(m);
            U32(0);          // 説明（空）
            U32(width);
            U32(height);
            U32(depth);
            U32(0);          // 色数（パレット画像のときだけ使う。JPEG は 0）
            U32((uint)image.Length);
            ms.Write(image);
            return ms.ToArray();
        }

        /// <summary>
        /// 画像の形式・幅・高さ・色深度（1 ピクセルのビット数）を、ファイルの先頭部分から読む。
        /// JPEG は SOF マーカー（大きさと色の数）、PNG は IHDR を見る。読めない形式は大きさ 0 にする。
        /// </summary>
        public static (string Mime, uint Width, uint Height, uint Depth) ReadImageInfo(byte[] img)
        {
            // PNG: 8 バイトの署名の後に IHDR（幅 4・高さ 4・ビット深度 1・色の種類 1）
            if (img.Length > 26 && img[0] == 0x89 && img[1] == 'P' && img[2] == 'N' && img[3] == 'G')
            {
                uint w = BigEndian(img, 16), h = BigEndian(img, 20);
                int bits = img[24];
                int channels = img[25] switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 3 };
                return ("image/png", w, h, (uint)(bits * channels));
            }

            // JPEG: FF D8 の後、マーカー（FF xx + 長さ 2）を順に飛ばし、SOF0〜SOF15（C4・C8・CC を除く）を探す
            if (img.Length > 4 && img[0] == 0xFF && img[1] == 0xD8)
            {
                int i = 2;
                while (i + 9 < img.Length)
                {
                    if (img[i] != 0xFF) { i++; continue; }
                    byte marker = img[i + 1];
                    if (marker == 0xFF) { i++; continue; }
                    int segment = (img[i + 2] << 8) | img[i + 3];
                    if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                    {
                        uint h = (uint)((img[i + 5] << 8) | img[i + 6]);
                        uint w = (uint)((img[i + 7] << 8) | img[i + 8]);
                        uint components = img[i + 9];
                        return ("image/jpeg", w, h, img[i + 4] * components); // 精度（8）× 色の数（3）= 24
                    }
                    i += 2 + segment;
                }
                return ("image/jpeg", 0, 0, 24);
            }
            return ("image/jpeg", 0, 0, 0);
        }

        private static uint BigEndian(byte[] b, int i) => (uint)((b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3]);

        // ───────── SEEKTABLE ─────────

        /// <summary>
        /// 音声フレームを先頭から順にたどり、10 秒ごとのシークポイントを作る。
        /// 各ポイントは「その時刻を含むフレームの先頭サンプル番号・音声の先頭からのバイト位置・フレームのサンプル数」。
        /// フレームの区切りは同期コード（FF F8 / FF F9）と、ヘッダーの CRC-8・フレーム番号の連続で確かめる
        /// （音声データの中に偶然同じ並びがあっても、区切りと誤らないため）。たどれなければ空（シークテーブルなし）。
        /// </summary>
        private static byte[] BuildSeekTable(byte[] file, int audioStart, byte[] streamInfo)
        {
            int minBlock = (streamInfo[0] << 8) | streamInfo[1];
            int minFrameSize = (streamInfo[4] << 16) | (streamInfo[5] << 8) | streamInfo[6];
            int sampleRate = (streamInfo[10] << 12) | (streamInfo[11] << 4) | (streamInfo[12] >> 4);
            long totalSamples = ((long)(streamInfo[13] & 0x0F) << 32) | BigEndian(streamInfo, 14);
            if (sampleRate <= 0 || totalSamples <= 0)
                return Array.Empty<byte>();

            // フレームの一覧（先頭サンプル番号・位置・サンプル数）
            var frames = new List<(long Sample, long Offset, int Samples)>();
            int pos = audioStart;
            long expectedNumber = 0;
            while (pos < file.Length - 1)
            {
                if (!TryReadFrameHeader(file, pos, out bool variable, out long number, out int blockSize)
                    || (!variable && number != expectedNumber))
                {
                    // 今の位置がフレームの先頭でなければ、次の同期コードまで進める
                    pos = NextSync(file, pos + 1);
                    if (pos < 0)
                        break;
                    continue;
                }
                long sample = variable ? number : number * minBlock;
                frames.Add((sample, pos - audioStart, blockSize));
                expectedNumber = variable ? 0 : number + 1;
                if (sample + blockSize >= totalSamples)
                    break;
                // 次のフレームは、少なくとも最小のフレームの大きさだけ先にある
                pos += Math.Max(minFrameSize, 1);
                pos = NextSync(file, pos);
                if (pos < 0)
                    break;
            }
            if (frames.Count == 0)
                return Array.Empty<byte>();

            // 10 秒ごとの時刻を含むフレームをポイントにする（同じフレームが続いたら 1 つにまとめる）
            var points = new List<(long Sample, long Offset, int Samples)>();
            long step = (long)sampleRate * SeekPointIntervalSeconds;
            int f = 0;
            for (long target = 0; target < totalSamples; target += step)
            {
                while (f + 1 < frames.Count && frames[f + 1].Sample <= target)
                    f++;
                if (points.Count == 0 || points[^1].Sample != frames[f].Sample)
                    points.Add(frames[f]);
            }

            var table = new byte[points.Count * SeekPointBytes];
            for (int i = 0; i < points.Count; i++)
            {
                int o = i * SeekPointBytes;
                WriteBigEndian(table, o, points[i].Sample, 8);
                WriteBigEndian(table, o + 8, points[i].Offset, 8);
                WriteBigEndian(table, o + 16, points[i].Samples, 2);
            }
            return table;
        }

        private static int NextSync(byte[] b, int from)
        {
            for (int i = from; i < b.Length - 1; i++)
            {
                if (b[i] == 0xFF && (b[i + 1] & 0xFE) == 0xF8)
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// フレームヘッダーを読む。同期コード・予約ビット・CRC-8 が合っていれば true。
        /// number は固定ブロック長ならフレーム番号、可変ならサンプル番号（UTF-8 と同じ可変長の符号で入っている）。
        /// </summary>
        private static bool TryReadFrameHeader(byte[] b, int pos, out bool variable, out long number, out int blockSize)
        {
            variable = false;
            number = 0;
            blockSize = 0;
            if (pos + 6 >= b.Length || b[pos] != 0xFF || (b[pos + 1] & 0xFE) != 0xF8)
                return false;
            variable = (b[pos + 1] & 0x01) != 0;
            int blockCode = b[pos + 2] >> 4, rateCode = b[pos + 2] & 0x0F;
            if (rateCode == 0x0F || (b[pos + 3] & 0x01) != 0 || (b[pos + 3] >> 4) >= 11)
                return false; // 使われていない値 = フレームの先頭ではない

            // 可変長の数値（先頭バイトの上位の 1 の数が、続くバイト数を表す）
            int i = pos + 4;
            byte first = b[i++];
            int extra;
            if ((first & 0x80) == 0) { number = first; extra = 0; }
            else if ((first & 0xE0) == 0xC0) { number = first & 0x1F; extra = 1; }
            else if ((first & 0xF0) == 0xE0) { number = first & 0x0F; extra = 2; }
            else if ((first & 0xF8) == 0xF0) { number = first & 0x07; extra = 3; }
            else if ((first & 0xFC) == 0xF8) { number = first & 0x03; extra = 4; }
            else if ((first & 0xFE) == 0xFC) { number = first & 0x01; extra = 5; }
            else if (first == 0xFE) { number = 0; extra = 6; }
            else return false;
            if (i + extra + 3 >= b.Length)
                return false;
            for (int k = 0; k < extra; k++)
            {
                if ((b[i] & 0xC0) != 0x80)
                    return false;
                number = (number << 6) | (long)(b[i++] & 0x3F);
            }

            blockSize = blockCode switch
            {
                1 => 192,
                >= 2 and <= 5 => 576 << (blockCode - 2),
                6 => b[i++] + 1,
                7 => ((b[i++] << 8) | b[i++]) + 1,
                >= 8 => 256 << (blockCode - 8),
                _ => 0
            };
            if (blockSize == 0)
                return false;
            if (rateCode == 12) i += 1;
            else if (rateCode is 13 or 14) i += 2;

            // ヘッダー全体（CRC の直前まで）の CRC-8（多項式 x^8 + x^2 + x + 1）
            byte crc = 0;
            for (int k = pos; k < i; k++)
            {
                crc ^= b[k];
                for (int bit = 0; bit < 8; bit++)
                    crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
            }
            return i < b.Length && crc == b[i];
        }

        private static void WriteBigEndian(byte[] buffer, int offset, long value, int bytes)
        {
            for (int k = bytes - 1; k >= 0; k--)
            {
                buffer[offset + k] = (byte)value;
                value >>= 8;
            }
        }
    }
}
