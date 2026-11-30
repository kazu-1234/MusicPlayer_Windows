using System;
using System.Collections.Generic;
using System.IO;
using MusicPlayer.Models;
using MusicPlayer.Services;
using Newtonsoft.Json;
using WinUiShared;

namespace MusicPlayer
{
    public class Settings : AppHostSettingsBase
    {
        public Settings()
        {
            // このアプリの既定値（基底クラスの既定と違うもの）。保存値があればそちらが使われる
            WindowWidth = 1200;
            WindowHeight = 760;
        }

        // ───────── ライブラリ・フォルダ ─────────

        /// <summary>ライブラリとして走査するフォルダ。</summary>
        public List<string> LibraryFolders { get; set; } = new() { AppConfig.DefaultLibraryFolder };

        /// <summary>m3u プレイリストのフォルダ。</summary>
        public string PlaylistFolder { get; set; } = AppConfig.DefaultPlaylistFolder;

        /// <summary>
        /// プレイリスト一覧の並び順（ファイル名。サイドバーでドラッグして決める）。
        /// ここに無いプレイリスト（新しく作った・外から置いた）は、並べたものの後ろに名前順で並ぶ。
        /// フォルダを変えても同じ名前なら同じ位置に来るよう、パスではなくファイル名で持つ。
        /// </summary>
        public List<string> PlaylistOrder { get; set; } = new();

        /// <summary>ライブラリの形式フィルタ（"" = すべて）。</summary>
        public string LibraryFormatFilter { get; set; } = "";

        /// <summary>ライブラリで最後に開いていた表示（Songs / Albums / Artists）。</summary>
        public string LibraryView { get; set; } = "Albums";

        /// <summary>曲一覧の並べ替え（ライブラリ・アーティスト詳細で共通）。</summary>
        public SortSpec SongsSort { get; set; } = new();

        /// <summary>アルバム一覧の並べ替え。</summary>
        public SortSpec AlbumsSort { get; set; } = new();

        /// <summary>アーティスト一覧の並べ替え。</summary>
        public SortSpec ArtistsSort { get; set; } = new();

        /// <summary>名前の並べ方（かな・漢字を分ける／漢字も読みで混ぜる）。</summary>
        public NameSortMode NameSortMode { get; set; } = NameSortMode.Separate;

        /// <summary>プレイリストの変更を自動で保存する（オフなら「保存」ボタンで保存）。</summary>
        public bool PlaylistAutoSave { get; set; } = true;

        // ───────── 再生 ─────────

        public double Volume { get; set; } = AppConfig.DefaultVolume;
        public bool Shuffle { get; set; }
        public RepeatMode Repeat { get; set; } = RepeatMode.Off;

        /// <summary>終了時の再生キュー（再生順の曲のパス）。次の起動で同じ曲を選んだ状態（一時停止・0 秒）に戻すため。</summary>
        public List<string> LastQueuePaths { get; set; } = new();

        /// <summary>LastQueuePaths の中で、終了時に再生していた曲の位置（-1 = なし）。</summary>
        public int LastQueueIndex { get; set; } = -1;

        /// <summary>終了時のキューの再生元（PlaybackService.SourceKey。"" = 再生元なし）。</summary>
        public string LastQueueSource { get; set; } = "";

        /// <summary>LastQueuePaths の各曲の、再生元の一覧での位置（-1 = キューに後から追加した曲）。</summary>
        public List<int> LastQueueSourceIndexes { get; set; } = new();

        // ───────── サイドバー ─────────

        /// <summary>サイドバーの「プレイリスト」を開いているか（次の起動でも同じ開閉にする）。</summary>
        public bool NavPlaylistsExpanded { get; set; } = true;

        /// <summary>サイドバーの「編集」を開いているか。</summary>
        public bool NavEditExpanded { get; set; } = true;

        // ───────── 前回の音楽ページ（次の起動で同じページから始める） ─────────

        /// <summary>最後に開いていた音楽のページ（"Library" / "NowPlaying" / "Playlist" / "Album" / "Artist"）。</summary>
        public string LastMusicPage { get; set; } = "Library";

        /// <summary>LastMusicPage の対象（プレイリストのパス・アルバムの Key・アーティスト名。ライブラリ・再生中は ""）。</summary>
        public string LastMusicPageParam { get; set; } = "";

        /// <summary>ライブラリで一番上に見えていた項目の見出し（"B" など。"" = 一番上から）。</summary>
        public string LibraryScrollHeader { get; set; } = "";

