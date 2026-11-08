using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Services
{
    /// <summary>iTunes への反映の結果（同期画面のお知らせに使う）。</summary>
    public sealed class ITunesSyncResult
    {
        /// <summary>反映したプレイリストの数（変更なしも含む）。</summary>
        public int Playlists { get; set; }

        /// <summary>そのうち iTunes に無かったので新しく作った数。</summary>
        public int Created { get; set; }

        /// <summary>そのうち中身が同じだったので触らなかった数。</summary>
        public int Unchanged { get; set; }

        /// <summary>iTunes のライブラリに無かったので追加した曲の数。</summary>
        public int AddedToLibrary { get; set; }

        /// <summary>ファイルが無い・同期できる形式が見つからないなどで、iTunes に入れられなかった曲。</summary>
        public List<string> Skipped { get; } = new();

        /// <summary>同じ名前のスマートプレイリストが iTunes にあったため、書き換えなかったプレイリスト名。</summary>
        public List<string> SmartConflicts { get; } = new();

        /// <summary>iTunes の操作に失敗したプレイリスト（「名前（理由）」の形）。</summary>
        public List<string> Failed { get; } = new();
    }

    /// <summary>
    /// このアプリのプレイリストを、同じ名前の iTunes のプレイリストへ書き写す（iTunes のライブラリを整えるだけ。iPhone の同期は iTunes で行う）。
    ///
    /// しくみ:
    /// - iTunes の COM（AppConfig.ITunesProgId）で操作する。iPhone の「ミュージック」へ曲を入れられるのは Apple のソフトだけなので、
    ///   同期そのものは iTunes に任せ、このアプリは「iTunes のプレイリストの中身」をそろえる。
    /// - iTunes のプレイリストは消して作り直さず、中身だけを入れ替える。
    ///   iTunes の「選択したプレイリストを同期」はプレイリストごとの内部 ID で覚えているので、作り直すと同期対象から外れてしまうため。
    /// - アプリに無い iTunes のプレイリストには触らない。
    ///
    /// AppRuntime が所有する（画面を離れて戻っても、実行中かどうかを持ち続けるため）。
    /// </summary>
    public sealed class ITunesSyncService
    {
        // iTunes COM の定数（iTunes COM SDK の列挙値）
        private const int PlaylistKindUser = 2;     // ITPlaylistKindUser: 普通のプレイリスト（スマートも含む）
        private const int SpecialKindNone = 0;      // ITUserPlaylistSpecialKindNone: 「ミュージック」などの特別な一覧ではない

        private readonly PlaylistService _playlists;

        public ITunesSyncService(PlaylistService playlists)
        {
            _playlists = playlists;
        }

        /// <summary>反映の実行中か（画面を離れて戻ってきたときに、ボタンの状態を合わせるため）。</summary>
        public bool IsRunning { get; private set; }

        /// <summary>iTunes が入っているか（COM の名前が登録されているか）。</summary>
        public static bool IsAvailable => Type.GetTypeFromProgID(AppConfig.ITunesProgId) != null;

        /// <summary>アプリの全プレイリストを iTunes へ反映する（iPhone の同期は始めない）。</summary>
        /// <param name="sourceFolder">曲を取ってくる音源フォルダ（例: ミュージック\Music\MP3）。</param>
        /// <param name="progress">今やっていることの表示（UI スレッドで作った Progress を渡す）。</param>
        public async Task<ITunesSyncResult> RunAsync(string sourceFolder, IProgress<string> progress)
        {
            IsRunning = true;
            try
            {
                var result = new ITunesSyncResult();

                // アプリ側のプレイリストを読み、各曲を「iTunes に渡すファイル」に読み替えておく
                // （ファイルの読み込みと読み替えは COM と関係ないので、COM のスレッドに入る前に済ませる）
                progress.Report(Strings.Get("ITunes_ReadingPlaylists"));
                var sources = new List<(string Name, List<string> Paths)>();
                foreach (var info in await _playlists.ListAsync())
                {
                    var doc = await _playlists.LoadAsync(info.Path);
                    var paths = doc.Entries.Select(e => e.Track.Path).ToList();
                    // 存在確認でディスクを読むので、UI を止めないよう別スレッドで行う
                    var targets = await Task.Run(() => paths.Select(p => (Source: p, Target: ResolveTarget(p, sourceFolder))).ToList());
                    foreach (var t in targets.Where(t => t.Target == null))
                        result.Skipped.Add(t.Source);
                    sources.Add((info.Name, targets.Where(t => t.Target != null).Select(t => t.Target!).ToList()));
                }

                return await RunOnStaThreadAsync(() => Apply(sources, result, progress));
            }
            finally
            {
                IsRunning = false;
            }
        }

        /// <summary>
        /// プレイリストの曲を、音源フォルダの中の同じ曲（iPhone に同期できる形式）に読み替える。
        /// 1. 曲の「形式のフォルダより下」の部分を音源フォルダの下で探す
        ///    （ミュージック\Music\FLAC\アーティスト\アルバム\曲.flac → 音源フォルダ\アーティスト\アルバム\曲.mp3）。
        ///    拡張子は AppConfig.ITunesSyncExtensions の順に試す（MP3 が先頭）。
        /// 2. 見つからなくても、元の曲が同期できる形式（MP3 など）なら元の曲をそのまま使う（音源フォルダの外の MP3 も入れるため）。
        /// どちらも無ければ null（その曲は入れない）。
        /// </summary>
        private static string? ResolveTarget(string path, string sourceFolder)
        {
            string? tail = TailOf(path, sourceFolder);
            if (tail != null)
            {
                foreach (string extension in AppConfig.ITunesSyncExtensions)
                {
                    string candidate = Path.Combine(sourceFolder, Path.ChangeExtension(tail, extension));
                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            bool syncable = AppConfig.ITunesSyncExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());
            return syncable && File.Exists(path) ? path : null;
        }

        /// <summary>
        /// 曲のパスのうち、音源フォルダの下で探すための部分（アーティスト\アルバム\曲.flac）。
        /// - 音源フォルダの中の曲なら、音源フォルダからの相対パス
        /// - 同期の基準フォルダ（ミュージック\Music）の中の曲なら、1 段目（FLAC・MP3 などの形式のフォルダ）を除いた残り
        /// - それ以外（基準の外のフォルダの曲）は null
        /// </summary>
        private static string? TailOf(string path, string sourceFolder)
        {
            string? inSource = RelativeInside(sourceFolder, path);
            if (inSource != null)
                return inSource;

            string? inBase = RelativeInside(AppConfig.SyncBaseFolder, path);
            if (inBase == null)
                return null;
            int separator = inBase.IndexOf(Path.DirectorySeparatorChar);
            return separator > 0 ? inBase[(separator + 1)..] : null; // 基準フォルダの直下のファイルは形式のフォルダが無いので対象外
        }

        /// <summary>path が folder の中にあれば folder からの相対パス、外なら null。</summary>
        private static string? RelativeInside(string folder, string path)
        {
            string relative = Path.GetRelativePath(folder, path);
            bool outside = Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            return outside ? null : relative;
        }

        /// <summary>
        /// COM の呼び出しを専用の STA スレッドで行う。
        /// iTunes の COM は STA（シングルスレッド アパートメント）前提で作られているため。UI スレッドで行うと画面が固まるので別スレッドにする。
        /// </summary>
        private static Task<T> RunOnStaThreadAsync<T>(Func<T> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    tcs.SetResult(work());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            })
            { IsBackground = true, Name = "itunes-sync" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return tcs.Task;
        }

        /// <param name="sources">プレイリスト名と、読み替え済みの iTunes に渡すファイルの並び。</param>
        /// <param name="result">読み替えで入れられなかった曲を入れた結果（ここに件数を足していく）。</param>
        private ITunesSyncResult Apply(List<(string Name, List<string> Paths)> sources, ITunesSyncResult result,
            IProgress<string> progress)
        {
            Type type = Type.GetTypeFromProgID(AppConfig.ITunesProgId)
                        ?? throw new InvalidOperationException(Strings.Get("ITunes_NotInstalled"));

            // iTunes が起動していなければ、ここで起動する（COM の決まり）
            progress.Report(Strings.Get("ITunes_Connecting"));
            dynamic app = Activator.CreateInstance(type)!;
            try
            {
                progress.Report(Strings.Get("ITunes_ReadingLibrary"));
                var library = new LibraryIndex(app);

                for (int n = 0; n < sources.Count; n++)
                {
                    var (name, paths) = sources[n];
                    progress.Report(Strings.Format("ITunes_ApplyingFormat", name, n + 1, sources.Count));
                    try
                    {
                        ApplyPlaylist(app, name, paths, library, result);
                    }
                    catch (Exception ex) when (ex is COMException or InvalidOperationException)
                    {
                        // やり直しても続けられなかったとき。1 つの失敗で残りを止めないよう、記録して次のプレイリストへ進む
                        result.Failed.Add($"{name}（{ex.Message}）");
                        AppRuntime.AppendLifetimeLog($"itunes-playlist-failed name={name} {ex}");
                    }
                }

                return result;
            }
            finally
            {
                // iTunes 本体の参照を手放す（手放さないと、iTunes を閉じるときに「スクリプトが使用中」と出ることがある）
                Marshal.FinalReleaseComObject(app);
            }
        }

        /// <summary>iTunes の曲・プレイリストの永続 ID（64bit を上位・下位の 32bit に分けて扱うのが iTunes COM の決まり）。</summary>
        private readonly record struct PersistentId(int High, int Low)
        {
            public static PersistentId Of(dynamic app, dynamic item) =>
                new((int)app.ITObjectPersistentIDHigh[item], (int)app.ITObjectPersistentIDLow[item]);
        }

        /// <summary>
        /// iTunes の全曲の「ファイルの場所 → ライブラリ内の番号」。プレイリストの曲を iTunes の曲に対応づけるのに使う。
        /// 最初に読むのは場所だけにして、永続 ID は実際にプレイリストに入れる曲の分だけ後から取る
        /// （全曲の ID を取ると 2950 曲で 2 秒以上かかるため）。
        /// COM の曲の参照そのものは持たない: iTunes の中で曲やプレイリストが作り直されると古い参照は
        /// 「deleted」で使えなくなる（iCloud ミュージックライブラリがオンだと書き換えの途中でも起きる）。永続 ID は変わらない。
        /// </summary>
        private sealed class LibraryIndex
        {
            private readonly dynamic _app;
            private Dictionary<string, int> _indexByLocation = new(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, PersistentId> _idByLocation = new(StringComparer.OrdinalIgnoreCase);

            public LibraryIndex(dynamic app)
            {
                _app = app;
                Scan();
            }

            private void Scan()
            {
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                dynamic tracks = _app.LibraryPlaylist.Tracks;
                int count = tracks.Count;
                for (int i = 1; i <= count; i++) // COM のコレクションは 1 から数える
                {
                    string? location = LocationOf(tracks.Item(i));
                    if (!string.IsNullOrEmpty(location))
                        map.TryAdd(location, i);
                }
                _indexByLocation = map;
            }

            /// <summary>その場所の曲の永続 ID。iTunes に無ければ false。</summary>
            public bool TryGetId(string location, out PersistentId id)
            {
                if (_idByLocation.TryGetValue(location, out id))
                    return true;
                // 番号で取り出し、場所が合っているか確かめてから ID を取る。
                // 合わなければ（読んだあとに iTunes 側で並びが変わった）、1 回だけ全曲を読み直す
                for (int pass = 0; pass < 2; pass++)
                {
                    if (_indexByLocation.TryGetValue(location, out int index))
                    {
                        try
                        {
                            dynamic track = _app.LibraryPlaylist.Tracks.Item(index);
                            if (string.Equals(LocationOf(track), location, StringComparison.OrdinalIgnoreCase))
                            {
                                id = PersistentId.Of(_app, track);
                                _idByLocation[location] = id;
                                return true;
                            }
                        }
                        catch (COMException)
                        {
                            // 取り出した曲がもう使えない（iTunes の中で作り直された）。下で読み直す
                        }
                    }
                    else if (pass == 0)
                    {
                        return false; // 読んだときに無かった曲（呼び出し側で追加する）
                    }
                    if (pass == 0)
                        Scan();
                }
                return false;
            }

            /// <summary>追加した曲を覚える（同じ曲がほかのプレイリストにも出てきたとき、二重に追加しないため）。</summary>
            public void Remember(string location, PersistentId id) => _idByLocation[location] = id;
        }

        /// <summary>
        /// プレイリストの参照を使い回し、操作に失敗したときだけ名前で探し直す（毎回探すと 1 回約 15 ミリ秒かかって遅いため）。
        /// </summary>
        private sealed class PlaylistHandle
        {
            private readonly dynamic _app;
            private readonly string _name;
            private dynamic? _playlist;

            public PlaylistHandle(dynamic app, string name)
            {
                _app = app;
                _name = name;
            }

            /// <summary>今のプレイリスト（覚えていなければ名前で探す。見つからなければ例外にして、やり直させる）。</summary>
            public dynamic Get() =>
                _playlist ??= FindUserPlaylist(_app, _name) ?? throw new COMException(Strings.Format("ITunes_PlaylistNotFoundFormat", _name));

            /// <summary>
            /// 操作を行い、失敗したら覚えている参照を捨てて少し待ち、探し直してやり直す。
            /// iTunes の中でプレイリストが作り直されると、それまでの参照が「deleted」になるため。
            /// </summary>
            public void Run(Action<dynamic> action)
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        action(Get());
                        return;
                    }
                    catch (COMException) when (attempt < AppConfig.ITunesRetryCount)
                    {
                        _playlist = null;
                        Thread.Sleep(AppConfig.ITunesRetryDelayMs);
                    }
                }
            }
        }

        /// <summary>1 つのプレイリストを反映する。</summary>
        private static void ApplyPlaylist(dynamic app, string name, List<string> paths, LibraryIndex library, ITunesSyncResult result)
        {
            var desired = BuildDesiredTracks(app, paths, library, result);

            if (FindUserPlaylist(app, name) == null)
            {
                app.CreatePlaylist(name);
                result.Created++;
            }

            var handle = new PlaylistHandle(app, name);
            bool isSmart = false;
            handle.Run(playlist => isSmart = (bool)playlist.Smart);
            if (isSmart)
            {
                result.SmartConflicts.Add(name); // スマートプレイリストは条件で中身が決まるので、手で入れ替えられない
                return;
            }

            result.Playlists++;
            if (!ReplaceContents(app, handle, desired))
                result.Unchanged++;
        }

        /// <summary>名前が同じ iTunes の普通のプレイリスト（「ミュージック」などの特別な一覧は除く）。無ければ null。</summary>
        private static dynamic? FindUserPlaylist(dynamic app, string name)
        {
            dynamic playlists = app.LibrarySource.Playlists;
            int count = playlists.Count;
            for (int i = 1; i <= count; i++)
            {
                try
                {
                    dynamic p = playlists.Item(i);
                    if ((int)p.Kind == PlaylistKindUser && (int)p.SpecialKind == SpecialKindNone && (string)p.Name == name)
                        return p;
                }
                catch (COMException)
                {
                    // 一覧を読んでいる間に消えた・作り直されたプレイリストは飛ばす
                }
            }
            return null;
        }

        /// <summary>
        /// 読み替え済みのファイルの並びを、iTunes の曲の永続 ID の並びにする。iTunes に無い曲は追加する（追加できなければ飛ばす）。
        /// </summary>
        private static List<PersistentId> BuildDesiredTracks(dynamic app, List<string> paths, LibraryIndex library,
            ITunesSyncResult result)
        {
            var desired = new List<PersistentId>();
            // 同じ曲を 2 回入れない（FLAC と MP3 の両方が同じ MP3 に読み替わった場合など）
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string target in paths)
            {
                if (!used.Add(target))
                    continue;

                if (!library.TryGetId(target, out var id))
                {
                    PersistentId? added = AddToLibrary(app, target);
                    if (added == null)
                    {
                        result.Skipped.Add(target);
                        continue;
                    }
                    id = added.Value;
                    library.Remember(target, id);
                    result.AddedToLibrary++;
                }
                desired.Add(id);
            }
            return desired;
        }

        /// <summary>
        /// iTunes のプレイリストの中身を desired にそろえる。
        /// 先頭から同じ並びの部分はそのまま残し、違い始めた所から後ろだけを外して入れ直す
        /// （末尾に曲を足しただけなら、足した分だけで済む。全部同じなら何もしない）。
        /// 外す・入れるは 1 曲ずつで、失敗しても「今の曲数」から続きをやり直せる形にしてある。
        /// </summary>
        /// <returns>書き換えたら true。</returns>
        private static bool ReplaceContents(dynamic app, PlaylistHandle handle, List<PersistentId> desired)
        {
            // 先頭から何曲目まで同じか数える
            int keep = 0;
            int count = 0;
            handle.Run(playlist =>
            {
                dynamic tracks = playlist.Tracks;
                count = tracks.Count;
                keep = 0;
                while (keep < count && keep < desired.Count && PersistentId.Of(app, tracks.Item(keep + 1)) == desired[keep])
                    keep++;
            });
            if (keep == count && keep == desired.Count)
                return false;

            // 違い始めた所から後ろを外す。プレイリスト経由で取った曲の Delete は「プレイリストから外す」だけ（ライブラリからは消えない）。
            // 後ろから 1 曲ずつ外すので、やり直しても残りの曲数から続けられる
            bool done = false;
            while (!done)
            {
                handle.Run(playlist =>
                {
                    dynamic tracks = playlist.Tracks;
                    int now = tracks.Count;
                    if (now <= keep)
                        done = true;
                    else
                        tracks.Item(now).Delete();
                });
            }

            // 足りない分を順に入れる。曲はライブラリから永続 ID で取り直す。
            // やり直しのときに 2 回入れないよう、入れる前に「今の曲数 = 次に入れる位置」を確かめる
            dynamic libraryTracks = app.LibraryPlaylist.Tracks;
            for (int k = keep; k < desired.Count; k++)
            {
                int index = k;
                handle.Run(playlist =>
                {
                    if ((int)playlist.Tracks.Count > index)
                        return; // 前回の試みで入っていた
                    dynamic track;
                    try
                    {
                        track = libraryTracks.ItemByPersistentID(desired[index].High, desired[index].Low);
                    }
                    catch (COMException)
                    {
                        libraryTracks = app.LibraryPlaylist.Tracks; // ライブラリ側の参照も古くなっていたら取り直す
                        throw;
                    }
                    playlist.AddTrack(track);
                });
            }
            return true;
        }

        /// <summary>iTunes のライブラリに 1 曲追加して、その曲の永続 ID を返す（追加できなければ null）。</summary>
        private static PersistentId? AddToLibrary(dynamic app, string path)
        {
            dynamic? status = app.LibraryPlaylist.AddFile(path);
            if (status == null)
                return null;
            // 追加は iTunes の中で非同期に進むので、終わるまで待つ
            while ((bool)status.InProgress)
                Thread.Sleep(AppConfig.ITunesAddPollMs);
            dynamic? added = status.Tracks;
            // dynamic は null 判定のあとも「null かもしれない」と警告されるので、判定済みであることを ! で伝える
            if (added == null || (int)added!.Count == 0)
                return null;
            return PersistentId.Of(app, added!.Item(1));
        }

        /// <summary>曲のファイルの場所。ファイルでない曲（ストリーミングなど）は場所を持たず例外になるので null にする。</summary>
        private static string? LocationOf(dynamic track)
        {
            try
            {
                return (string?)track.Location;
            }
            catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                return null;
            }
        }
    }
}
