using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using MusicPlayer.Views;
using Windows.System;
using WinUiShared;

namespace MusicPlayer
{
    /// <summary>
    /// メインウィンドウ。テーマ・タイトルバー・最小サイズ・窓の位置の保存と復元・アイコン・閉じる処理は共通部の
    /// MainWindowShell が行う。ページ移動とナビの選択は、プレイリスト・編集の子項目や切り替えのアニメーションが
    /// あるのでこのファイルで行う（Shell は起動時の最初のページ表示だけに使う）。
    /// </summary>
    public sealed partial class MainWindow : Window, IAppMainWindow
    {
        // 保存値が無いときの窓の大きさ（物理ピクセル）と最小サイズ（DIP）
        private const int DefaultClientWidth = 1200;
        private const int DefaultClientHeight = 760;
        private const double MinimumWindowWidth = 900;
        private const double MinimumWindowHeight = 600;

        /// <summary>Nav のタグ → ページの型。</summary>
        private static readonly Dictionary<string, Type> PageTypes = new()
        {
            ["NowPlaying"] = typeof(NowPlayingPage),
            ["Library"] = typeof(LibraryPage),
            ["TagEditor"] = typeof(TagEditorPage),
            ["CdRip"] = typeof(CdRipPage),
            ["Convert"] = typeof(ConvertPage),
            ["Sync"] = typeof(SyncPage),
            ["Info"] = typeof(InfoPage),
            ["Settings"] = typeof(SettingsPage)
        };

        /// <summary>詳細ページは親の Nav 項目を選択状態にする（アルバム詳細 → 音楽ライブラリ など）。</summary>
        private static readonly Dictionary<Type, string> DetailPageParents = new()
        {
            [typeof(AlbumDetailPage)] = "Library",
            [typeof(ArtistDetailPage)] = "Library"
        };

        /// <summary>起動直後はライブラリを表示する（再生中の曲がまだ無いため）。</summary>
        private const string DefaultPageTag = "Library";

        private readonly AppRuntime _runtime;
        private readonly MainWindowShell _shell;

        public MainWindow(AppRuntime runtime)
        {
            _runtime = runtime;

            InitializeComponent();

            _shell = new MainWindowShell(this, new MainWindowShellOptions
            {
                RootElement = RootGrid,
                TitleBar = AppTitleBar,
                NavView = NavView,
                ContentFrame = ContentFrame,
                PlacementSettings = runtime.Settings,
                DefaultWidth = DefaultClientWidth,
                DefaultHeight = DefaultClientHeight,
                MinimumWidth = MinimumWindowWidth,
                MinimumHeight = MinimumWindowHeight,
                DefaultPageTag = DefaultPageTag,
                ResolvePageType = ResolvePageType,
                OnBeforeClose = OnBeforeClose
            });

            ContentFrame.Navigated += ContentFrame_Navigated;
            // 再生バーのアーティスト名・アルバム名を押したら、そのページへ
            PlayerBar.ArtistRequested += track => Views.LibraryNavigation.GoToArtist(ContentFrame, track);
            PlayerBar.AlbumRequested += track => Views.LibraryNavigation.GoToAlbum(ContentFrame, track);

            SetUpBackForwardInput();
            SetUpTaskbarButtons();
            SetUpPlaylistNavDrop();
            SetUpNavGroupPressedLook();

            // サイドバーのプレイリスト一覧は、作成・名前変更・削除・保存のたびに作り直す
            _runtime.AppState.Playlists.Changed += Playlists_Changed;
            // 「編集」は子項目が XAML で決まっているので、ここで前回の開閉に戻す（「プレイリスト」は一覧の読み込み後に戻す）
            NavItemEdit.IsExpanded = _runtime.Settings.NavEditExpanded;
            RefreshPlaylistNav();
        }

        // ───────── サイドバーの開閉する見出しの見た目 ─────────

