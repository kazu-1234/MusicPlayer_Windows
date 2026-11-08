using System;
using System.Collections.Generic;
using System.IO;
using MusicPlayer.Models;
using Newtonsoft.Json;

namespace MusicPlayer.Services
{
    /// <summary>1 曲分の読み（並べ替え用）。空の項目は「読みなし」（辞書で作った読みを使う）。</summary>
    public sealed class ReadingOverride
    {
        public string TitleSort { get; set; } = "";
        public string ArtistSort { get; set; } = "";
        public string AlbumSort { get; set; } = "";

        [JsonIgnore]
        public bool IsEmpty => TitleSort.Length == 0 && ArtistSort.Length == 0 && AlbumSort.Length == 0;
    }

    /// <summary>
    /// タグ編集で入れた読みを、曲ファイルではなくアプリのデータ（%AppData%\MusicPlayer\readings.json）として持つ。
    /// タグ編集は CD 取り込みと同じ項目だけをファイルに書くので、読み（TITLESORT など）はファイルに残らない。
    /// 曲のパスをキーにするので、ファイルを移動・改名すると読みは引き継がれない。
    /// 走査（バックグラウンド）と画面の両方から使うので、読み書きはロックで守る。
    /// </summary>
    public static class ReadingOverrides
    {
        private static readonly object Lock = new();

        /// <summary>パス → 読み。最初に使うときにファイルから読み込む。</summary>
        private static Dictionary<string, ReadingOverride>? _map;

        private static string FilePath => Path.Combine(AppConfig.AppDataFolder, AppConfig.ReadingOverridesFileName);

        /// <summary>
        /// 保存してある読みがあれば、曲の読み（TitleSort など）をそれで置き換える。
        /// 一度タグ編集で保存した曲は、ここの値が正（空なら読みなし）。ファイルに残っている古い読みのタグより優先する。
        /// </summary>
        public static void ApplyTo(Track track)
        {
            lock (Lock)
            {
                if (!Map.TryGetValue(track.Path, out var value))
                    return;
                track.TitleSort = value.TitleSort;
                track.ArtistSort = value.ArtistSort;
                track.AlbumSort = value.AlbumSort;
            }
        }

        /// <summary>
        /// 曲ごとの読みをまとめて保存する。3 つとも空の曲は記録から消す（ファイルの読みのタグも保存で消えるので、辞書の読みになる）。
        /// </summary>
        public static void SetMany(IEnumerable<(string Path, ReadingOverride Value)> items)
        {
            lock (Lock)
            {
                var map = Map;
                foreach (var (path, value) in items)
                {
                    if (value.IsEmpty)
                        map.Remove(path);
                    else
                        map[path] = value;
                }
                Save(map);
            }
        }

        private static Dictionary<string, ReadingOverride> Map => _map ??= Load();

        private static Dictionary<string, ReadingOverride> Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var loaded = JsonConvert.DeserializeObject<Dictionary<string, ReadingOverride>>(File.ReadAllText(FilePath));
                    if (loaded != null)
                        return new Dictionary<string, ReadingOverride>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                // 壊れていたら空から始める（並べ替えが辞書の読みに戻るだけで、曲の再生などには影響しない）
                AppRuntime.AppendLifetimeLog($"readings-load-failed {ex.GetType().Name}: {ex.Message}");
            }
            return new Dictionary<string, ReadingOverride>(StringComparer.OrdinalIgnoreCase);
        }

        private static void Save(Dictionary<string, ReadingOverride> map)
        {
            Directory.CreateDirectory(AppConfig.AppDataFolder);
            // 一時ファイルに書いてから入れ替える（書き込み途中で落ちても、前の内容を壊さない）
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(map, Formatting.Indented));
            File.Move(tmp, FilePath, overwrite: true);
        }
    }
}
