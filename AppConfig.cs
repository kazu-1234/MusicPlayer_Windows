using System;
using System.IO;

namespace MusicPlayer
{
    /// <summary>
    /// 後から調整しそうな値（UI サイズ・閾値・間隔・ビットレートなど）をまとめた場所。
    /// 処理中に数値を直書きせず、ここを書き換えるだけで挙動を変えられるようにする。
    /// </summary>
    public static class AppConfig
    {
        // ───────── アプリ識別 ─────────

        /// <summary>%AppData% のフォルダ名・Mutex 名などに使う内部名（表示名は resw の AppName）。</summary>
        public const string AppId = "MusicPlayer";

        /// <summary>%AppData%\MusicPlayer（設定・ライブラリキャッシュ・ジャケットキャッシュの置き場）。</summary>
        public static string AppDataFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppId);

        /// <summary>
        /// タグ編集で入れた「読み」（並べ替え用）を保存するファイル（AppDataFolder の中）。
        /// 読みはアプリの並べ替えにしか使わないので、曲ファイルには書かずにここへ持つ。
        /// </summary>
        public const string ReadingOverridesFileName = "readings.json";

        // ───────── 既定フォルダ ─────────

        /// <summary>ライブラリとして走査する既定フォルダ（ユーザーの「ミュージック」）。</summary>
        public static string DefaultLibraryFolder =>
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);

        /// <summary>
        /// ライブラリフォルダの直下にこの名前のフォルダがあれば、プレイリスト用フォルダとして使う（大文字小文字は区別しない）。
        /// 見つからないときに新しく作るのは先頭の名前。
        /// </summary>
        public static readonly string[] PlaylistFolderNames = { "Playlists", "プレイリスト" };

        /// <summary>m3u プレイリストを置く既定フォルダ。</summary>
        public static string DefaultPlaylistFolder => Path.Combine(DefaultLibraryFolder, "Playlists");

        /// <summary>
        /// CD 取り込みの保存先ルート。既存ライブラリの「Music\FLAC\アーティスト\アルバム」構成に合わせ、
        /// この下に「形式名\アーティスト\アルバム」を作る。
        /// </summary>
        public static string DefaultRipFolder => Path.Combine(DefaultLibraryFolder, "Music");

        // ───────── ライブラリ ─────────

        /// <summary>ライブラリに取り込む拡張子（小文字・ドット付き）。</summary>
        public static readonly string[] AudioExtensions =
            { ".flac", ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".aiff", ".aif" };

        /// <summary>
        /// 共演表記の区切りの言葉（「AI Feat. カンナ」の Feat. など）。前後が空白のときだけ区切りにする。大文字小文字は区別しない。
        /// 「and」はグループ名に含まれることが多い（CHAGE and ASKA）ので入れない。
        /// </summary>
        public static readonly string[] ArtistSeparatorWords = { "feat.", "feat", "ft.", "ft", "featuring", "with", "vs.", "vs", "x" };

        /// <summary>
        /// 区切りの言葉のうち「ゲスト参加」を表すもの。この前が主のアーティストとはっきり分かるので、
        /// ほかに手がかりが無くても前側にまとめる（× や &amp; のような対等な共演は、手がかりが無ければまとめない）。
        /// </summary>
        public static readonly string[] ArtistGuestWords = { "feat.", "feat", "ft.", "ft", "featuring", "with" };

        /// <summary>
        /// 共演表記の区切りの記号（どこにあっても区切る）。「/」はグループ名に含まれることがある（DISH//）ので入れない。
        /// </summary>
        public static readonly string[] ArtistSeparatorSymbols = { "×", "＋", "+", "&", "＆", ",", "、", ";" };

        /// <summary>タグ読み取りの並列数。HDD で上げすぎるとシークが増えて逆に遅くなる。</summary>
        public const int ScanParallelism = 4;

        // ───────── ジャケット ─────────

        /// <summary>キャッシュする縮小ジャケットの一辺（px）。グリッドと再生画面の両方で使う。</summary>
        public const uint ArtworkCacheSize = 400;

        /// <summary>ジャケット抽出の同時実行数（スクロール時に CPU を使い切らないため）。</summary>
        public const int ArtworkParallelism = 2;

        /// <summary>タグに画像が無いときに探すフォルダ内の画像ファイル名（拡張子なし、小文字）。</summary>
        public static readonly string[] FolderArtNames = { "folder", "cover", "front", "albumart", "jacket" };

        // ───────── UI サイズ ─────────

        // 再生バーは Windows 11 メディア プレーヤーの下部バーを実測して合わせた寸法（px、拡大率 100% 時。125% の画面写真 ÷ 1.25）

        /// <summary>下部の再生バーの高さ（シークバー段 + 曲情報段）。</summary>
        public const double PlayerBarHeight = 118;

        /// <summary>再生バー左のジャケットの一辺。</summary>
        public const double PlayerBarArtSize = 72;

        /// <summary>再生バーのジャケットの角丸。</summary>
        public const double PlayerBarArtCornerRadius = 4;

        /// <summary>再生バーのジャケットのウィンドウ左端からの距離（WMP はシークバーの時間表示より左に寄せている）。</summary>
        public const double PlayerBarArtLeftMargin = 8;

        /// <summary>再生バーのジャケットと曲名の間隔。</summary>
        public const double PlayerBarArtTextSpacing = 16;

        /// <summary>再生バーの曲名・アーティスト欄の最大幅（超えた分は「…」で省略）。</summary>
        public const double PlayerBarTextMaxWidth = 360;

        /// <summary>再生バーの曲名の文字サイズ（太字）。</summary>
        public const double PlayerBarTitleFontSize = 20;

        /// <summary>再生バーの 2 行目（アーティスト • アルバム）の文字サイズ。</summary>
        public const double PlayerBarArtistFontSize = 14;

        /// <summary>
        /// 再生バー・再生中画面の「アーティスト • アルバム」の行で、アーティスト名が使える幅の上限（行全体に対する割合）。
        /// アーティスト名が長くてもアルバム名が見えるようにするため。
        /// </summary>
        public const double ArtistLinkMaxWidthRatio = 0.5;

        /// <summary>再生バー中央の再生／一時停止ボタンの直径。</summary>
        public const double PlayerBarPlayButtonSize = 50;

        /// <summary>再生バーのその他のアイコンボタン（前へ・次へ・シャッフル等）の一辺。</summary>
        public const double PlayerBarIconButtonSize = 40;

        // ───────── 曲一覧の行 ─────────

        /// <summary>曲一覧 1 行の高さ（ジャケットが入る分だけ広めにする）。</summary>
        public const double TrackRowHeight = 52;

        /// <summary>曲一覧の左端に出すジャケットの一辺。</summary>
        public const double TrackRowArtSize = 40;

        /// <summary>行ジャケットをメモリに置いておく最大枚数（スクロールで戻ったときに読み直さないため）。</summary>
        public const int TrackRowArtMemoryCacheCount = 300;

        /// <summary>アルバムグリッドのタイル幅（ジャケット画像の表示サイズ）。</summary>
        public const double AlbumTileSize = 160;

        /// <summary>再生中画面の大きなジャケットの一辺。</summary>
        public const double NowPlayingArtSize = 320;

        /// <summary>アルバム詳細画面のジャケットの一辺。</summary>
        public const double DetailArtSize = 200;

        /// <summary>「戻る」で元のスクロール位置に戻すために覚えておく位置の最大数（超えたら忘れて覚え直す）。</summary>
        public const int ScrollMemoryMaxEntries = 200;

        /// <summary>
        /// 戻ったときにスクロール位置を戻す処理で、一覧の配置が終わるのを待つ最大回数（UI の処理 1 回分ずつ待つ）。
        /// 一覧が大きく配置に時間がかかっても位置が戻るよう、少し余裕を持たせる。
        /// </summary>
        public const int ScrollRestoreRetries = 20;

        /// <summary>プレイリスト・再生キューの「元に戻す（Ctrl+Z）」で遡れる回数。</summary>
        public const int UndoHistoryLimit = 20;

        /// <summary>プレイリストの自動保存で、最後の変更からこの時間（ミリ秒）待って保存する（連続操作を 1 回の保存にまとめる）。</summary>
        public const int PlaylistAutoSaveDelayMs = 800;

        /// <summary>サイドバーのプレイリストを押したまま、これだけ（DIP）動かしたらドラッグを始める（クリックと区別するため）。</summary>
        public const double PlaylistNavDragThreshold = 8;

        /// <summary>サイドバーのプレイリストをドラッグ中、入る場所を空けるために項目が上下へよけるアニメーションの長さ（ミリ秒）。再生キューの行の移動と同じ速さ。</summary>
        public const int PlaylistNavMoveAnimationMs = QueueMoveAnimationMs;

        /// <summary>プレイリストを保存する直前の内容を残すフォルダ（この下にプレイリストごとのフォルダを作る）。</summary>
        public static string PlaylistBackupFolder => Path.Combine(AppDataFolder, "playlist-backup");

        /// <summary>プレイリスト 1 つにつき残すバックアップの数（これより古いものは消す）。</summary>
        public const int PlaylistBackupCount = 20;

        // ───────── 再生 ─────────

        /// <summary>
        /// 実際の再生位置を MediaPlayer から読み直す間隔（ミリ秒）。時刻の文字もこの間隔で更新する。
        /// シークバーの塗り・つまみは、描画側（Composition）のアニメーションがモニターの描画ごとに動かす（SmoothSeekOverlay）。
        /// </summary>
        public const int PositionUpdateIntervalMs = 250;

        /// <summary>
        /// シークバーのアニメーションの推定位置と実際の再生位置の差がこの秒数以内なら、アニメーションをそのまま続ける。
        /// 毎回作り直すと、読み取りの揺れでつまみが少し戻ってガタついて見えるため。シーク・曲替わりは差が大きいので作り直る。
        /// </summary>
        public const double SeekBarResyncThresholdSeconds = 0.3;

        /// <summary>シークバーのつまみの内側の丸の大きさ（倍率）: ふだん・マウスが乗ったとき・押したとき。Windows 標準の Slider に合わせた値。</summary>
        public const float SeekThumbInnerScaleNormal = 0.86f;
        public const float SeekThumbInnerScaleOver = 1.167f;
        public const float SeekThumbInnerScalePressed = 0.71f;

        /// <summary>シークバーのつまみの内側の丸が大きさを変えるアニメーションの長さ（ミリ秒）。</summary>
        public const int SeekThumbScaleAnimationMs = 120;

        /// <summary>曲が無い（シークバーが押せない）ときの、塗り・つまみの濃さ（0〜1）。</summary>
        public const double SeekOverlayDisabledOpacity = 0.4;

        /// <summary>再生キューで、再生中の曲より前（上）に表示する曲の数（上へスクロールしたときだけ見える）。</summary>
        public const int QueueHistoryCount = 30;

        /// <summary>再生キューの並べ替え・追加・削除で、行が新しい位置へ動くアニメーションの長さ（ミリ秒）。</summary>
        public const int QueueMoveAnimationMs = 300;

        /// <summary>曲一覧の行を押したまま、これだけ（DIP）動かしたらドラッグを始める（クリックと区別するため）。</summary>
        public const double ReorderDragThreshold = 8;

        /// <summary>
        /// 曲一覧の行を押したとき、この時間（ミリ秒）以内に選択が変わっていたら、押したことで変わったとみなす
        /// （押す前に選んでいた複数の曲をまとめてドラッグするため、変わる前の選択を使う）。
        /// </summary>
        public const int ReorderSelectionChangeWindowMs = 100;

        /// <summary>曲一覧のドラッグ並べ替えで、ポインターがこの距離（DIP）まで一覧の上端・下端に近づいたら自動でスクロールする。</summary>
        public const double ReorderAutoScrollEdge = 48;

        /// <summary>自動スクロールの 1 回分の最大量（DIP）。端に近いほど速く、端に届くとこの量になる。</summary>
        public const double ReorderAutoScrollMaxStep = 18;

        /// <summary>自動スクロールの間隔（ミリ秒）。</summary>
        public const int ReorderAutoScrollIntervalMs = 16;

        /// <summary>
        /// シャッフル切り替えで行が動き終わってから、再生中の行へスクロールを始めるまでの余裕（ミリ秒）。
        /// 行の移動アニメーション（QueueMoveAnimationMs）が終わる前に位置を測ると、目標がずれるため。
        /// </summary>
        public const int QueueFollowAfterMoveMarginMs = 50;

        /// <summary>再生中画面で、曲が変わったときにジャケットを入れ替えるフェードの長さ（ミリ秒）。</summary>
        public const int ArtCrossfadeMs = 220;

        /// <summary>「前へ」を押したとき、この秒数より進んでいたら曲の頭に戻す（それ未満なら前の曲へ）。</summary>
        public const double PreviousRestartThresholdSeconds = 3;

        /// <summary>再生バーの音量をマウスホイール 1 ノッチで変える量（0〜100 のうち）。</summary>
        public const double VolumeWheelStep = 5;

        /// <summary>音量の初期値（0〜100）。</summary>
        public const double DefaultVolume = 70;

        /// <summary>
        /// エクスプローラーから開いたファイルを、この時間（ミリ秒）だけ待って溜めてからまとめて再生する。
        /// 複数選択で開くと 1 ファイルずつ別プロセスが起動して少しずつ遅れて届くため、1 つのキューにまとめるのに使う。
        /// </summary>
        public const int OpenFilesCollectMs = 400;

        // ───────── 変換（ffmpeg） ─────────

        /// <summary>exe と同じフォルダからの ffmpeg の相対パス。</summary>
        public static readonly string FfmpegRelativePath = Path.Combine("ffmpeg", "ffmpeg.exe");

        /// <summary>同時に走らせる変換の数（ffmpeg 自体もマルチスレッドなので控えめにする）。</summary>
        public const int ConvertParallelism = 2;

        /// <summary>MP3 のビットレート（kbps）。並びは 音質優先 / バランス / サイズ優先。</summary>
        public static readonly int[] Mp3Bitrates = { 320, 256, 128 };

        /// <summary>AAC のビットレート（kbps）。並びは 音質優先 / バランス / サイズ優先。</summary>
        public static readonly int[] AacBitrates = { 320, 256, 128 };

        /// <summary>FLAC の圧縮レベル（0〜12）。音質は変わらず、大きいほどファイルが小さく変換が遅い。</summary>
        public const int FlacCompressionLevel = 8;

        // ───────── CD 取り込み ─────────

        /// <summary>1 回の読み取りで要求するセクタ数。2352 byte × 26 = 61,152 byte（多くのドライブの上限 64KB 未満）。</summary>
        public const int CdSectorsPerRead = 26;

        /// <summary>読み取りエラー時の再試行回数。</summary>
        public const int CdReadRetries = 4;

        /// <summary>
        /// CD 取り込みの画面で CD ドライブが 1 台も見つからないとき、ドライブを探し直す間隔（ミリ秒）。
        /// USB ドライブを後からつないだ・認識が遅れたときに、画面を開き直さなくても使えるようにするため。
        /// </summary>
        public const int CdDrivePollMs = 2000;

        // ───────── gnudb（MusicBrainz に無い CD の予備の曲情報） ─────────

        /// <summary>gnudb（旧 freedb 互換の CD データベース）の CDDB over HTTP の窓口。</summary>
        public const string GnudbUrl = "https://gnudb.gnudb.org/~cddb/cddb.cgi";

        /// <summary>
        /// CDDB の hello（利用者名・ホスト名・アプリ名・版）。個人のメールアドレスは送らず、アプリ名と GitHub だけを名乗る。
        /// 空白は URL では + になるので、各項目に空白を入れない。
        /// </summary>
        public const string GnudbHello = "musicplayer github.com/kazu-1234 MusicPlayer 2";

        /// <summary>gnudb の候補を読みに行く最大件数（候補ごとに 1 回ずつ問い合わせるため、多すぎると遅くなる）。</summary>
        public const int GnudbMaxCandidates = 5;

        /// <summary>gnudb への 1 回の問い合わせの待ち時間の上限（秒）。</summary>
        public const int GnudbTimeoutSeconds = 15;

        // ───────── MusicBrainz ─────────

        /// <summary>MusicBrainz API の User-Agent（規約で連絡先付きの UA が必須）。</summary>
        public const string MusicBrainzUserAgent = "MusicPlayer/1.0 ( https://github.com/kazu-1234 )";

        /// <summary>MusicBrainz は 1 秒 1 リクエストまで。少し余裕を持たせる。</summary>
        public const int MusicBrainzIntervalMs = 1100;

        /// <summary>MusicBrainz が「混雑中（503）」を返したとき、やり直すまで待つ時間（ミリ秒）。</summary>
        public const int MusicBrainzBusyRetryDelayMs = 2000;

        /// <summary>
        /// アルバムアート（Cover Art Archive）の取得の待ち時間の上限（秒）。
        /// 原寸画像は archive.org へ転送されて数 MB あり、10 秒以上かかることもあるため、曲情報（20 秒）より長くする。
        /// </summary>
        public const int CoverDownloadTimeoutSeconds = 60;

        /// <summary>原寸画像が取れなかったときに代わりに取る縮小版の大きさ（Cover Art Archive の front-1200 など）。</summary>
        public const int CoverFallbackSize = 1200;

        /// <summary>
        /// CD 取り込みで指定できるアルバムアートの幅・高さ（px）の下限。
        /// 上限はその画像の元の大きさ（長辺が EmbeddedCoverMaxSize を超える画像は、そこまで縮めた大きさ）。
        /// </summary>
        public const int RipCoverMinSize = 100;

        /// <summary>CD 取り込みの保存先の履歴に残す件数。</summary>
        public const int RipFolderHistoryMax = 10;

        /// <summary>CD 取り込み画面の左側（保存の設定・ディスク・アルバム情報）の幅（DIP）。右側の曲一覧が残りを使う。</summary>
        public const double RipLeftPaneWidth = 520;

        /// <summary>CD 取り込み画面のアルバムアートの表示の大きさ（DIP）。</summary>
        public const double RipCoverPreviewSize = 148;

        /// <summary>
        /// ファイルに埋め込むジャケットの長辺の上限（px）。Windows メディア プレーヤーで取り込んだ曲と同じ 2000px。
        /// Cover Art Archive の原寸画像がこれより大きい場合だけ縮小する（小さい画像は拡大しない）。
        /// </summary>
        public const int EmbeddedCoverMaxSize = 2000;

        /// <summary>埋め込み用に縮小するときの JPEG 画質（0〜1）。</summary>
        public const double EmbeddedCoverJpegQuality = 0.92;

        /// <summary>タグ編集の「オンラインで取得」で表示する候補の最大数。</summary>
        public const int OnlineLookupMaxCandidates = 15;

        /// <summary>
        /// タグの書き込みが「別のプロセスが使用中」で失敗したときに、やり直す回数と間隔（ミリ秒）。
        /// 再生側でファイルを手放した直後は、閉じる処理が少し遅れて終わることがあるため。
        /// </summary>
        public const int TagWriteRetryCount = 5;
        public const int TagWriteRetryDelayMs = 200;

        /// <summary>
        /// タグの保存で再生中の曲のファイルを手放したあと、曲を開き直して元の位置へ戻すまで待つ上限と、確かめる間隔（ミリ秒）。
        /// </summary>
        public const int ResumeAfterReleaseTimeoutMs = 3000;
        public const int ResumeAfterReleasePollMs = 50;

        /// <summary>タグ編集の左の欄の「消す」ボタンの幅（DIP）。入力欄の右に並べる。</summary>
        public const double TagClearButtonWidth = 32;

        /// <summary>タグ編集の「消す」ボタンと入力欄のすき間（DIP）と、ボタンの × の大きさ。</summary>
        public const double TagClearButtonSpacing = 4;
        public const double TagClearButtonIconSize = 12;

        // ───────── Android 同期 ─────────
        // 値は Android 版（sync/SyncConfig.kt）と必ずそろえる

        /// <summary>Android 側の受信サーバー（HTTP）のポート。</summary>
        public const int SyncHttpPort = 51515;

        /// <summary>端末の探索に使う UDP ポート（Win がここへブロードキャストし、受信待機中の Android が返事をする）。</summary>
        public const int SyncDiscoveryPort = 51516;

        /// <summary>探索のブロードキャストで送る合言葉（Android はこれ以外のパケットには返事をしない）。</summary>
        public const string SyncDiscoveryMessage = "MPSYNC_DISCOVER";

        /// <summary>探索で返事を待つ時間（ミリ秒）。</summary>
        public const int SyncDiscoveryTimeoutMs = 2000;

        /// <summary>探索のブロードキャストを送る回数（UDP は届かないことがあるので数回送る）。</summary>
        public const int SyncDiscoveryRepeat = 3;

        /// <summary>
        /// 一覧取得・削除などの HTTP 要求のタイムアウト（秒）。
        /// Android の一覧取得は曲数が多いと時間がかかる（SD カードなどで遅い読み方になったとき）ので余裕を持たせる。
        /// </summary>
        public const int SyncRequestTimeoutSeconds = 300;

        /// <summary>
        /// 使い終わった接続を手放すまでの時間（秒）。Android 側が無通信の接続を切る時間（60 秒）より短くする。
        /// </summary>
        public const int SyncIdleConnectionSeconds = 30;

        /// <summary>
        /// 1 ファイル送信のタイムアウト（秒）。ハイレゾ FLAC は数百 MB になることがあるので長めにする。
        /// </summary>
        public const int SyncUploadTimeoutSeconds = 1800;

        /// <summary>ファイル送信時の読み出しバッファ（byte）。</summary>
        public const int SyncUploadBufferSize = 256 * 1024;

        /// <summary>
        /// 同期の相対パスの基準フォルダ（PC の「ミュージック\Music」。中に FLAC・MP3 など形式ごとのフォルダがある）。
        /// Android の同期画面で選ぶ同期先フォルダがこのフォルダに当たる（PC の FLAC\… は Android の 同期先\FLAC\… になる）。
        /// </summary>
        public static string SyncBaseFolder => Path.Combine(DefaultLibraryFolder, "Music");

        /// <summary>
        /// 同期画面の「フォルダ」の一覧に出す階層の深さ（基準フォルダからの段数）。
        /// 1 なら「FLAC」「MP3」のように、形式ごとのフォルダを選べる。
        /// </summary>
        public const int SyncFolderDepth = 1;

        /// <summary>
        /// 同期画面のフォルダの形式の番号。SyncBaseFolder や SyncFolderDepth を変えたら 1 増やす
        /// （保存済みのフォルダ選択が古い形式なら、フォルダだけ全部チェックの状態に戻すため）。
        /// 1 = 基準「ミュージック」・2 段、2 = 基準「ミュージック\Music」・1 段。
        /// </summary>
        public const int SyncFolderFormat = 2;

        /// <summary>同期画面の削除候補・転送予定の一覧に表示する最大件数（多すぎると画面が重くなるため）。</summary>
        public const int SyncPreviewMaxItems = 500;

        // ───────── iPhone 同期（iTunes 経由） ─────────

        /// <summary>iTunes を外から操作する COM の名前（iTunes が入っていればこの名前で登録されている）。</summary>
        public const string ITunesProgId = "iTunes.Application";

        /// <summary>
        /// iPhone の「ミュージック」へそのまま同期できる形式。これ以外（FLAC など）の曲は、
        /// 同じ名前の ITunesPreferredExtension のファイルに読み替えて iTunes に渡す。
        /// </summary>
        public static readonly string[] ITunesSyncExtensions = { ".mp3", ".m4a", ".aac", ".wav", ".aif", ".aiff" };

        /// <summary>
        /// iPhone 同期の音源フォルダの既定（ミュージック\Music\MP3）。FLAC フォルダと同じ並びで MP3 を持っている前提。
        /// 同期画面で変えたら Settings.ITunesSourceFolder に保存される。
        /// </summary>
        public static string DefaultITunesSourceFolder => Path.Combine(SyncBaseFolder, "MP3");

        /// <summary>iTunes へ曲を追加したとき、取り込み完了を確かめる間隔（ミリ秒）。</summary>
        public const int ITunesAddPollMs = 100;

        /// <summary>
        /// iTunes の操作が「deleted」などで失敗したときに、取り直してやり直す回数（1 回の操作あたり）。
        /// iCloud ミュージックライブラリがオンだと、書き換えの途中で iTunes の中のプレイリストが作り直され、古い参照が使えなくなるため。
        /// </summary>
        public const int ITunesRetryCount = 30;

        /// <summary>やり直す前に待つ時間（ミリ秒）。iTunes の中の作り直しが終わるのを待つ。</summary>
        public const int ITunesRetryDelayMs = 300;

        /// <summary>結果のお知らせに名前を並べる、入れられなかった曲の最大件数（多すぎると読めないため）。</summary>
        public const int ITunesSkippedPreviewCount = 5;
    }
}