        /// <summary>
        /// 「プレイリスト」「編集」の見出しは、押している間も見た目を変えない（押すたびに一瞬暗くなって点滅して見えたため）。
        /// 色は Controls\NavGroupHeaderResources.xaml。見出しの色は中の子項目にも引き継がれるので、
        /// 子項目には標準の色（Controls\NavChildItemResources.xaml）を付け直す。各プレイリストの子項目は作るときに付ける（RefreshPlaylistNav）。
        /// テンプレートが色を読む前（表示される前）に付けておく必要があるので、コンストラクターから呼ぶ。
        /// （辞書は項目ごとに読み込む。1 つの辞書を複数の項目で共有できるかは確かめていないため）
        /// </summary>
        private void SetUpNavGroupPressedLook()
        {
            foreach (var group in new[] { NavItemPlaylists, NavItemEdit })
                group.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(NavGroupHeaderResourcesUri) });
            foreach (var child in NavItemEdit.MenuItems.OfType<NavigationViewItem>())
                UseStandardPressedLook(child);
        }

        private const string NavGroupHeaderResourcesUri = "ms-appx:///Controls/NavGroupHeaderResources.xaml";
        private const string NavChildItemResourcesUri = "ms-appx:///Controls/NavChildItemResources.xaml";

        /// <summary>見出しの中の子項目に、押している間の標準の見た目を付け直す。</summary>
        private static void UseStandardPressedLook(NavigationViewItem child) =>
            child.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(NavChildItemResourcesUri) });

        // ───────── サイドバーの開閉の保存 ─────────

        private void NavView_Expanding(NavigationView sender, NavigationViewItemExpandingEventArgs args) =>
            SaveNavExpanded(args.ExpandingItemContainer, true);

        private void NavView_Collapsed(NavigationView sender, NavigationViewItemCollapsedEventArgs args) =>
            SaveNavExpanded(args.CollapsedItemContainer, false);

        /// <summary>
        /// 「プレイリスト」「編集」が開閉されたら、その状態を覚える（次の起動で同じ開閉にするため）。
        /// ファイルへの保存は終了時（AppRuntime の終了処理）にまとめて行う。設定ファイルは前回のキュー（数百曲のパス）も含んで大きく、
        /// 開閉のたびに UI スレッドで書き出すと、開閉のアニメーションが一瞬止まる原因になるため。
        /// </summary>
        private void SaveNavExpanded(NavigationViewItemBase? item, bool expanded)
        {
            var settings = _runtime.Settings;
            if (ReferenceEquals(item, NavItemPlaylists))
            {
                if (settings.NavPlaylistsExpanded == expanded)
                    return;
                settings.NavPlaylistsExpanded = expanded;
            }
            else if (ReferenceEquals(item, NavItemEdit))
            {
                if (settings.NavEditExpanded == expanded)
                    return;
                settings.NavEditExpanded = expanded;
            }
        }

        // ───────── タスクバーのプレビューのボタン（前へ／再生・一時停止／次へ） ─────────

        private Native.TaskbarThumbButtons? _thumbButtons;

        private void SetUpTaskbarButtons()
        {
            try
            {
                var playback = _runtime.AppState.Playback;
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                _thumbButtons = new Native.TaskbarThumbButtons(hwnd, button =>
                {
                    // ボタンはウィンドウのメッセージ処理（UI スレッド）から呼ばれるので、そのまま再生を操作してよい
                    switch (button)
                    {
                        case Native.TaskbarThumbButtons.Button.Previous: playback.Previous(); break;
                        case Native.TaskbarThumbButtons.Button.PlayPause: playback.PlayPause(); break;
                        case Native.TaskbarThumbButtons.Button.Next: playback.Next(); break;
                    }
                }, Strings.Get("Player_Previous"), Strings.Get("Thumb_Play"), Strings.Get("Thumb_Pause"), Strings.Get("Player_Next"));

                playback.PlaybackStateChanged += UpdateTaskbarButtons;
                playback.QueueChanged += UpdateTaskbarButtons;
                UpdateTaskbarButtons();
            }
            catch (Exception ex)
            {
                // ボタンが出せなくてもアプリ本体の動作には影響させない
                AppRuntime.AppendLifetimeLog($"thumbbar-setup-failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>再生中なら「一時停止」、止まっていれば「再生」のアイコンにする。キューが空なら押せなくする。</summary>
        private void UpdateTaskbarButtons()
        {
            var playback = _runtime.AppState.Playback;
            _thumbButtons?.Update(playback.IsPlaying, playback.HasQueue);
        }

        private void TearDownTaskbarButtons()
        {
            var playback = _runtime.AppState.Playback;
            playback.PlaybackStateChanged -= UpdateTaskbarButtons;
            playback.QueueChanged -= UpdateTaskbarButtons;
            _thumbButtons?.Dispose();
            _thumbButtons = null;
        }

        // ───────── サイドバーのプレイリスト ─────────

        /// <summary>子項目の Tag の接頭辞。後ろにプレイリストのファイルパスが付く。</summary>
        private const string PlaylistTagPrefix = "Playlist:";

        /// <summary>Changed は保存処理の続きなどから呼ばれるので、UI スレッドに乗せ直してから作り直す。</summary>
        private void Playlists_Changed() => DispatcherQueue.TryEnqueue(RefreshPlaylistNav);

        private void RefreshPlaylistNav() => SafeAsync.Run(async () =>
        {
            // 読み込んでいる間にドラッグで並べ替えられたら、古い並びで作り直さない（作り直すと点滅して並びが一瞬戻るため）。
            // 並べ替えの保存で来る Changed が、新しい並びで読み直してくれる
            int moveVersion = _playlistNavMoveVersion;
            var list = await _runtime.AppState.Playlists.ListAsync();
            if (moveVersion != _playlistNavMoveVersion)
                return;
            // 自動保存のたびに Changed が来るが、名前・ファイルが同じなら作り直さない（選択が一瞬外れるのを防ぐ）
            if (list.Count == _playlistNavItems.Count
                && list.Select(x => PlaylistTagPrefix + x.Path).SequenceEqual(_playlistNavItems.Select(x => x.Tag as string)))
                return;
            // 子項目は MenuItemsSource（ObservableCollection）経由で入れる。
            // 展開済みの項目の MenuItems を後から直接書き換えても、NavigationView が表示を作り直さないため
            if (NavItemPlaylists.MenuItemsSource == null)
                NavItemPlaylists.MenuItemsSource = _playlistNavItems;
            _playlistNavItems.Clear();
            foreach (var info in list)
            {
                var navItem = new NavigationViewItem
                {
                    Content = info.Name,
                    Tag = PlaylistTagPrefix + info.Path,
                    Icon = new FontIcon { Glyph = "" }
                };
                navItem.RightTapped += PlaylistNavItem_RightTapped;
                UseStandardPressedLook(navItem); // 見出し「プレイリスト」の押したときの色を引き継がないように
                // ドラッグで並べ替えられるようにする（ドラッグ中はほかの項目がよけて入る場所を空け、離すとそこに入る）。
                // サイドバーの項目は押した時点でポインターを中の部品が捕まえるため、CanDrag だけではドラッグが始まらない。
                // そこで、処理済みの押下・移動も受け取り（handledEventsToo = true）、一定距離動いたらコードからドラッグを始める。
                // 落とす側（DragOver / Drop）は項目ごとには受けず、サイドバー全体で受ける（SetUpPlaylistNavDrop）
                navItem.AllowDrop = true;
                navItem.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PlaylistNavItem_PointerPressed), true);
                navItem.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(PlaylistNavItem_PointerMoved), true);
                navItem.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => _pressedPlaylistNavItem = null), true);
                navItem.DragStarting += PlaylistNavItem_DragStarting;
                navItem.DropCompleted += PlaylistNavItem_DropCompleted;
                _playlistNavItems.Add(navItem);
            }

            // 前回開いていたなら、最初の読み込み後に開く（閉じていたなら閉じたまま）。
            // 子項目が無いうちから開いた状態にしておくと、後から入れた子項目が表示されない（NavigationView の作り直しが起きない）ため
            if (!_playlistNavExpandedOnce && _playlistNavItems.Count > 0)
            {
                _playlistNavExpandedOnce = true;
                if (_runtime.Settings.NavPlaylistsExpanded)
                    NavItemPlaylists.IsExpanded = true;
            }

            // 作り直すと選択が外れるので、表示中のプレイリストを選び直す
            if (ContentFrame.Content is PlaylistDetailPage && _currentPlaylistPath != null)
                UpdateNavSelection(PlaylistTagPrefix + _currentPlaylistPath);
        }, null, "playlist-nav");

        /// <summary>サイドバーの「プレイリスト」の子項目（各プレイリスト）。</summary>
        private readonly System.Collections.ObjectModel.ObservableCollection<NavigationViewItem> _playlistNavItems = new();

        /// <summary>起動後の最初の読み込みで「プレイリスト」の開閉を復元したか（以後はユーザーの開閉を尊重する）。</summary>
        private bool _playlistNavExpandedOnce;

        // ───────── サイドバーのプレイリストのドラッグ並べ替え ─────────

        /// <summary>ドラッグ中のプレイリストの項目（このアプリの中で始めたドラッグだけ受け付けるため）。</summary>
        private NavigationViewItem? _draggingPlaylistNavItem;

        /// <summary>ドラッグで並べ替えた回数。読み込み中に並べ替えが起きたかを RefreshPlaylistNav が見分けるために使う。</summary>
        private int _playlistNavMoveVersion;

        /// <summary>左ボタンで押したプレイリストの項目と、押した位置（ウィンドウ内の座標）。動いた距離でドラッグを始めるかを決める。</summary>
        private NavigationViewItem? _pressedPlaylistNavItem;
        private Windows.Foundation.Point _playlistNavPressPoint;

        /// <summary>左ボタンで押したときだけ、押した項目と位置を覚える（右ボタンは右クリックメニューに任せる）。</summary>
        private void PlaylistNavItem_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(null);
            _pressedPlaylistNavItem = point.Properties.IsLeftButtonPressed ? sender as NavigationViewItem : null;
            _playlistNavPressPoint = point.Position;
        }

        /// <summary>押したまま AppConfig.PlaylistNavDragThreshold 以上動いたら、その項目のドラッグを始める（クリックとの区別）。</summary>
        private void PlaylistNavItem_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_pressedPlaylistNavItem == null || !ReferenceEquals(sender, _pressedPlaylistNavItem))
                return;
            var point = e.GetCurrentPoint(null);
            if (!point.Properties.IsLeftButtonPressed)
            {
                _pressedPlaylistNavItem = null;
                return;
            }
            double dx = point.Position.X - _playlistNavPressPoint.X, dy = point.Position.Y - _playlistNavPressPoint.Y;
            if (Math.Sqrt(dx * dx + dy * dy) < AppConfig.PlaylistNavDragThreshold)
                return;

            var item = _pressedPlaylistNavItem;
            _pressedPlaylistNavItem = null;
            // StartDragAsync は DragStarting を起こしてからドラッグを始める（終わるまで待たない）
            _ = item.StartDragAsync(e.GetCurrentPoint(item));
        }

        // ドラッグ中の様子（再生キューの並べ替えと同じ見せ方）:
        // ドラッグした項目そのものをポインターに合わせて縦に動かし、ポインターの下の「入る場所」を空けるように、ほかの項目を上下へずらす。
        // OS が描くドラッグの絵は透明にする（その絵は離した瞬間に消え、落とした処理が届くまでの 1 コマほど入る場所が空いて見えたため。
        // 項目そのものを動かしておけば、離した時点で項目はもう画面にあり、空きが出ない）。
        // ずらすのは描画の位置（Translation）だけで、並び（MenuItemsSource）は離すまで変えない。

        /// <summary>つかんだ位置（ドラッグした項目の上端からポインターまでの Y）。項目をポインターに付いて動かすときに使う。</summary>
        private double _dragGrabY;

        /// <summary>ドラッグを始めたときの各項目の上端の位置（NavView の左上からの Y）。入る場所の計算と、ずらす量に使う。</summary>
        private List<double> _dragSlotY = new();

        /// <summary>項目 1 つ分の高さ（隣の項目との上端の差）。</summary>
        private double _dragPitch;

        /// <summary>ドラッグした項目の元の位置と、今のポインターで入る位置（並びの番号）。</summary>
        private int _dragFrom, _dragTo;

        /// <summary>このアプリの中で落とされたか（落とされずに終わったら、ずらした項目を元へ戻す）。</summary>
        private bool _dragDropped;

        private void PlaylistNavItem_DragStarting(UIElement sender, DragStartingEventArgs args)
        {
            if (sender is not NavigationViewItem item)
                return;
            // ほかのアプリに落とされても何も起きないよう、中身は名前の文字だけにする
            args.Data.SetText(item.Content as string ?? "");
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
            // OS のドラッグの絵は透明な 1×1 の画像にする（項目そのものを動かして見せるため。新しく作った画像は全部 0 = 透明）
            args.DragUI.SetContentFromSoftwareBitmap(new Windows.Graphics.Imaging.SoftwareBitmap(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, 1, 1, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied));
            _dragGrabY = args.GetPosition(item).Y;

            // 今の配置での各項目の位置を覚える。
            // プレイリストが多いと、画面の外の項目はまだ作られていない（大きさ 0 で位置を測れない）。
            // 項目の高さはどれも同じなので、測れた項目の位置と間隔から推定して埋める
            var measured = _playlistNavItems
                .Select(x => x.IsLoaded && x.ActualHeight > 0
                    ? x.TransformToVisual(NavView).TransformPoint(new Windows.Foundation.Point(0, 0)).Y
                    : double.NaN)
                .ToList();
            int anchor = _playlistNavItems.IndexOf(item); // ドラッグした項目は画面に出ているので必ず測れている
            if (anchor < 0 || double.IsNaN(measured[anchor]))
            {
                args.Cancel = true; // 位置の基準が無いときはドラッグ自体を始めない
                return;
            }
            _dragPitch = item.ActualHeight;
            for (int i = 0; i + 1 < measured.Count; i++)
            {
                // 隣り合う 2 つが測れていれば、その差が本当の間隔（項目の間のすき間も含む）
                if (!double.IsNaN(measured[i]) && !double.IsNaN(measured[i + 1]))
                {
                    _dragPitch = measured[i + 1] - measured[i];
                    break;
                }
            }
            _dragSlotY = measured
                .Select((y, i) => double.IsNaN(y) ? measured[anchor] + (i - anchor) * _dragPitch : y)
                .ToList();
            _dragFrom = _dragTo = anchor;
            // 動かす項目がほかの項目の下に隠れないよう、手前に描く（戻すのは Drop か RestorePlaylistNavDragPreview）
            Canvas.SetZIndex(item, 1);
            _dragDropped = false;
            _draggingPlaylistNavItem = item;
        }

        /// <summary>
        /// サイドバー全体（NavView）でドラッグの通過と落下を受ける。
        /// 各項目に DragOver / Drop を付けても、項目の中の部品が先に処理してしまい届かなかった（並び順が保存されなかった）ため、
        /// 処理済みのイベントも受け取り（handledEventsToo = true）、ポインターの位置から入る場所を自分で計算する。
        /// </summary>
        private void SetUpPlaylistNavDrop()
        {
            NavView.AllowDrop = true;
            NavView.AddHandler(UIElement.DragOverEvent, new DragEventHandler(PlaylistNav_DragOver), true);
            NavView.AddHandler(UIElement.DropEvent, new DragEventHandler(PlaylistNav_Drop), true);
            NavView.AddHandler(UIElement.DragLeaveEvent, new DragEventHandler(PlaylistNav_DragLeave), true);
        }

        /// <summary>
        /// ポインターの下の「入る場所」（並びの番号）。プレイリストの項目が並ぶ範囲の外なら -1。
        /// 項目はドラッグ中にずれて描かれているので、項目の当たり判定ではなく、始めたときの位置（_dragSlotY）から計算する。
        /// </summary>
        private int PlaylistNavSlotAt(DragEventArgs e)
        {
            if (_playlistNavItems.Count == 0 || _dragSlotY.Count != _playlistNavItems.Count || _dragPitch <= 0)
                return -1;
            var first = _playlistNavItems[0];
            double x = e.GetPosition(first).X;
            if (x < 0 || x >= first.ActualWidth)
                return -1;
            int slot = (int)Math.Floor((e.GetPosition(NavView).Y - _dragSlotY[0]) / _dragPitch);
            return slot >= 0 && slot < _playlistNavItems.Count ? slot : -1;
        }

        /// <summary>入る場所が _dragTo のときの見た目にする: ドラッグした項目を抜いて _dragTo に入れた並びの位置へ、ほかの項目をずらす。</summary>
        private void ApplyPlaylistNavDragPreview()
        {
            // ドラッグ中に一覧が作り直されて件数が変わったら、始めたときの位置が使えないので何もしない
            if (_dragSlotY.Count != _playlistNavItems.Count)
                return;
            for (int i = 0; i < _playlistNavItems.Count; i++)
            {
                if (i == _dragFrom)
                    continue;
                int rest = i < _dragFrom ? i : i - 1;          // ドラッグした項目を抜いた並びでの番号
                int placed = rest < _dragTo ? rest : rest + 1;  // _dragTo に入れた後の番号
                SetPlaylistNavShift(_playlistNavItems[i], _dragSlotY[placed] - _dragSlotY[i], animate: true);
            }
        }

        /// <summary>落とされずに終わったとき: ドラッグした項目もほかの項目も、元の位置へなめらかに戻す。</summary>
        private void RestorePlaylistNavDragPreview(NavigationViewItem dragged)
        {
            foreach (var item in _playlistNavItems)
                SetPlaylistNavShift(item, 0, animate: true);
            Canvas.SetZIndex(dragged, 0);
        }

        /// <summary>
        /// 項目を縦に y だけずらして描く（レイアウトは変えない）。animate のときは今の位置からなめらかに動かし、
        /// そうでなければその場で決める。描画側（Composition）の Translation を使う
        /// （NavigationView が項目の Visual を使っているため、XAML の Translation / TranslationTransition は使えない）。
        /// </summary>
        private static void SetPlaylistNavShift(UIElement item, double y, bool animate)
        {
            // Translation を使うには、要素ごとに一度だけ有効にしておく必要がある
            ElementCompositionPreview.SetIsTranslationEnabled(item, true);
            var visual = ElementCompositionPreview.GetElementVisual(item);
            var value = new System.Numerics.Vector3(0, (float)y, 0);
            if (!animate)
            {
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", value);
                return;
            }
            var compositor = visual.Compositor;
            // 再生キューの行の移動と同じ「ゆっくり止まる」曲線
            var easing = compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.1f, 0.9f), new System.Numerics.Vector2(0.2f, 1f));
            var move = compositor.CreateVector3KeyFrameAnimation();
            // 動いている途中で目標が変わっても、その時点の位置から続けて動く
            move.InsertExpressionKeyFrame(0f, "this.StartingValue");
            move.InsertKeyFrame(1f, value, easing);
            move.Duration = TimeSpan.FromMilliseconds(AppConfig.PlaylistNavMoveAnimationMs);
            visual.StartAnimation("Translation", move);
        }

        /// <summary>ドラッグしたまま窓（NavView）の外へ出たら、元の並びの見た目に戻す（再生キューの一覧と同じふるまい）。</summary>
        private void PlaylistNav_DragLeave(object sender, DragEventArgs e)
        {
            if (_draggingPlaylistNavItem is not { } dragged)
                return;
            // DragLeave は項目から項目へ動いただけでも中の項目から伝わってくるので、本当に NavView の外へ出たときだけ戻す
            // （NavView の中でプレイリストの範囲の外へ出たときは、DragOver が元の並びに戻す）
            var p = e.GetPosition(NavView);
            if (p.X >= 0 && p.Y >= 0 && p.X < NavView.ActualWidth && p.Y < NavView.ActualHeight)
                return;
            // 窓の外では項目を付いて動かせない（DragOver が来ない）ので、ドラッグした項目も元の位置へ戻しておく
            _dragTo = _dragFrom;
            ApplyPlaylistNavDragPreview();
            SetPlaylistNavShift(dragged, 0, animate: true);
        }

        private void PlaylistNav_DragOver(object sender, DragEventArgs e)
        {
            // サイドバーのプレイリスト同士のドラッグだけ受ける（ファイルなど外からのドロップは受けない）
            if (_draggingPlaylistNavItem is not { } dragged)
                return;
            // ドラッグした項目そのものを、つかんだ位置がポインターに来るよう縦に動かす（横は動かさない）
            if (_dragFrom >= 0 && _dragFrom < _dragSlotY.Count)
            {
                SetPlaylistNavShift(dragged, e.GetPosition(NavView).Y - _dragGrabY - _dragSlotY[_dragFrom], animate: false);
            }

            int slot = PlaylistNavSlotAt(e);
            // 並ぶ範囲の外では元の並びに戻して見せ、そこで離しても何もしない
            int to = slot < 0 ? _dragFrom : slot;
            if (to != _dragTo)
            {
                _dragTo = to;
                ApplyPlaylistNavDragPreview();
            }
            e.AcceptedOperation = slot >= 0
                ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move
                : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
            e.Handled = true;
        }

        /// <summary>
        /// 離したら、空けておいた場所へ項目を移して並び順を設定に保存する。
        /// 一覧は作り直さず（作り直すと全項目が一瞬消えて点滅するため）、項目の部品も動かさずに、表示名と Tag だけを新しい並びに入れ替える。
        /// 入れ替えた後の中身は、ずらして見せていた位置と同じ所に来るので、ずらした分を 0 に戻しても見た目は動かない。
        /// 保存後の PlaylistService.Changed → RefreshPlaylistNav は、並びが同じなので何もしない。
        /// </summary>
        private void PlaylistNav_Drop(object sender, DragEventArgs e)
        {
            if (_draggingPlaylistNavItem is not { } dragged)
                return;
            _draggingPlaylistNavItem = null;
            _dragDropped = true;
            e.Handled = true;

            int slot = PlaylistNavSlotAt(e);
            int to = slot < 0 ? _dragFrom : slot;
            // 元の場所に戻しただけのとき、またはドラッグ中に一覧が作り直されて項目の位置が変わったときは、移さずに元へ戻す
            if (to == _dragFrom || _playlistNavItems.IndexOf(dragged) != _dragFrom)
            {
                RestorePlaylistNavDragPreview(dragged);
                return;
            }

            // 入れ替えで選択の目印が別の項目に残らないよう、選んでいたプレイリストを Tag で覚えておいて選び直す
            string? selectedTag = (NavView.SelectedItem as NavigationViewItem)?.Tag as string;

            // 項目の部品（NavigationViewItem）そのものは移さず、各項目の表示名と Tag だけを新しい並びに入れ替える。
            // 以前は _playlistNavItems.Move で部品を移していたが、NavigationView の中の ItemsRepeater は部品そのものを
            // 項目として持つ一覧の移動に弱く、並べ替えのあとに「編集」を開閉するなどで配置し直すと、一部のプレイリストが消えた。
            // 部品の並びが変わらなければ配置も変わらないので、配置の自動アニメーション（ImplicitAnimations）も働かない
            _playlistNavMoveVersion++;
            var contents = _playlistNavItems.Select(x => (x.Content, x.Tag)).ToList();
            var moving = contents[_dragFrom];
            contents.RemoveAt(_dragFrom);
            contents.Insert(to, moving);
            for (int i = 0; i < _playlistNavItems.Count; i++)
            {
                _playlistNavItems[i].Content = contents[i].Content;
                _playlistNavItems[i].Tag = contents[i].Tag;
            }

            // どの項目も、ずらして見せていた位置にちょうど新しい中身が入ったので、ずらした分をその場で消す（見た目は動かない）
            foreach (var item in _playlistNavItems)
            {
                SetPlaylistNavShift(item, 0, animate: false);
                Canvas.SetZIndex(item, 0);
            }
            // ドラッグした中身は to 番目の項目に入った。離した位置（ポインターに付いていた位置）から、そこへなめらかに収める:
            // その項目の位置から見た今の位置の差をその場で入れ、そこから 0 へ動かす（ほかの項目の下に隠れないよう手前に描く）
            var landed = _playlistNavItems[to];
            double releasedTop = e.GetPosition(NavView).Y - _dragGrabY;
            Canvas.SetZIndex(landed, 1);
            SetPlaylistNavShift(landed, releasedTop - _dragSlotY[to], animate: false);
            SetPlaylistNavShift(landed, 0, animate: true);

            // 選択の目印を、選んでいたプレイリストの中身が入った項目へ移す（選んでいなかった・ほかのページなら何もしない）
            if (selectedTag != null && selectedTag.StartsWith(PlaylistTagPrefix, StringComparison.Ordinal)
                && _playlistNavItems.FirstOrDefault(x => x.Tag as string == selectedTag) is { } reselect
                && !ReferenceEquals(NavView.SelectedItem, reselect))
                NavView.SelectedItem = reselect;

            var paths = _playlistNavItems.Select(x => (x.Tag as string ?? "").Substring(PlaylistTagPrefix.Length)).ToList();
            _runtime.AppState.Playlists.SaveOrder(paths);
        }

        /// <summary>ドラッグの終わり（ドラッグを始めた項目に来る）。落とされずに終わった（範囲外・Esc・ほかのアプリ）ときは元に戻す。</summary>
        private void PlaylistNavItem_DropCompleted(UIElement sender, DropCompletedEventArgs args)
        {
            if (!_dragDropped && _draggingPlaylistNavItem is { } dragged)
                RestorePlaylistNavDragPreview(dragged);
            _draggingPlaylistNavItem = null;
        }

        /// <summary>今表示しているプレイリスト詳細のパス（同じプレイリストへの再遷移を省くため）。</summary>
        private string? _currentPlaylistPath;

        // ───────── 戻る／進む（マウスのサイドボタン・Alt+←→） ─────────

        private void SetUpBackForwardInput()
        {
            // マウスの戻る（XButton1）／進む（XButton2）。一覧などが PointerPressed を処理済みにしても受け取れるよう
            // handledEventsToo = true で登録する
            RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RootGrid_PointerPressed), true);

            // キーボード: Alt+← / Alt+→、およびキーボードの「戻る」キー
            AddAccelerator(VirtualKey.Left, VirtualKeyModifiers.Menu, GoBack);
            AddAccelerator(VirtualKey.Right, VirtualKeyModifiers.Menu, GoForward);
            AddAccelerator(VirtualKey.GoBack, VirtualKeyModifiers.None, GoBack);
            AddAccelerator(VirtualKey.GoForward, VirtualKeyModifiers.None, GoForward);
            // ショートカットのツールチップ表示は不要
            RootGrid.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

            void AddAccelerator(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
            {
                var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
                accelerator.Invoked += (_, args) =>
                {
                    action();
                    args.Handled = true;
                };
                RootGrid.KeyboardAccelerators.Add(accelerator);
            }
        }

        private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(RootGrid).Properties;
            if (props.IsXButton1Pressed)
            {
                GoBack();
                e.Handled = true;
            }
            else if (props.IsXButton2Pressed)
            {
                GoForward();
                e.Handled = true;
            }
        }

        private void GoBack()
        {
            if (ContentFrame.CanGoBack)
                ContentFrame.GoBack();
        }

        private void GoForward()
        {
            if (ContentFrame.CanGoForward)
                ContentFrame.GoForward();
        }

        /// <summary>
        /// 最初のページを表示 → 窓の位置とサイズを復元 → 前面に出す（順序は Shell が守る）。
        /// Shell のナビ選択は最上位の項目しか見ないので、子項目のページでも正しく選ばれるよう選び直す。
        /// </summary>
        public void PrepareAndActivate(string? initialPageTag = null)
        {
            // 起動時（ページの指定が無いとき）は、前回閉じる前に開いていた音楽のページから始める
            string? restorePage = initialPageTag == null && !_lastPageRestored ? _runtime.Settings.LastMusicPage : null;
            // 最初のページを出すと、その時点でライブラリが「最後のページ」として記録されるので、対象は先に読んでおく
            string restoreParam = _runtime.Settings.LastMusicPageParam;
            _lastPageRestored = true;
            if (restorePage == "NowPlaying")
                initialPageTag = "NowPlaying";

            _shell.PrepareAndActivate(initialPageTag);
            UpdateNavSelection(_shell.CurrentPageTag);

            if (restorePage is "Playlist" or "Album" or "Artist")
                SafeAsync.Run(() => RestoreDetailPageAsync(restorePage, restoreParam), null, "restore-last-page");
        }

        // ───────── 前回の音楽ページ ─────────

        /// <summary>前回のページの復元を済ませたか（ウィンドウを作り直したときに、もう一度戻さないため）。</summary>
        private static bool _lastPageRestored;

        /// <summary>
        /// 前回のプレイリスト・アルバム・アーティストのページを開き直す。最初のページ（ライブラリ）の上に積むので、
        /// 「戻る」でライブラリへ戻れる。アルバム・アーティストはライブラリのキャッシュを読んでから探す。
        /// 見つからない（消えた・名前が変わった）ときや、その間にユーザーが別のページへ移っていたら何もしない。
        /// </summary>
        private async System.Threading.Tasks.Task RestoreDetailPageAsync(string page, string param)
        {
            if (param.Length == 0)
                return;

            object? target = null;
            Type? pageType = null;
            if (page == "Playlist")
            {
                if (File.Exists(param))
                    (target, pageType) = (param, typeof(PlaylistDetailPage));
            }
            else
            {
                await _runtime.LibraryCacheLoaded;
                var library = _runtime.AppState.Library;
                if (page == "Album" && library.Albums.FirstOrDefault(a => a.Key == param) is { } album)
                    (target, pageType) = (album, typeof(AlbumDetailPage));
                else if (page == "Artist" && library.FindArtist(param) is { } artist)
                    (target, pageType) = (artist, typeof(ArtistDetailPage));
            }

            // 最初のページのまま（ユーザーがまだ移動していない）ときだけ開く
            if (target == null || pageType == null || ContentFrame.CanGoBack || ContentFrame.Content is not (LibraryPage or NowPlayingPage))
                return;
            ContentFrame.Navigate(pageType, target, new SuppressNavigationTransitionInfo());
        }

        /// <summary>音楽のページへ移ったら、次の起動で開き直せるよう覚える（設定・CD 取り込みなどでは上書きしない）。</summary>
        private void RememberMusicPage(NavigationEventArgs e)
        {
            (string Page, string Param)? record = e.SourcePageType switch
            {
                Type t when t == typeof(LibraryPage) => ("Library", ""),
                Type t when t == typeof(NowPlayingPage) => ("NowPlaying", ""),
                Type t when t == typeof(PlaylistDetailPage) && e.Parameter is string path => ("Playlist", path),
                Type t when t == typeof(AlbumDetailPage) && e.Parameter is Models.Album album => ("Album", album.Key),
                Type t when t == typeof(ArtistDetailPage) && e.Parameter is Models.Artist artist => ("Artist", artist.Name),
                _ => null
            };
            if (record is not { } r)
                return;
            // 保存は終了時（AppRuntime.OnExitCore）にまとめて行う（ページを移るたびにファイルを書かない）
            _runtime.Settings.LastMusicPage = r.Page;
            _runtime.Settings.LastMusicPageParam = r.Param;
        }

        public void NavigateToPageTag(string tag) => NavigateToPage(tag, force: false, suppressTransition: true);

        public void SaveWindowBoundsFromRuntime() => _shell.SaveWindowBounds();

        /// <summary>Nav のタグ → ページの型（知らないタグはライブラリ）。</summary>
        private static Type ResolvePageType(string tag) =>
            PageTypes.TryGetValue(tag, out Type? pageType) ? pageType : typeof(LibraryPage);

        /// <summary>閉じる直前（位置保存のあと）の後始末: プレイリスト一覧の購読とタスクバーのボタンを外す。</summary>
        private void OnBeforeClose()
        {
            // ライブラリを表示したまま閉じたら、一番上に見えている見出しを覚える（次の起動で同じ位置から）
            (ContentFrame.Content as LibraryPage)?.SaveScrollHeader();
            _runtime.AppState.Playlists.Changed -= Playlists_Changed;
            TearDownTaskbarButtons();
        }

        private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            // 「プレイリスト」「編集」自体はページを持たない。押したら子項目の開閉だけを切り替える
            if (ReferenceEquals(args.InvokedItemContainer, NavItemPlaylists) || ReferenceEquals(args.InvokedItemContainer, NavItemEdit))
            {
                // NavigationView は ItemInvoked を出した後に、子を持つ項目の開閉を自分でも反転することがある（しないこともある）。
                // 以前は「押した時点の逆」を後から必ず設定していたが、既定の反転と順番が入れ替わると
                // 開く→閉じるが続けて起きて、一瞬消えて元に戻る（開閉できない・点滅する）ことがあった。
                // そこで既定の処理がすべて終わった後（優先度 Low）に状態を確かめ、まだ変わっていないときだけ自分で反転する。
                // これで二重に反転することはなく、1 回押す = 1 回開閉 になる
                var group = (NavigationViewItem)args.InvokedItemContainer;
                bool before = group.IsExpanded;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (group.IsExpanded == before)
                        group.IsExpanded = !before;
                });
                return;
            }

            if (args.InvokedItemContainer is not NavigationViewItem item || item.Tag is not string tag)
                return;

            // サイドバーの子項目（各プレイリスト）→ そのプレイリストの詳細を開く
            if (tag.StartsWith(PlaylistTagPrefix, StringComparison.Ordinal))
            {
                string path = tag[PlaylistTagPrefix.Length..];
                // 設定・ライブラリなどと同じ切り替えアニメーションにそろえる（以前はプレイリストだけアニメーションなしだった）
                if (!IsShowingPlaylist(path))
                    ContentFrame.Navigate(typeof(PlaylistDetailPage), path, new EntranceNavigationTransitionInfo());
                return;
            }

            NavigateToPage(tag);
        }

        /// <summary>タイトルバー左端の戻るボタン（WMP と同じ位置）。</summary>
        private void AppTitleBar_BackRequested(TitleBar sender, object args) => GoBack();

        private void PlayerBar_NowPlayingRequested(object? sender, EventArgs e) => NavigateToPage("NowPlaying");

        private void NavigateToPage(string tag, bool force = false, bool suppressTransition = false)
        {
            Type pageType = ResolvePageType(tag);

            if (force || ContentFrame.CurrentSourcePageType != pageType)
            {
                if (suppressTransition)
                    ContentFrame.Navigate(pageType, null, new SuppressNavigationTransitionInfo());
                else
                    ContentFrame.Navigate(pageType, null, new EntranceNavigationTransitionInfo());
            }

            UpdateNavSelection(tag);
        }

        /// <summary>ページ内からの遷移（アルバム → 詳細 など）や「戻る」でも Nav の選択を追従させる。</summary>
        private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
        {
            // 戻れないときはタイトルバーの戻るボタンを灰色（押せない）にする
            AppTitleBar.IsBackButtonEnabled = ContentFrame.CanGoBack;
            RememberMusicPage(e);

            // プレイリスト詳細は、サイドバーの該当する子項目を選択状態にする
            _currentPlaylistPath = e.SourcePageType == typeof(PlaylistDetailPage) ? e.Parameter as string : null;
            if (_currentPlaylistPath != null)
            {
                UpdateNavSelection(PlaylistTagPrefix + _currentPlaylistPath);
                return;
            }

            string? tag = PageTypes.FirstOrDefault(p => p.Value == e.SourcePageType).Key;
            if (tag == null)
                DetailPageParents.TryGetValue(e.SourcePageType, out tag);
            if (tag != null)
                UpdateNavSelection(tag);
        }

        private void UpdateNavSelection(string tag)
        {
            // 子項目（プレイリスト・編集の各ページ）も探す
            var editItems = NavItemEdit.MenuItems.OfType<NavigationViewItem>().ToList();
            var match = NavView.MenuItems.OfType<NavigationViewItem>()
                .Concat(_playlistNavItems)
                .Concat(editItems)
                .Concat(NavView.FooterMenuItems.OfType<NavigationViewItem>())
                .FirstOrDefault(item => item.Tag as string == tag);
            // 折りたたまれていても選択中の項目が見えるように、親を開く
            if (match != null && _playlistNavItems.Contains(match))
                NavItemPlaylists.IsExpanded = true;
            if (match != null && editItems.Contains(match))
                NavItemEdit.IsExpanded = true;

            // プレイリストが見つからない（一覧の作り直し前など）ときは何も選ばない。
            // 「プレイリスト」自体は選択できない項目なので、代わりに選ぶこともしない
            if (match == null && tag.StartsWith(PlaylistTagPrefix, StringComparison.Ordinal))
                NavView.SelectedItem = null;
            else
                NavView.SelectedItem = match ?? NavItemLibrary;
        }

        // ───────── サイドバーのプレイリストの右クリックメニュー（旧プレイリスト一覧ページの機能） ─────────

        /// <summary>「プレイリスト」を右クリック: 新しいプレイリスト / フォルダを開く。</summary>
        private void NavItemPlaylists_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            // 子項目の右クリックはそちらのメニューに任せる（イベントは親へも伝わってくるため）
            if (e.Handled)
                return;

            var playlists = _runtime.AppState.Playlists;
            var create = new MenuFlyoutItem { Text = Strings.Get("Menu_NewPlaylist"), Icon = new FontIcon { Glyph = "\uE710" } };
            create.Click += (_, _) => SafeAsync.Run(async () =>
            {
                string? name = await Dialogs.PromptTextAsync(RootGrid.XamlRoot, Strings.Get("Playlist_NewTitle"));
                if (name == null)
                    return;
                string? path = await playlists.CreateAsync(name, PickerHelper.PickFolderAsync);
                if (path != null)
                    ContentFrame.Navigate(typeof(PlaylistDetailPage), path, new EntranceNavigationTransitionInfo());
            }, RootGrid.XamlRoot, "nav-new-playlist");

            var openFolder = new MenuFlyoutItem { Text = Strings.Get("Playlist_OpenFolder/Text"), Icon = new FontIcon { Glyph = "\uE838" } };
            openFolder.Click += (_, _) =>
            {
                try
                {
                    Directory.CreateDirectory(playlists.Folder);
                    Process.Start("explorer.exe", $"\"{playlists.Folder}\"");
                }
                catch (Exception ex)
                {
                    AppRuntime.AppendLifetimeLog($"open-playlist-folder-failed {ex.Message}");
                }
            };

            var flyout = new MenuFlyout();
            flyout.Items.Add(create);
            flyout.Items.Add(openFolder);
            flyout.ShowAt(NavItemPlaylists, new FlyoutShowOptions { Position = e.GetPosition(NavItemPlaylists) });
            e.Handled = true;
        }

        /// <summary>各プレイリストを右クリック: 再生 / 名前を変更 / 削除。</summary>
        private void PlaylistNavItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (sender is not NavigationViewItem item || item.Tag is not string tag || !tag.StartsWith(PlaylistTagPrefix, StringComparison.Ordinal))
                return;

            string path = tag[PlaylistTagPrefix.Length..];
            string name = item.Content as string ?? Path.GetFileNameWithoutExtension(path);
            var state = _runtime.AppState;
            XamlRoot root = RootGrid.XamlRoot;

            var play = new MenuFlyoutItem { Text = Strings.Get("Menu_Play"), Icon = new FontIcon { Glyph = "\uE768" } };
            play.Click += (_, _) => SafeAsync.Run(async () =>
            {
                var doc = await state.Playlists.LoadAsync(path);
                // 見つからない曲は飛ばす（再生が途中で止まらないように）
                // 再生元はそのプレイリスト（プレイリストを開くと再生中の曲に青い線が出る）
                state.Playback.PlayTracks(doc.Entries.Where(x => !x.IsMissing).Select(x => x.Track).ToList(),
                    sourceKey: Services.PlaybackSources.Playlist(path));
            }, root, "nav-playlist-play");

            var rename = new MenuFlyoutItem { Text = Strings.Get("Menu_Rename"), Icon = new FontIcon { Glyph = "\uE8AC" } };
            rename.Click += (_, _) => SafeAsync.Run(async () =>
            {
                string? newName = await Dialogs.PromptTextAsync(root, Strings.Get("Menu_Rename"), name);
                if (newName == null)
                    return;
                string newPath = state.Playlists.Rename(path, newName);
                // 表示中のプレイリストなら、新しいファイル名で開き直す（古いパスのままだと保存できない）
                if (IsShowingPlaylist(path))
                    ContentFrame.Navigate(typeof(PlaylistDetailPage), newPath, new SuppressNavigationTransitionInfo());
            }, root, "nav-playlist-rename");

            var delete = new MenuFlyoutItem { Text = Strings.Get("Menu_Delete"), Icon = new FontIcon { Glyph = "\uE74D" } };
            delete.Click += (_, _) => SafeAsync.Run(async () =>
            {
                bool ok = await Dialogs.ConfirmAsync(root, Strings.Get("Playlist_DeleteTitle"),
                    Strings.Format("Playlist_DeleteMessage", name), Strings.Get("Menu_Delete"));
                if (!ok)
                    return;
                await state.Playlists.DeleteAsync(path);
                // 表示中のプレイリストを消したら、ライブラリへ移る
                if (IsShowingPlaylist(path))
                    NavigateToPage("Library");
            }, root, "nav-playlist-delete");

            var flyout = new MenuFlyout();
            flyout.Items.Add(play);
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(rename);
            flyout.Items.Add(delete);
            flyout.ShowAt(item, new FlyoutShowOptions { Position = e.GetPosition(item) });
            e.Handled = true; // 親（「プレイリスト」）のメニューを出さない
        }

        private bool IsShowingPlaylist(string path) =>
            ContentFrame.Content is PlaylistDetailPage
            && string.Equals(_currentPlaylistPath, path, StringComparison.OrdinalIgnoreCase);
    }
}
