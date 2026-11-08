using Microsoft.UI.Xaml;
using MusicPlayer.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WinUiShared;

namespace MusicPlayer
{
    /// <summary>
    /// プロセス寿命（二重起動イベント・システム復帰・再生/ライブラリサービス）を管理する常駐オブジェクト。
    /// 共通処理は WinUiShared.AppRuntimeBase。ウィンドウ型（AppSetup.Profile）なので
    /// タスクトレイ・自動起動なし、MainWindow の × でプロセスごと終了する。復帰監視は使う（SystemResumed）。
    /// </summary>
    public sealed class AppRuntime : AppRuntimeBase
    {
        private readonly Settings _settings;
        private readonly AppState _appState;

        public AppRuntime(Application app, Settings settings)
            : base(app, settings)
        {
            _settings = settings;

            // サービスはプロセスに 1 つ。ウィンドウを作り直しても再生・ライブラリは維持される
            var library = new LibraryService(settings, UiDispatcher);
            var playback = new PlaybackService(UiDispatcher, settings);
            var playlists = new PlaylistService(settings, library);
            var sync = new AndroidSyncService(settings, library, playlists);
            var iTunesSync = new ITunesSyncService(playlists);
            _appState = new AppState(settings, library, playback, playlists, sync, iTunesSync);
        }

        public AppState AppState => _appState;

        /// <summary>ライブラリのキャッシュを読み終えたら完了する（起動時に前回のアルバム・アーティストを開き直すのに使う）。</summary>
        public Task LibraryCacheLoaded => _libraryCacheLoaded.Task;
        public Settings Settings => _settings;

        /// <summary>現在のメインウィンドウの ID（ファイル選択ダイアログの親に使う）。</summary>
        public Microsoft.UI.WindowId MainWindowId => CurrentMainWindow?.AppWindow.Id ?? default;

        protected override Window CreateMainWindow() => new MainWindow(this);

        /// <param name="openFiles">起動時のコマンドライン引数で渡された音声ファイル（エクスプローラーから開いたとき）。</param>
        public void Start(IReadOnlyList<string>? openFiles)
        {
            // 共通の起動（テーマ・二重起動リスナー・復帰監視・MainWindow 表示）。ウィンドウ型なので常に窓を出す
            Start(launchInBackground: false, requestInteractiveShow: true);

            // エクスプローラーから開いて起動したときは、そのファイルを再生するので前回のキューは戻さない
            bool restoreQueue = openFiles is not { Count: > 0 };
            if (!restoreQueue)
                QueueOpenFiles(openFiles!);

            _ = StartLibraryAsync(restoreQueue);
        }