        /// <summary>LibraryScrollHeader を保存したときのタブ（Songs / Albums / Artists）。違うタブでは使わない。</summary>
        public string LibraryScrollView { get; set; } = "";

        // ───────── CD 取り込み ─────────

        public string RipFolder { get; set; } = AppConfig.DefaultRipFolder;

        /// <summary>CD 取り込みの保存先の履歴（新しい順。AppConfig.RipFolderHistoryMax 件まで）。</summary>
        public List<string> RipFolderHistory { get; set; } = new();
        public AudioFormat RipFormat { get; set; } = AudioFormat.Flac;
        public QualityPreset RipPreset { get; set; } = QualityPreset.Quality;

        /// <summary>CD 取り込みで、曲情報の候補を選んだときにアルバムアートも自動で取得するか。</summary>
        public bool RipAutoCover { get; set; } = true;

        // ───────── 変換 ─────────

        public AudioFormat ConvertFormat { get; set; } = AudioFormat.Mp3;
        public QualityPreset ConvertPreset { get; set; } = QualityPreset.Quality;

        /// <summary>変換の出力先。空なら元ファイルと同じフォルダ。</summary>
        public string ConvertOutputFolder { get; set; } = "";

        /// <summary>変換の出力先の履歴（新しい順。AppConfig.RipFolderHistoryMax 件まで。「元と同じフォルダ」は入れない）。</summary>
        public List<string> ConvertFolderHistory { get; set; } = new();

        // ───────── Android 同期 ─────────

        /// <summary>同期する拡張子（小文字・ドット付き）。空なら初回表示時にライブラリにある全部を選ぶ。</summary>
        public List<string> SyncExtensions { get; set; } = new();

        /// <summary>同期するフォルダ（同期の基準フォルダからの相対パス、区切りは "/"）。空なら初回表示時に全部を選ぶ。</summary>
        public List<string> SyncFolders { get; set; } = new();

        /// <summary>
        /// SyncFolders を書いたときのフォルダの形式（AppConfig.SyncFolderFormat）。
        /// 基準フォルダや段数を変えると保存済みの値が今のフォルダと合わなくなるので、違っていたらフォルダの選択だけ初回扱いに戻す。
        /// </summary>
        public int SyncFolderFormat { get; set; }

        /// <summary>同期しないプレイリスト（ファイル名）。新しく作ったプレイリストは同期する側に入るよう「除外」で持つ。</summary>
        public List<string> SyncExcludedPlaylists { get; set; } = new();

        /// <summary>同期画面で、まだ一度も対象を保存していないか（初回は全部を選んだ状態で表示するため）。</summary>
        public bool SyncSelectionInitialized { get; set; }

        // ───────── iPhone 同期（iTunes 経由） ─────────

        /// <summary>
        /// iPhone 同期で曲を取ってくる音源フォルダ（フルパス）。空なら AppConfig.DefaultITunesSourceFolder。
        /// プレイリストの曲は、このフォルダの中にある同じ曲（MP3 など）に読み替える。
        /// </summary>
        public string ITunesSourceFolder { get; set; } = "";

        /// <summary>ペアリング済みの Android 端末。</summary>
        public List<SyncDevice> SyncDevices { get; set; } = new();

        /// <summary>最後に使った端末の ID。</summary>
        public string LastSyncDeviceId { get; set; } = "";

        /// <summary>この PC を Android 側で見分けるための ID（初回の同期で作る）。</summary>
        public string SyncClientId { get; set; } = "";

        // ウィンドウ型なのでトレイ・起動時の通知・自動起動は使わない
        // （基底の HideTrayIcon / ShowStartupNotification / AutoStart / UseLogonTask は既定値のまま保存されるだけで、使われない）

        /// <summary>
        /// 既定値入りのリストに JSON の値が追記されないよう、コレクションは置き換えで復元する
        /// （共通の既定もリストは置き換えだが、このアプリは並べ替えの設定などの入れ子のオブジェクトも置き換えで読んできたので、従来の指定を保つ）。
        /// </summary>
        private static readonly JsonSerializerSettings LoadSerializerSettings =
            new() { ObjectCreationHandling = ObjectCreationHandling.Replace };

        /// <summary>読み込み。無い・壊れているときは既定値（壊れていれば 1 つ前の保存版 .bak で救済）。</summary>
        public static Settings Load() =>
            LoadFrom<Settings>(serializerSettings: LoadSerializerSettings);
    }
}
