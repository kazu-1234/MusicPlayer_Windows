using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml.Controls;
using MusicPlayer.Models;
using MusicPlayer.Services;

namespace MusicPlayer.Views
{
    /// <summary>
    /// 再生を始めたページ（再生元）の一覧で、再生中の曲の行を選択状態（左の青い線）にする。
    /// <para>
    /// 詳細ページは戻るたびに作り直されて選択が消えるので、一覧を作り終えたとき（Refresh）と曲が変わったときに選び直す。
    /// 再生元かどうかは PlaybackService.SourceKey とページの識別子（PlaybackSources）が同じかで判断し、
    /// 別のページに同じ曲が出ていても、そちらでは選ばない。
    /// </para>
    /// </summary>
    public sealed class NowPlayingSelection
    {
        private readonly ListViewBase _list;
        private readonly Func<string?> _sourceKey;
        private readonly Func<IReadOnlyList<object>> _sourceItems;
        private readonly Func<object, Track?> _toTrack;
        private readonly PlaybackService _playback = App.Runtime.AppState.Playback;

        /// <param name="sourceKey">このページの再生元の識別子（まだ表示するものが決まっていなければ null）。</param>
        /// <param name="sourceItems">再生に渡す一覧と同じ並びの項目（PlaybackService.CurrentSourceIndex の位置がこの並びの位置になる）。</param>
        /// <param name="toTrack">項目 → 曲 の変換（PlaylistEntry など Track 以外の項目に対応）。</param>
        public NowPlayingSelection(Page page, ListViewBase list, Func<string?> sourceKey,
            Func<IReadOnlyList<object>> sourceItems, Func<object, Track?> toTrack)
        {
            _list = list;
            _sourceKey = sourceKey;
            _sourceItems = sourceItems;
            _toTrack = toTrack;

            // 表示している間だけ曲の切り替わりを受ける（ページが回収されるよう、外したら購読を残さない）
            page.Loaded += (_, _) =>
            {
                _playback.CurrentTrackChanged -= Refresh;
                _playback.CurrentTrackChanged += Refresh;
            };
            page.Unloaded += (_, _) => _playback.CurrentTrackChanged -= Refresh;
        }

        /// <summary>再生元がこのページなら、再生中の曲の行を選ぶ（一覧を作り直した直後にも呼ぶ）。</summary>
        public void Refresh()
        {
            string? key = _sourceKey();
            var current = _playback.CurrentTrack;
            // 再生元が別のページなら、ユーザーの選択には触らない
            if (key == null || current == null || !string.Equals(_playback.SourceKey, key, StringComparison.Ordinal))
                return;

            object? target = null;

            // 1) 再生を始めたときの位置の項目（同じ曲が 2 回入っていても、再生中の方の行になる）
            int index = _playback.CurrentSourceIndex;
            var items = _sourceItems();
            if (index >= 0 && index < items.Count && SamePath(_toTrack(items[index]), current))
                target = items[index];

            // 2) 再生後に並べ替え・編集して位置がずれたときは、同じファイルの最初の行
            target ??= _list.Items.FirstOrDefault(item => SamePath(_toTrack(item), current));

            if (target != null && !ReferenceEquals(_list.SelectedItem, target))
                _list.SelectedItem = target;
        }

        private static bool SamePath(Track? a, Track b) =>
            a != null && string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
    }
}