        /// <summary>キャッシュで即表示 → バックグラウンドで差分スキャン、の順に起動する。</summary>
        /// <param name="restoreQueue">キャッシュを読んだ後に、前回終了時のキューを（再生せずに）戻すか。</param>
        private async Task StartLibraryAsync(bool restoreQueue)
        {
            try
            {
                // ライブラリ内に「Playlists」フォルダがあれば、そこをプレイリスト用フォルダにする
                _appState.Playlists.ApplyDetectedFolder();
                await _appState.Library.LoadCacheAsync();
            }
            catch (Exception ex)
            {
                AppendLifetimeLog($"library-cache-failed {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                // キャッシュを読み終えたら（失敗しても）、待っていた「ファイルを開く」を進めてよい
                _libraryCacheLoaded.TrySetResult();
            }

            // ライブラリの曲として引き当てられるよう、キャッシュの後に戻す（スキャンは待たない）
            if (restoreQueue)
                await RestoreLastQueueAsync();

            try
            {
                await _appState.Library.ScanAsync();
            }
            catch (Exception ex)
            {
                AppendLifetimeLog($"library-scan-failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ───────── 前回終了時のキュー ─────────

        /// <summary>終了時のキュー（再生順のパス・再生中の位置・再生元）を設定に書き込む（保存は OnExitCore の Save で行う）。</summary>
        private void SaveLastQueue()
        {
            var playback = _appState.Playback;
            var slots = playback.QueueSlots;
            _settings.LastQueuePaths = slots.Select(s => s.Track.Path).ToList();
            _settings.LastQueueIndex = slots.Count == 0 ? -1 : playback.CurrentPlayOrderIndex;
            _settings.LastQueueSource = slots.Count == 0 ? "" : playback.SourceKey ?? "";
            _settings.LastQueueSourceIndexes = slots.Count == 0 ? new() : playback.PlayOrderSourceIndexes.ToList();
        }

        /// <summary>
        /// 前回終了時のキューを、再生せずに戻す（終了時の曲を選んだ状態・0 秒）。
        /// 消えたファイルは除き、終了時の曲が消えていたら、その位置にずれてきた曲を選ぶ。
        /// </summary>
        private async Task RestoreLastQueueAsync()
        {
            try
            {
                var paths = _settings.LastQueuePaths.ToList();
                int index = _settings.LastQueueIndex;
                if (paths.Count == 0 || index < 0 || IsExitingProcess)
                    return;
                var sourceIndexes = _settings.LastQueueSourceIndexes.ToList();
                var library = _appState.Library;

                // ライブラリ外の曲はタグを読むのでディスク I/O になる。UI スレッドを止めないよう別スレッドで解決する
                var restored = await Task.Run(() =>
                {
                    var list = new List<(Models.Track Track, int SourceIndex)>();
                    int newIndex = -1;
                    for (int i = 0; i < paths.Count; i++)
                    {
                        // 終了時の曲が消えていても、その次に残っている曲を選ぶ（位置を詰める）
                        if (i == index)
                            newIndex = list.Count;
                        if (!System.IO.File.Exists(paths[i]) || !LibraryService.IsAudioFile(paths[i]))
                            continue;
                        var track = library.FindByPath(paths[i]) ?? library.GetOrRead(paths[i]);
                        list.Add((track, i < sourceIndexes.Count ? sourceIndexes[i] : -1));
                    }
                    return (List: list, Index: newIndex);
                });

                if (restored.List.Count == 0)
                    return;
                int start = Math.Clamp(restored.Index, 0, restored.List.Count - 1);
                string? source = string.IsNullOrEmpty(_settings.LastQueueSource) ? null : _settings.LastQueueSource;
                // 再生エンジンと画面の更新は UI スレッドで行う
                UiDispatcher.TryEnqueue(() =>
                {
                    // 復元を待つ間に別の曲を再生し始めていたら（ファイルを開いた・曲を選んだ）、そちらを優先する
                    if (IsExitingProcess || _appState.Playback.HasQueue)
                        return;
                    _appState.Playback.RestoreQueue(restored.List.Select(x => x.Track).ToList(),
                        restored.List.Select(x => x.SourceIndex).ToList(), start, source);
                });
            }
            catch (Exception ex)
            {
                // 戻せなくても起動は続ける（前回の曲が選ばれていないだけ）
                AppendLifetimeLog($"restore-queue-failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ───────── エクスプローラーから開いたファイルの再生 ─────────

        /// <summary>
        /// ライブラリのキャッシュを読み終えたら完了する。開いたファイルがライブラリの曲かどうかは、これを待ってから判定する
        /// （スキャン完了までは待たない。キャッシュがあれば一瞬で、初回起動のようにキャッシュが無ければライブラリ外として再生する）。
        /// </summary>
        private readonly TaskCompletionSource _libraryCacheLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>まとめて処理するまで溜めている「開く」依頼のパス（UI スレッドだけで触る）。</summary>
        private readonly List<string> _pendingOpenFiles = new();
        private bool _openFlushScheduled;

        /// <summary>
        /// 開く依頼を溜める。エクスプローラーで複数選択して開くと 1 ファイルごとに別プロセスが起動して 1 件ずつ届くので、
        /// AppConfig.OpenFilesCollectMs だけ待ってから 1 つのキューにまとめて再生する。UI スレッドから呼ぶ。
        /// </summary>
        public void QueueOpenFiles(IReadOnlyList<string> paths)
        {
            _pendingOpenFiles.AddRange(paths);
            if (_openFlushScheduled)
                return;

            _openFlushScheduled = true;
            // タイマーはフィールドで持ち続ける。ローカル変数だけだと、時間が来る前にガベージコレクションで回収されて
            // Tick が一度も来ないことがあり、エクスプローラーから開いた曲が再生されなかった（ログにも何も残らなかった）
            if (_openFlushTimer == null)
            {
                _openFlushTimer = UiDispatcher.CreateTimer();
                _openFlushTimer.Interval = TimeSpan.FromMilliseconds(AppConfig.OpenFilesCollectMs);
                _openFlushTimer.IsRepeating = false;
                _openFlushTimer.Tick += (_, _) =>
                {
                    var files = _pendingOpenFiles.ToList();
                    _pendingOpenFiles.Clear();
                    _openFlushScheduled = false;
                    _ = OpenFilesAsync(files);
                };
            }
            _openFlushTimer.Start();
        }

        /// <summary>「開く」依頼をまとめるためのタイマー（QueueOpenFiles 参照）。</summary>
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _openFlushTimer;

        /// <summary>
        /// 開いたファイルを再生する。
        /// - 1 曲だけで、それがライブラリの曲 → その曲を含むアルバムを、その曲から通常再生（シャッフルなし）
        /// - ライブラリ外の曲や複数の曲 → 渡された順に、その曲だけを再生（ライブラリには追加しない）
        /// </summary>
        private async Task OpenFilesAsync(IReadOnlyList<string> paths)
        {
            try
            {
                await _libraryCacheLoaded.Task;
                if (IsExitingProcess)
                    return;

                var library = _appState.Library;
                // 同じファイルが二重に届いても 1 回だけ。存在しない・音声でないものは除く
                var files = paths.Select(p => System.IO.Path.GetFullPath(p.Trim('"')))
                                 .Where(p => System.IO.File.Exists(p) && LibraryService.IsAudioFile(p))
                                 .Distinct(StringComparer.OrdinalIgnoreCase)
                                 .ToList();
                // 開いた件数を残す（再生されないと言われたとき、依頼が届いたかを後から確かめられるように）
                AppendLifetimeLog($"open-files {files.Count}/{paths.Count}");
                if (files.Count == 0)
                    return;

                if (files.Count == 1 && library.FindByPath(files[0]) is { } known)
                {
                    // アルバムは「アーティスト|アルバム|形式」でまとめてあるので、曲のパスから引き当て表で探す
                    var album = library.AlbumOf(known);
                    if (album != null)
                    {
                        _appState.Playback.PlayTracks(album.Tracks, album.Tracks.IndexOf(known), shuffle: false,
                            sourceKey: PlaybackSources.Album(album));
                        return;
                    }
                }

                // ライブラリ外の曲はタグを読む必要がある（ディスク I/O なので UI スレッドを止めないよう別スレッドで）
                var tracks = await Task.Run(() => files.Select(library.GetOrRead).ToList());
                if (!IsExitingProcess)
                    _appState.Playback.PlayTracks(tracks, 0, shuffle: false);
            }
            catch (Exception ex)
            {
                AppendLifetimeLog($"open-files-failed {ex}");
            }
        }

        /// <summary>2 つ目のプロセスからの表示依頼。開くファイルが添えられていれば、それも再生する（BG スレッドから呼ばれる）。</summary>
        protected override void OnInteractiveShowRequested()
        {
            var files = OpenRequestChannel.TryConsume();
            ShowOrCreateMainWindow();
            if (files.Count > 0)
                UiDispatcher.TryEnqueue(() => QueueOpenFiles(files));
        }

        /// <summary>終了時（窓を閉じた後）。再生・同期を止め、操作のたびには保存していない値（音量など）を書き出す。</summary>
        protected override void OnExitCore()
        {
            // 次の起動で同じ曲を選んだ状態に戻すため、再生を止める前にキューを書き写す
            try { SaveLastQueue(); } catch (Exception ex) { AppendLifetimeLog($"save-queue-failed {ex.Message}"); }
            try { _appState.Playback.Dispose(); } catch { }
            try { _appState.Sync.Dispose(); } catch { }
            _settings.Save();
        }
    }
}
