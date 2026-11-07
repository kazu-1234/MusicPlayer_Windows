using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Services
{
    /// <summary>
    /// gnudb（旧 freedb 互換の CD データベース）から曲情報を取得する。MusicBrainz に無い CD の予備として使う。
    /// <para>
    /// CDDB という昔からの仕組みで、CD の目次から計算した 8 桁の Disc ID で検索する（MusicBrainz の Disc ID とは別物）。
    /// HTTP で「cddb query」（候補の一覧）→「cddb read」（候補 1 件の中身）の順に問い合わせる。
    /// 中身は「キー=値」の行の並び（DTITLE=アーティスト / アルバム、TTITLE0=1 曲目の曲名 …）。
    /// </para>
    /// </summary>
    public static class GnudbClient
    {
        private static readonly HttpClient Http = CreateClient();

        /// <summary>CD の 1 秒は 75 セクタ。</summary>
        private const int SectorsPerSecond = 75;

        /// <summary>MusicBrainz と同じく、LBA に先頭 2 秒（150 セクタ）のプリギャップを足したものを CDDB のオフセットにする。</summary>
        private const int PregapSectors = 150;

        /// <summary>CD の目次から gnudb の候補を探す。見つからなければ空の一覧。通信に失敗したら例外。</summary>
        public static async Task<List<CdReleaseInfo>> LookupAsync(CdDisc disc, CancellationToken token)
        {
            var results = new List<CdReleaseInfo>();
            var offsets = disc.AudioTracks.Select(t => t.StartLba + PregapSectors).ToList();
            int leadOut = disc.TrackEndLba[^1] + PregapSectors;
            string discId = CddbDiscId(offsets, leadOut);

            // cddb query <discid> <曲数> <各曲のオフセット…> <ディスク全体の秒数>
            string query = $"cddb query {discId} {offsets.Count} {string.Join(" ", offsets)} {leadOut / SectorsPerSecond}";
            var lines = await CommandAsync(query, token);
            if (lines.Count == 0)
                return results;

            // 応答コード: 200 = 完全一致 1 件（同じ行に候補）、210 / 211 = 候補の一覧が続く、202 = 見つからない
            var candidates = new List<(string Category, string Id)>();
            string status = lines[0];
            if (status.StartsWith("200 ", StringComparison.Ordinal))
            {
                var parts = status.Split(' ', 4);
                if (parts.Length >= 3)
                    candidates.Add((parts[1], parts[2]));
            }
            else if (status.StartsWith("210", StringComparison.Ordinal) || status.StartsWith("211", StringComparison.Ordinal))
            {
                foreach (string line in lines.Skip(1).TakeWhile(l => l != "."))
                {
                    var parts = line.Split(' ', 3);
                    if (parts.Length >= 2)
                        candidates.Add((parts[0], parts[1]));
                }
            }

            foreach (var (category, id) in candidates.Take(AppConfig.GnudbMaxCandidates))
            {
                var info = await ReadAsync(category, id, disc.AudioTracks.Count, token);
                if (info != null)
                    results.Add(info);
            }
            return results;
        }

        /// <summary>候補 1 件（カテゴリ + Disc ID）の中身を読み、CdReleaseInfo にする。</summary>
        private static async Task<CdReleaseInfo?> ReadAsync(string category, string id, int trackCount, CancellationToken token)
        {
            var lines = await CommandAsync($"cddb read {category} {id}", token);
            if (lines.Count == 0 || !lines[0].StartsWith("210", StringComparison.Ordinal))
                return null;

            // 「キー=値」を集める。長い値は同じキーの行が何行にも分かれて届くので、つなげる
            var values = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines.Skip(1))
            {
                if (line == ".")
                    break;
                if (line.StartsWith('#'))
                    continue; // コメント行
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line[..eq];
                if (!values.TryGetValue(key, out var sb))
                    values[key] = sb = new StringBuilder();
                sb.Append(line[(eq + 1)..]);
            }
            string Get(string key) => values.TryGetValue(key, out var sb) ? Unescape(sb.ToString()).Trim() : "";

            // DTITLE は「アーティスト / アルバム」。区切りが無ければ両方に同じ名前を入れる（CDDB の決まり）
            string dtitle = Get("DTITLE");
            int slash = dtitle.IndexOf(" / ", StringComparison.Ordinal);
            string artist = slash >= 0 ? dtitle[..slash].Trim() : dtitle;
            string album = slash >= 0 ? dtitle[(slash + 3)..].Trim() : dtitle;

            var info = new CdReleaseInfo
            {
                Title = album,
                Artist = artist,
                Year = Get("DYEAR"),
                Genre = Get("DGENRE"),
                Source = "gnudb"
            };

            var titles = Enumerable.Range(0, trackCount).Select(i => Get($"TTITLE{i}")).ToList();
            // オムニバス盤は曲名が「アーティスト / 曲名」の形で入っている。全曲がその形のときだけ分ける
            // （曲名そのものに「 / 」を含む曲を、誤ってアーティストと曲名に分けないため）
            bool perTrackArtist = titles.All(t => t.Contains(" / ", StringComparison.Ordinal));
            for (int i = 0; i < titles.Count; i++)
            {
                string title = titles[i], trackArtist = artist;
                if (perTrackArtist)
                {
                    int s = title.IndexOf(" / ", StringComparison.Ordinal);
                    trackArtist = title[..s].Trim();
                    title = title[(s + 3)..].Trim();
                }
                info.Tracks.Add(new CdTrackInfo { Number = i + 1, Title = title, Artist = trackArtist });
            }
            return info;
        }

        /// <summary>
        /// CDDB の Disc ID（8 桁の 16 進）を計算する。
        /// 上位 2 桁 = 各曲の開始秒の「各桁の数字の和」の合計 % 255、中 4 桁 = ディスクの長さ（秒）、下 2 桁 = 曲数。
        /// </summary>
        private static string CddbDiscId(IReadOnlyList<int> offsets, int leadOut)
        {
            static int DigitSum(int n)
            {
                int sum = 0;
                for (; n > 0; n /= 10)
                    sum += n % 10;
                return sum;
            }

            int checksum = offsets.Sum(o => DigitSum(o / SectorsPerSecond));
            int length = leadOut / SectorsPerSecond - offsets[0] / SectorsPerSecond;
            uint id = ((uint)(checksum % 0xFF) << 24) | ((uint)length << 8) | (uint)offsets.Count;
            return id.ToString("x8");
        }

        /// <summary>CDDB のコマンドを 1 つ送り、応答を行ごとに返す（proto=6 で UTF-8 の応答を受け取る）。</summary>
        private static async Task<List<string>> CommandAsync(string command, CancellationToken token)
        {
            string url = $"{AppConfig.GnudbUrl}?cmd={Plus(command)}&hello={Plus(AppConfig.GnudbHello)}&proto=6";
            string text = await Http.GetStringAsync(url, token);
            return text.Replace("\r\n", "\n").Split('\n').ToList();
        }

        /// <summary>CDDB over HTTP では、コマンドの空白を + にして送る（それ以外の文字は URL 用にエスケープする）。</summary>
        private static string Plus(string s) => string.Join("+", s.Split(' ').Select(Uri.EscapeDataString));

        /// <summary>値の中のエスケープ（\n = 改行、\t = タブ、\\ = \）を元に戻す。</summary>
        private static string Unescape(string s) =>
            s.Replace("\\n", " ").Replace("\\t", " ").Replace("\\\\", "\\");

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(AppConfig.GnudbTimeoutSeconds) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AppConfig.MusicBrainzUserAgent);
            return client;
        }
    }
}
