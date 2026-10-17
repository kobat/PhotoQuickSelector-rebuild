using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PhotoQuickSelector.Core;
using PhotoQuickSelector_App.ViewModels;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.System;

namespace PhotoQuickSelector_App.Controls;

/// <summary>
/// 先読み保持窓内でのパスの由来分類（デバッグオーバーレイのラベル表示用）。
/// <see cref="PreviewControl.WindowEntries"/> が付与する。
/// </summary>
internal enum WindowSlot
{
    /// <summary>焦点写真そのもの。</summary>
    Focus,
    /// <summary>選択集合のメンバー窓（巡回順で前後）。</summary>
    Member,
    /// <summary>位置窓（現在位置の前後 N 枚）。</summary>
    Position,
}

/// <summary>
/// 右ペインの大画面プレビュー（Win2D 描画）。メイン大画面＋フィルムストリップ＋右パネル
/// （ズームルーペ／ナビゲーター）の 3 面構成。ズーム/パン・前後ナビ・AF枠/グリッド線を担う。
/// <para>
/// 実装は関心事ごとに partial で分割している:
/// <list type="bullet">
///   <item><c>PreviewControl.xaml.cs</c> … 骨組み・ViewModel 配線・ライフサイクル（本ファイル）</item>
///   <item><c>PreviewControl.MainCanvas.cs</c> … メイン描画・パン/ズーム・ポインタ</item>
///   <item><c>PreviewControl.Overlays.cs</c> … 構図グリッド線・AF フォーカス枠</item>
///   <item><c>PreviewControl.Loupe.cs</c> … 右上ズームプレビュー（100% ルーペ）</item>
///   <item><c>PreviewControl.Navigator.cs</c> … ナビゲーター（全体縮小＋表示領域矩形）</item>
///   <item><c>PreviewControl.Input.cs</c> … キー処理（<see cref="HandleKeyDown"/>）</item>
/// </list>
/// 先読みキャッシュは <see cref="PreviewBitmapCache"/> に分離。
/// </para>
/// </summary>
public sealed partial class PreviewControl : UserControl
{
    // 写真表示中の余白（レターボックス）背景。空/読み込み中はキャンバスの ClearColor
    // （テーマ背景＝目立たない色）を見せ、ビットマップがある時だけ各 Draw でこの暗色に塗る。
    private static readonly Windows.UI.Color PhotoBackdropColor =
        Windows.UI.Color.FromArgb(0xFF, 0x1E, 0x1E, 0x1E);
    private static readonly Windows.UI.Color NavBackdropColor =
        Windows.UI.Color.FromArgb(0xFF, 0x2A, 0x2A, 0x2A);

    private readonly PreviewViewport _viewport = new();
    private readonly PreviewViewport _zoomViewport = new();  // 右上ズームプレビュー（100% ルーペ）の独立ビューポート
    private PreviewBitmapCache _cache;                       // 前後 N 枚先読みキャッシュ（SPEC §4）。同時デコード数変更で再構築するため readonly ではない
    private CanvasBitmap? _bitmap;          // 現在表示中の GPU ビットマップ（本コントロールが所有。差し替え時に Dispose する。ピクセル実体はキャッシュの byte[]（PixelFrame）側）
    private ImageMetadata? _currentMeta;    // 表示中ビットマップに対応するメタデータ（AF枠描画用）
    private int _currentOrientation = 1;
    private int _loadToken;                 // 現在表示ロードの世代（高速ナビでの追い越し対策）

    // 先読みキャッシュの保持窓（先読み対象＝Trim で保護する対象。WindowPaths() 参照）。
    // 選択集合が無いとき: 現在位置（焦点）の前後 N 枚（位置窓）。設定で変更可（ApplyPreviewSettings）。
    private int _prefetchForward = 2;
    private int _prefetchBackward = 2;
    // 選択集合があるとき: 「位置窓（狭め）」＋「メンバー窓（巡回順で前後）」の和集合。
    // 素の ←/→（MoveFocusWithinSelection）はメンバー間を巡回するため、次に表示される可能性が
    // 高いのは位置的な隣接枚ではなくメンバーの前後。位置窓も残すのは、Ctrl+←/→
    // （MoveFocusKeepingSelection＝集合を変えず焦点だけ位置移動）で集合外へ焦点が出る操作にも
    // 備えるため。
    private const int SelectionPositionForward = 1;
    private const int SelectionPositionBackward = 1;
    private const int SelectionMemberForward = 2;
    private const int SelectionMemberBackward = 1;

    // 連打中のフル解像度デコード（≈200MB/枚）抑制。素の毎キー・デコードは VRAM 生成レートを
    // 飽和させ（回収が追いつかず増え続ける）ため、未キャッシュ（＝重いデコードが要る）画像の読み込みを
    // 「直近 RateWindow 内のデコード回数」でレート制限する:
    //   ・キャッシュ済み＝デコード不要（VRAM 生成なし）→ 常に即表示（別途 IsCached で判定）
    //   ・未キャッシュでも直近のデコード回数が RateBudget 未満＝レートに余裕あり → 即デコード
    //     （離れたファイルへ数枚ジャンプ、通常の連続切替はここで遅延なく通る）
    //   ・未キャッシュでレート超過（押しっぱなしの大量連発）→ 間引く
    //   ・停止後 LoadSettleDelay ＝最終位置を確定デコード＋近傍を先読み
    // 経過時間ではなく「回数（レート）」で絞るので、キーリピート速度の OS 設定に依存しない。
    // 持続レート上限は概ね RateBudget ÷ RateWindow（＝許容バーストと連動）。VRAM が増えるなら
    // RateBudget を下げる／RateWindow を延ばす。バーストが足りず遅延を感じるなら逆に緩める。
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _settleTimer;
    private readonly Queue<DateTime> _recentDecodes = new();                                  // 直近のフル解像度デコード時刻（レート判定用）
    private TimeSpan _rateWindow = TimeSpan.FromMilliseconds(1500);                           // レートを見る窓（設定で変更可）
    private int _rateBudget = 3;                                                              // 窓内で即デコードを許す枚数（設定で変更可）
    private static readonly TimeSpan LoadSettleDelay = TimeSpan.FromMilliseconds(150);        // 停止後の確定＋先読み

    private bool _isPanning;
    private Point _lastPointer;

    private bool _isZoomPanning;            // 右上ズームプレビューのドラッグ中
    private Point _zoomLastPointer;
    private bool _isNavPanning;             // ナビゲーターのドラッグ中

    // 写真ロード直後から立ち、ユーザーがルーペを操作（ドラッグ/ホイール/Ctrl+Alt+矢印/F系キー）した時点で
    // 落とす。true の間は、後から届く Tenengrad の計算結果やモード変更でルーペを鮮鋭度最大タイルへ
    // 再センタリングする（デコード直後はまだ鮮鋭度が未計算なことが多く、最初は AF 点へ寄せた後
    // 計算が追いつき次第タイルへ寄せ直す動きになる）。
    private bool _loupeAutoPositionPending;

    private MainViewModel? _viewModel;

    // --- メモリ掃除係（3段構成 GC。背景・役割分担は MemoryJanitor の <summary> 参照）。
    private readonly MemoryJanitor _janitor;
    private long _reportedDiscardedBytes;                          // 前回 _janitor へ報告済みの累積捨てバイト数（ReportDiscards の差分算出用）
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _janitorTimer;

    // アイドル判定の待ち時間。操作再開との衝突（ブロッキング完全 GC が操作中に当たってカクつく）を
    // 避けつつ、放置されたら速やかに基準値へ戻すバランスで選定。
    private static readonly TimeSpan JanitorIdleDelay = TimeSpan.FromSeconds(20);
    // dirty 判定の周期（判定粒度＝この間隔ぶんアイドル検出が遅延しうる）。
    private static readonly TimeSpan JanitorTickInterval = TimeSpan.FromSeconds(5);
    // バックグラウンド GC を発行する捨てバイト累計の閾値。プール予算の既定（合計予算の20%）と同水準＝
    // 190MB 級バッファ 2〜3 本ぶんのゴミが溜まったら流す。
    private const long JanitorBgcThresholdBytes = 512L << 20;

    /// <summary>アイドル完全 GC の前後値（<see cref="MainPage"/> がオーバーレイ表示に使う）。</summary>
    public event Action<MemorySnapshot, MemorySnapshot, TimeSpan>? IdleCollected;

    /// <summary>キャッシュ中の画像（状態色付き）一覧（デバッグオーバーレイ用。C キーでトグル）。</summary>
    public ObservableCollection<CacheEntry> CachedFileNames { get; } = new();

    // オーバーレイ更新の多重投入ガード（下の RefreshCacheOverlay 参照）。
    private bool _cacheOverlayRefreshQueued;

    // 先読みキャッシュオーバーレイの状態別文字色（cached=白／loading=緑系／waiting=灰系）。
    private static readonly Brush CachedBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF));
    private static readonly Brush LoadingBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x7C, 0xE3, 0x8B));
    private static readonly Brush WaitingBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x9A, 0xA0, 0xA6));

    // フィルムストリップのサムネイル・デコード/破棄＋デコード済み LRU（小さめ容量）。
    // 高さ調節で大きめに広げてもボケないよう、デコード幅は最大セル一辺ぶんを見込む。
    private readonly ThumbnailContainerLoader _filmLoader =
        new("FilmThumbImage", decodePixelWidth: 140, capacity: 60);

    // フィルムストリップのセル寸法（XAML リソース）。高さ調節時に Edge を更新して各セルを追従させる。
    private readonly FilmStripMetrics _filmMetrics;

    // ListView 高 → セル一辺へ変換するときの内訳分
    // （Padding 上0+下2 ＋ 項目 Margin 縦0 ＋ アクセント外枠 6 ＋ カラーラベル枠 6 ＋ ファイル名行 ≒ 18）。
    private const double FilmChromeHeight = 32;
    private const double MinThumbEdge = 40;

    public PreviewControl()
    {
        InitializeComponent();
        _filmMetrics = (FilmStripMetrics)Resources["FilmMetrics"];
        _cache = new PreviewBitmapCache();
        _cache.Changed += RefreshCacheOverlay;
        // デコード順が回ってきた時点で「まだ保持窓内か」を判定し、窓外なら読み込みを破棄する。
        _cache.IsWanted = IsPathInWindow;
        // ゲート grant 時の優先度＝WindowEntries の index（フォーカス→選択窓→位置窓）。
        _cache.DecodePriority = DecodePriorityOf;
        // 鮮鋭度スコア（Tenengrad）の先読み便乗計算。モード None のときは PreviewControl.Sharpness.cs 側で no-op。
        _cache.FrameDecoded = OnFrameDecoded;

        _janitor = new MemoryJanitor(
            JanitorBgcThresholdBytes,
            JanitorIdleDelay,
            requestBackgroundGc: () =>
            {
                // バックグラウンド gen2 GC。ゴミの存在は閾値到達で確定済みなので GC 側の「見送り」判断
                // （Optimized）は不要＝Forced で確実に発行する。ブロッキングしない（false）ので連打中でも
                // UI を止めない（停止数 ms 級）。非ブロッキングで前後値が取れないため、メモリログには
                // 発行直前のスナップショットのみ「before」として記録する（after は空欄＝kind=bgc の規約）。
                var before = MemoryDiagnostics.Snapshot();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
                MemoryLog.Current.Gc("bgc", before, null, 0);
            },
            requestBlockingGc: () =>
            {
                // 背景 gen2 が回収で速度負けした時だけ当たるブロッキング gen2。空きリージョンの decommit
                // まで同期させるため常に Aggressive（圧縮込み）。停止 ~140〜300ms 実測。軽量な素の Forced を
                // 先に試す 2 段方式は採らない（Forced 後の返却予定ページはどの計測にも写らず WS 高止まりを
                // 取りこぼす＝実測で確定。経緯は HISTORY.md「メモリ掃除係のブロッキング段」節）。
                // ファイナライザ待ちはやらない（WinRT 滞留は案 K で解消済み。取り残しはアイドル完全 GC の役目）。
                var before = MemoryDiagnostics.Snapshot();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                sw.Stop();
                MemoryLog.Current.Gc("agr", before, MemoryDiagnostics.Snapshot(), sw.Elapsed.TotalMilliseconds);
            },
            requestFullGc: () =>
            {
                var (before, after, elapsed) = MemoryDiagnostics.ForceFullCollect();
                MemoryLog.Current.Gc("idle", before, after, elapsed.TotalMilliseconds);
                IdleCollected?.Invoke(before, after, elapsed);
            },
            // 回収待ちメモリの概算＝ゴミ（総マネージドヒープ − 生きていることが確実な常駐分＝キャッシュ＋
            // プール＋デコード中貸出）＋在庫（直近 GC 完了時点の総コミット − 総マネージドヒープ＝回収済みだが
            // OS 未返却の分）。ゴミ側の誤差（サムネイル等の他ライブ分 ~100-300MB）・在庫側の鮮度
            // （TotalCommittedBytes は GC が走らない間は更新されず高止まりして見える）は、いずれも閾値側
            // （AppSettings.BlockingGcThresholdMB）と再武装ガードで吸収する前提。
            pendingBytes: () =>
            {
                long resident = _cache.ResidentBytes;
                long managed = GC.GetTotalMemory(forceFullCollection: false);
                long committed = GC.GetGCMemoryInfo().TotalCommittedBytes;
                return new PendingMemoryEstimate(
                    GarbageBytes: Math.Max(0, managed - resident),
                    InventoryBytes: Math.Max(0, committed - managed));
            });

        // Esc ではプレビューを抜けない（ユーザー要望）。プレビュー終了はダブルクリック（SPEC §2）。
        // 全画面中の Esc（通常表示へ復帰）は MainWindow 側で処理する。
    }

    /// <summary>
    /// 前回報告済みからの捨てバイト増分を <see cref="_janitor"/> へ渡す。<see cref="PreviewBitmapCache.Trim"/>
    /// を呼んだ直後（キャッシュ在庫が動いた可能性がある箇所）で呼ぶ。dirty になったら掃除タイマーを起動する。
    /// </summary>
    private void ReportDiscards()
    {
        long total = _cache.DiscardedBytes;
        long delta = total - _reportedDiscardedBytes;
        _reportedDiscardedBytes = total;
        if (delta > 0)
        {
            _janitor.NoteDiscarded(delta);
            MemoryLog.Current.Discarded(delta);
        }
        if (_janitor.IsDirty) EnsureJanitorTimer();
    }

    /// <summary>
    /// 掃除係のアイドル判定タイマーを起動する。dirty の間だけ回し、掃除が済んだら自分で止める
    /// （見ていない間はコストゼロ、の既存方針＝<see cref="MemoryOverlay"/> の非表示中タイマー停止と同じ流儀）。
    /// </summary>
    private void EnsureJanitorTimer()
    {
        _janitorTimer ??= CreateJanitorTimer();
        if (!_janitorTimer.IsRunning) _janitorTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateJanitorTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = JanitorTickInterval;
        timer.IsRepeating = true;
        timer.Tick += (s, _) =>
        {
            _janitor.Tick();
            if (!_janitor.IsDirty) s.Stop();
        };
        return timer;
    }

    /// <summary>
    /// グリッド表示中も含めたユーザー操作（キー/ホイール/クリック）を掃除係へ中継する
    /// （<see cref="MainPage"/> のグローバル入力ハンドラから呼ぶ）。アイドル判定を先送りし、
    /// 操作中にブロッキングの完全 GC が当たらないようにする。
    /// </summary>
    public void NoteUserActivity() => _janitor.NoteActivity();

    /// <summary>
    /// メモリ時系列ログ（<see cref="MemoryLog"/>）の SAMPLE 行に添える先読みキャッシュ／プール／
    /// 掃除係の統計をまとめる（<see cref="MainPage"/> の 250ms サンプリングタイマーから呼ぶ）。
    /// </summary>
    public MemoryLogExtras CollectMemoryLogExtras() => new(
        cacheBytes: _cache.CachedBytes,
        cacheCount: _cache.CachedCount,
        inflightCount: _cache.InflightCount,
        poolBytes: _cache.PooledBytes,
        poolCount: _cache.PooledBufferCount,
        poolHit: _cache.PoolHitCount,
        poolMiss: _cache.PoolMissCount,
        discardedBytes: _cache.DiscardedBytes,
        janitorDirty: _janitor.IsDirty);

    // フィルムストリップも可視コンテナの分だけサムネイルをデコード/破棄（メモリは枚数に依存しない）。
    private void FilmStrip_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        => _filmLoader.Handle(args);

    // フィルムストリップのダブルクリックでサムネイル一覧（グリッド）へ戻る（マウスでのプレビュー終了導線）。
    // 戻り先はグリッドが FocusedPhoto を選択状態で表示する。
    private void FilmStrip_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        _viewModel?.ExitPreview();
        e.Handled = true;
    }

    // フィルムストリップのクリック→VM 焦点/選択集合へ反映（ビュー→VM 方向。VM→ビューは OneWay バインド）。
    private void FilmStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel == null) return;
        if (ReferenceEquals(FilmStrip.SelectedItem, _viewModel.FocusedPhoto)) return;  // エコー（理由はグリッド側コメント参照）
        if (SelectionMouseCommands.TryHandle(e, _viewModel))
        {
            FilmStrip.SelectedItem = _viewModel.FocusedPhoto;
            return;
        }
        _viewModel.FocusByClick(FilmStrip.SelectedItem as PhotoItemViewModel);
    }

    // フィルムストリップの右クリックで操作メニューを表示（グリッドと共通＝PhotoContextMenu）。
    private void FilmStrip_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_viewModel == null) return;
        var clicked = (e.OriginalSource as FrameworkElement)?.DataContext as PhotoItemViewModel;
        PhotoContextMenu.Show(FilmStrip, e.GetPosition(FilmStrip), clicked, _viewModel, XamlRoot);
        e.Handled = true;
    }

    // フィルムストリップの高さ変更（スプリッター/復元）に合わせてセル一辺を再計算し、現在高を設定へ控える。
    private void FilmStrip_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFilmMetrics();
        if (_viewModel != null && FilmStripRow.ActualHeight > 0)
            _viewModel.Settings.FilmStripHeight = FilmStripRow.ActualHeight;
    }

    private void UpdateFilmMetrics()
        => _filmMetrics.Edge = Math.Max(MinThumbEdge, FilmStrip.ActualHeight - FilmChromeHeight);

    // ViewModel 注入時に保存済みの高さを復元する（行の高さ＝GridLength を直接設定。SizeChanged で再計算される）。
    private void RestoreFilmStripHeight()
    {
        if (_viewModel == null) return;
        double h = _viewModel.Settings.FilmStripHeight;
        if (h >= FilmStripRow.MinHeight && h <= FilmStripRow.MaxHeight)
            FilmStripRow.Height = new GridLength(h);
        UpdateFilmMetrics();
    }

    // ViewModel 注入時に右パネルの幅／ナビゲーター高さを復元する（フィルムストリップと同じ要領）。
    private void RestoreRightPanelLayout()
    {
        if (_viewModel == null) return;
        double w = _viewModel.Settings.RightPanelWidth;
        if (w >= RightPanelColumn.MinWidth) RightPanelColumn.Width = new GridLength(w);
        double h = _viewModel.Settings.NavigatorHeight;
        if (h >= NavRow.MinHeight) NavRow.Height = new GridLength(h);
    }

    /// <summary>
    /// 設定（ズーム段・先読み枚数・連打抑制レート・キャッシュ予算）をプレビューへ反映する。
    /// ViewModel 注入時（起動時）と、設定ダイアログ保存時（<see cref="PhotoStatusBar"/> 経由）に呼ばれる。
    /// 同時デコード数（Semaphore サイズ）だけは即時反映せず、次回起動時の <see cref="RebuildCacheForConcurrency"/> に委ねる。
    /// </summary>
    public void ApplyPreviewSettings(AppSettings s)
    {
        // ズーム段: 正の有効値のみ、重複除去・昇順。空になったら既定へフォールバック。
        var stops = (s.ZoomStops ?? new())
            .Where(v => v > 0 && !double.IsNaN(v) && !double.IsInfinity(v))
            .Distinct()
            .OrderBy(v => v)
            .ToArray();
        if (stops.Length == 0)
            stops = AppSettings.DefaultZoomStops.ToArray();
        _viewport.ZoomStops = stops;
        // ズーム段が既定上限（16.0）を超えて設定されても弾かれないよう、クランプ上限を段の最大に追従させる。
        _viewport.MaxScale = Math.Max(16.0, stops[^1]);

        // 先読み枚数（過大値はメモリ保護のため上限クランプ）。
        _prefetchForward = Math.Clamp(s.PrefetchForward, 0, 50);
        _prefetchBackward = Math.Clamp(s.PrefetchBackward, 0, 50);

        // 連打抑制のレート。
        _rateBudget = Math.Max(1, s.RateBudget);
        _rateWindow = TimeSpan.FromMilliseconds(Math.Clamp(s.RateWindowMs, 100, 60000));

        // キャッシュの合計バイト予算（GB → bytes）と、その内訳（プールの割合）。
        _cache.SetBudget((long)(Math.Max(0.1, s.CacheBudgetGB) * (1L << 30)), s.CachePoolRatioPercent);

        // 背景 gen2 GC が速度負けしたときのブロッキング gen2 の閾値（MB → bytes）。0 以下で無効。
        _janitor.BlockingGcThresholdBytes = (long)Math.Max(0, s.BlockingGcThresholdMB) << 20;

        // 「切替時のみ」オーバーレイの保持／フェード時間。
        ApplyOverlayFadeTimings(s);
        // 鮮鋭度のタイル一辺はここでは扱わない（MainViewModel.SharpnessTileSize の変更通知で反映）。
    }

    /// <summary>
    /// 同時デコード数が現在のキャッシュと異なるとき、キャッシュを作り直して反映する。Semaphore は
    /// 構築時にサイズ決定するため作り直しが必要。ViewModel 注入時（起動時・キャッシュが空のうち）にのみ呼ぶ
    /// （実行中に呼ぶと保持中のデコード済み画像を失うため、設定ダイアログ保存では呼ばない＝再起動後に反映）。
    /// </summary>
    private void RebuildCacheForConcurrency(int concurrency)
    {
        concurrency = Math.Clamp(concurrency, 1, 16);
        if (_cache.MaxConcurrentDecodes == concurrency) return;

        _cache.Changed -= RefreshCacheOverlay;
        long budget = _cache.MaxTotalBytes;
        int poolRatio = _cache.PoolRatioPercent;
        _cache = new PreviewBitmapCache(concurrency);
        _cache.SetBudget(budget, poolRatio);
        _cache.Changed += RefreshCacheOverlay;
        _cache.IsWanted = IsPathInWindow;
        _cache.DecodePriority = DecodePriorityOf;
        _cache.FrameDecoded = OnFrameDecoded;
    }

    // 右パネルの幅変更（スプリッター/復元）に合わせて現在幅を設定へ控える（実保存は終了時）。
    private void RightPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_viewModel != null && RightPanelColumn.ActualWidth > 0)
            _viewModel.Settings.RightPanelWidth = RightPanelColumn.ActualWidth;
    }

    /// <summary>
    /// 表示対象のビューモデル。<see cref="MainPage"/> が生成後に注入する。
    /// 設定時に x:Bind を更新し、選択写真の変更を購読する。
    /// </summary>
    public MainViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value)) return;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                ((INotifyCollectionChanged)_viewModel.Photos).CollectionChanged -= OnPhotosChanged;
            }
            _viewModel = value;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
                ((INotifyCollectionChanged)_viewModel.Photos).CollectionChanged += OnPhotosChanged;
                // 同時デコード数は Semaphore を構築時にサイズ決定するため、注入時（＝起動時）に一度だけ反映する。
                RebuildCacheForConcurrency(_viewModel.Settings.MaxConcurrentDecodes);
                ApplyPreviewSettings(_viewModel.Settings);
                RestoreFilmStripHeight();
                RestoreRightPanelLayout();
                SetExifPanelVisible(_viewModel.Settings.PreviewExifPanel);
                SubscribeOverlayWatchedPhoto(_viewModel.FocusedPhoto);
                InitializeSharpnessForViewModel();
            }
            Bindings.Update();
        }
    }

    // フォルダ再読込（Photos リセット）でフィルムストリップのデコード済み画像を解放。
    private void OnPhotosChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset) _filmLoader.Clear();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.FocusedPhoto):
                // プレビュー中の写真切替はズーム状態（モード/フィット比/相対中心）を維持する。
                // 連打中のフル解像度デコード膨張を防ぐため throttle 経由で要求する。
                RequestPreviewLoad();
                ScrollSelectedIntoView();
                // 連打経路。ここでは placeholder のみ即表示し、実描画は settle 後の RenderExifForFocus に委ねる。
                OnFocusChangedForExif();
                // 情報オーバーレイの「切替時のみ」表示: 焦点の写真切替は毎回トリガ。評価変更の監視対象も付け替える。
                SubscribeOverlayWatchedPhoto(_viewModel?.FocusedPhoto);
                RestartOverlayFade();
                // 鮮鋭度: 前の写真ぶんの確定計算ジョブは打ち切る（実際の再計算は settle 後）。監視対象も付け替える。
                CancelSharpnessJob();
                SubscribeSharpnessWatchedPhoto(_viewModel?.FocusedPhoto);
                RefreshSharpnessRowsForFocus(); // 新しい写真の値（未計算なら「計算中…」）へ即座に差し替える
                // メモリ時系列ログの NAV 行。寸法は EXIF Orientation 適用後の表示寸法（Meta.Width/Height）。
                if (_viewModel?.FocusedPhoto is { } navPhoto)
                    MemoryLog.Current.Nav(navPhoto.Meta.FileName, navPhoto.Meta.Width, navPhoto.Meta.Height);
                break;
            case nameof(MainViewModel.IsPreviewMode):
                if (_viewModel?.IsPreviewMode == true)
                {
                    // 入場時はフィット表示から始める（レート制限はバイパスして即時ロード）。
                    _settleTimer?.Stop();
                    _recentDecodes.Clear(); // 入場後の最初のナビは必ず即デコード
                    LoadCurrentAsync(preserveView: false);
                    FocusForKeys();
                    ScrollSelectedIntoView();
                    RenderExifForFocus(); // 入場は連打経路ではないので即描画
                    RestartOverlayFade(); // プレビュー入場も「切替時のみ」表示のトリガ
                    EnsureFocusedSharpness();
                    UpdateSharpnessLoupeOverlayVisibility();
                }
                break;
            case nameof(MainViewModel.GridKind):
            case nameof(MainViewModel.GridReference):
                MainCanvas.Invalidate();
                break;
            case nameof(MainViewModel.OverlayKind):
            case nameof(MainViewModel.CurrentOverlayTransient):
                ApplyOverlayTiming();
                break;
            case nameof(MainViewModel.SharpnessMode):
                _sharpnessModeSnapshot = _viewModel?.SharpnessMode ?? SharpnessMode.None;
                EnsureFocusedSharpness();
                UpdateSharpnessLoupeOverlayVisibility();
                if (_showExifPanel) RenderExifForFocus(); // 行数が変わるので画像情報パネル側は全体再構築
                // モードが変わると最大タイル枠の可視/位置が変わるのでルーペ/ナビも再描画。
                // 自動センタリング待ち（写真ロード直後で未操作）ならルーペも寄せ直す。
                ZoomCanvas.Invalidate();
                NavCanvas.Invalidate();
                if (_loupeAutoPositionPending) ScrollZoomToSharpestOrFocus();
                break;
            case nameof(MainViewModel.SharpnessTileSize):
                ApplySharpnessTileSize(_viewModel?.SharpnessTileSize ?? 0);
                break;
        }
    }

    private void FocusForKeys()
    {
        // 可視化直後はレイアウト未確定なのでディスパッチしてキャンバスへフォーカスを取る。
        // （UserControl 自体は Focus が通らないことがあるため、フォーカス可能な CanvasControl を対象にする）
        DispatcherQueue.TryEnqueue(() => MainCanvas.Focus(FocusState.Programmatic));
    }

    private void ScrollSelectedIntoView()
    {
        if (_viewModel?.FocusedPhoto is { } photo)
            DispatcherQueue.TryEnqueue(() => FilmStrip.ScrollIntoView(photo));
    }

    /// <summary>
    /// 選択中の写真をフィルムストリップへスクロールし、そのコンテナにフォーカスを移す。
    /// ←/→ で前後移動したあとに呼び、PageUp/PageDown/Home/End 等の ListView キー操作を
    /// フィルムストリップ上で使えるようにする。コンテナ未実体化時は ListView 自体へフォーカス。
    /// </summary>
    private void FocusFilmStripSelected()
    {
        if (_viewModel?.FocusedPhoto is not { } photo) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            FilmStrip.ScrollIntoView(photo);
            if (FilmStrip.ContainerFromItem(photo) is Control container)
                container.Focus(FocusState.Programmatic);
            else
                FilmStrip.Focus(FocusState.Programmatic);
        });
    }

    // --- 画像ロード ---

    /// <summary>
    /// FocusedPhoto 変更時のプレビュー読み込み要求（連打時の VRAM 膨張対策のレート制限）。
    /// キャッシュ済みは常に即表示。読み込み進行中（inflight＝先読みで走行中）への相乗りも、
    /// 新規デコードを発生させないため常に即表示（レート課金しない）。
    /// 未キャッシュ・未走行は直近 <see cref="_rateWindow"/> 内のデコード回数が
    /// <see cref="_rateBudget"/> 未満なら即デコード、超過（押しっぱなしの大量連発）なら間引き、
    /// 停止後に最終位置を確定デコード＋近傍先読み。間引かれている間メインは直前の画像のまま
    /// （どの写真かはフィルムストリップのハイライトで分かる）。
    /// </summary>
    private void RequestPreviewLoad()
    {
        if (_viewModel?.IsPreviewMode != true) return;
        _janitor.NoteActivity();

        // 既にデコード済み（キャッシュ在籍）ならデコード不要＝VRAM を生成しない。レート制限せず即表示する。
        // 通常のゆっくりした前後移動は settle 先読みで近傍が温まっているため、これで2枚目以降も遅延なく出る。
        var photo = _viewModel.FocusedPhoto;
        if (photo != null && _cache.IsCached(photo.Meta.Path))
        {
            LoadCurrentAsync(preserveView: true, prefetch: false);
            RestartSettleTimer(); // 止まった後に近傍を先読みして次の移動も温める
            return;
        }

        // 読み込み進行中（先読みで走行中）なら、走行中タスクへの相乗りになるだけで新規デコードは
        // 発生しない＝レート課金せず常に表示要求を出す。
        // 相乗り判定と GetAsync の間に inflight が完了/破棄されるレースは稀にあり、その場合は
        // 課金なしの新規デコードになるが、同時実行ゲート（2本）で有界なので許容する。
        if (photo != null && _cache.IsInflight(photo.Meta.Path))
        {
            LoadCurrentAsync(preserveView: true, prefetch: false);
            RestartSettleTimer();
            return;
        }

        // 未キャッシュ・未走行＝重いフル解像度デコード。直近 RateWindow 内のデコード回数で絞る
        // （規則の全体像は _recentDecodes 宣言部のコメント参照）。
        var now = DateTime.UtcNow;
        if (PrunedDecodeCount(now) < _rateBudget)
        {
            _recentDecodes.Enqueue(now);
            LoadCurrentAsync(preserveView: true, prefetch: false);
        }
        RestartSettleTimer();
    }

    /// <summary>直近 <see cref="_rateWindow"/> より古いデコード時刻を捨て、窓内の残数を返す。</summary>
    private int PrunedDecodeCount(DateTime now)
    {
        while (_recentDecodes.Count > 0 && now - _recentDecodes.Peek() > _rateWindow)
            _recentDecodes.Dequeue();
        return _recentDecodes.Count;
    }

    private void RestartSettleTimer()
    {
        _settleTimer ??= CreateSettleTimer();
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateSettleTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = LoadSettleDelay;
        timer.IsRepeating = false;
        timer.Tick += (s, _) =>
        {
            s.Stop();
            if (_viewModel?.IsPreviewMode != true) return;
            // 停止後の確定: 最終位置をデコード（既にデコード済みならキャッシュヒットで無駄なし）＋近傍を先読み。
            // 未キャッシュ・未走行（inflight への相乗りは新規デコードを発生させない）のときだけ
            // レート窓に計上する（停止後なので通常は低レート）。
            var photo = _viewModel.FocusedPhoto;
            if (photo != null && !_cache.IsCached(photo.Meta.Path) && !_cache.IsInflight(photo.Meta.Path))
            {
                var now = DateTime.UtcNow;
                PrunedDecodeCount(now);
                _recentDecodes.Enqueue(now);
            }
            LoadCurrentAsync(preserveView: true, prefetch: true);
            // 停止後に画像情報も確定描画（1 停止 1 回）。表示中でなければ RenderExifForFocus 側で no-op。
            RenderExifForFocus();
            // 停止後に鮮鋭度も確定計算（1 停止 1 回。モード None／写真なしなら内部で no-op）。
            EnsureFocusedSharpness();
        };
        return timer;
    }

    /// <summary>
    /// 新画像が表示中の <see cref="_bitmap"/> と同一寸法なら、作り直さず既存ビットマップへ
    /// <see cref="CanvasBitmap.SetPixelBytes(byte[])"/> で上書き転送して再利用する。
    /// VRAM の確保/解放 churn を避けるための最適化（連写フォルダではほぼ常に同寸）。
    /// キャッシュのバイト列（密詰め BGRA8）をそのまま渡すため、切替時の CPU コピーは発生しない。
    /// 成功時 true。寸法違い・転送失敗（デバイスロスト等）は false を返し、
    /// 呼び出し側が CreateFromBytes での作り直しへフォールバックする。
    /// </summary>
    private bool TryUpdateBitmapInPlace(PixelFrame frame)
    {
        if (_bitmap == null) return false;
        if (_bitmap.SizeInPixels.Width != (uint)frame.Width ||
            _bitmap.SizeInPixels.Height != (uint)frame.Height) return false;

        try
        {
            _bitmap.SetPixelBytes(frame.Bytes);
            return true;
        }
        catch
        {
            // デバイスロスト等。false で作り直しへ（それも失敗すれば null 表示→CreateResources 経由で復帰）。
            return false;
        }
    }

    /// <param name="preserveView">
    /// true なら現在のズーム状態（モード/フィット比/相対中心）を維持して差し替える（写真切替）。
    /// false なら新画像をフィット表示で初期化する（プレビュー入場時）。
    /// </param>
    /// <param name="prefetch">
    /// true なら読み込み後に近傍を先読みする。ナビ中のロード（<see cref="RequestPreviewLoad"/> の
    /// キャッシュヒット/レート内デコード）では false にして近傍デコードの膨張を避け、
    /// 停止後（settle）の確定ロードでのみ先読みする。
    /// </param>
    private async void LoadCurrentAsync(bool preserveView = false, bool prefetch = true)
    {
        if (_viewModel?.IsPreviewMode != true) return;

        var photo = _viewModel.FocusedPhoto;
        int token = ++_loadToken;

        if (photo == null)
        {
            _bitmap?.Dispose();
            _bitmap = null;
            _currentMeta = null;
            _navBitmap?.Dispose();
            _navBitmap = null;
            _navBitmapDirty = true;
            InvalidateAll();
            return;
        }

        var frame = await _cache.GetAsync(photo.Meta.Path);
        if (token != _loadToken)
        {
            // 新しい読み込みに追い越された。表示は最新側に任せるが、ここで Trim を
            // 通さないと押しっぱなしナビ中に Trim が一度も走らずキャッシュが膨張する。
            // WindowPaths() は現在の FocusedPhoto 基準なので常に最新窓へ収束する。
            _cache.Trim(WindowPaths());
            ReportDiscards();
            RefreshCacheOverlay();
            return;
        }

        // メインメモリの BGRA8 バイト列から GPU へ転送（同寸再利用の詳細は TryUpdateBitmapInPlace）。
        // 稀にデバイスロスト直後だと転送/生成に失敗しうるが、その場合は CreateResources →
        // ResetCacheAndReload 経由で再ロードされるので null 表示で流してよい。
        CanvasBitmap? bmp = null;
        if (frame != null)
        {
            if (TryUpdateBitmapInPlace(frame))
            {
                bmp = _bitmap; // 再利用（同一インスタンス）
            }
            else
            {
                try
                {
                    // dpi=96 明示＝SizeInPixels と Bounds の基準を一致させる（既存の描画は SizeInPixels 基準）。
                    bmp = CanvasBitmap.CreateFromBytes(
                        MainCanvas, frame.Bytes, frame.Width, frame.Height,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized, 96);
                }
                catch { bmp = null; }
            }
        }
        if (!ReferenceEquals(_bitmap, bmp)) _bitmap?.Dispose();
        _bitmap = bmp;
        _currentMeta = bmp != null ? photo.Meta : null;
        // 写真が切り替わった（同寸の SetPixelBytes 再利用でも中身は別写真）ので、ナビ用縮小
        // キャッシュは必ず作り直す。参照比較では検出できないため無条件でフラグを立てる。
        _navBitmapDirty = true;
        if (bmp != null)
        {
            _currentOrientation = photo.Meta.Orientation;
            double w = bmp.SizeInPixels.Width, h = bmp.SizeInPixels.Height;
            // キャッシュのデコード（WIC・RespectExifOrientation）が Orientation 適用済みの正立ピクセルを
            // 返すため、従来どおり回転は描画側で加えない。SizeInPixels がそのまま表示サイズになる。
            // Size は DPI 依存（高 DPI で縮む）ため、寸法基準は SizeInPixels に統一する。
            // 等倍（100%）を 1 画像px = 1 物理px にするため、現在の DPI を両ビューポートへ供給。
            UpdateDpiScale();
            // 写真切替時はズーム状態を維持（モード/フィット比/相対中心）。入場時はフィット初期化。
            if (preserveView && _viewport.ImageWidth > 0)
            {
                _viewport.SetImagePreservingView(w, h, MainCanvas.ActualWidth, MainCanvas.ActualHeight);
            }
            else
            {
                _viewport.SetCanvasSize(MainCanvas.ActualWidth, MainCanvas.ActualHeight);
                _viewport.SetImage(w, h);
            }

            // 右上ズームプレビューは 100% 表示で鮮鋭度最大タイル（無ければ AF フォーカス点。旧アプリ準拠）へ
            // 寄せる。この時点では鮮鋭度が未計算なことが多いので、以後の計算結果到着/モード変更で
            // 再センタリングできるようフラグを立てておく（ユーザーがルーペを動かしたら落ちる）。
            _zoomViewport.SetCanvasSize(ZoomCanvas.ActualWidth, ZoomCanvas.ActualHeight);
            _zoomViewport.SetImage(w, h);
            _zoomViewport.SetActualSize();
            _loupeAutoPositionPending = true;
            ScrollZoomToSharpestOrFocus();
        }
        InvalidateAll();

        if (prefetch) _cache.Prefetch(WindowPaths());
        _cache.Trim(WindowPaths());
        ReportDiscards();
        // 両隣が全部キャッシュ済みの移動では Changed が発火せず（ヒットは LastUse 更新のみ・
        // Trim も削除ゼロなら発火しない）、窓ラベルが古いまま残るため、ナビゲーション後に明示更新する。
        // 非表示中は RefreshCacheOverlay 冒頭のガードで即 return するのでコストなし。
        RefreshCacheOverlay();
    }

    /// <summary>メイン・ズームプレビュー・ナビゲーターの 3 キャンバスを再描画する。</summary>
    private void InvalidateAll()
    {
        MainCanvas.Invalidate();
        ZoomCanvas.Invalidate();
        NavCanvas.Invalidate();
        UpdateZoomDisplay();
    }

    /// <summary>メイン操作（ズーム/パン）後に呼ぶ。メインとナビ（表示領域矩形が追従）を再描画する。</summary>
    private void InvalidateMain()
    {
        MainCanvas.Invalidate();
        NavCanvas.Invalidate();
        UpdateZoomDisplay();
    }

    /// <summary>現在のメイン倍率（<see cref="PreviewViewport.DeviceScale"/>）をステータスバー表示用に VM へ反映する。</summary>
    private void UpdateZoomDisplay()
    {
        if (_viewModel != null) _viewModel.ZoomScale = _viewport.DeviceScale;
    }

    /// <summary>
    /// 現在の DPI（<c>MainCanvas.Dpi/96</c>＝物理px/DIP）を両ビューポートへ供給する。
    /// 等倍（100%）を 1 画像px = 1 物理px にするために使う。別モニタ移動など DPI 変化時にも更新する。
    /// </summary>
    private void UpdateDpiScale()
    {
        double s = MainCanvas.Dpi / 96.0;
        if (s <= 0) s = 1.0;
        _viewport.DpiScale = s;
        _zoomViewport.DpiScale = s;
    }

    /// <summary>
    /// デバイス再生成・ロスト復帰時に呼ばれる。キャッシュは byte[]（PixelFrame・デバイス非依存）の
    /// ため、デバイス再生成/DPI 変更でも破棄不要。旧デバイスに属する表示中の CanvasBitmap だけ破棄し、
    /// キャッシュヒットの再転送で即復帰する。
    /// </summary>
    private void ResetCacheAndReload()
    {
        _bitmap?.Dispose();
        _bitmap = null;
        _currentMeta = null;
        // ナビ用縮小キャッシュも旧デバイスのリソースなので破棄（新デバイスで描くと例外になる）。
        _navBitmap?.Dispose();
        _navBitmap = null;
        _navBitmapDirty = true;
        // デバイス再生成/DPI 変更時は現在のズーム状態を保ったまま即時再ロードする（レート制限はバイパス）。
        _settleTimer?.Stop();
        _recentDecodes.Clear();
        LoadCurrentAsync(preserveView: true);
    }

    /// <summary>
    /// キャッシュ内容のデバッグオーバーレイ（<see cref="CacheOverlay"/>）を最新化する。
    /// キャッシュ変更通知（<see cref="PreviewBitmapCache.Changed"/>）から呼ばれ、表示中のときだけ更新する。
    /// 通知は非同期ロード継続（UI スレッド）から来るが、安全のため UI スレッドへ束ねる。
    /// <para>
    /// 表示行には「窓分類（フォーカス/選択窓/位置窓/窓外）」
    /// 「最終利用順（LastUse。単調増分カウンタの生値＝小さいほど次に破棄されやすい）」
    /// 「容量(MB)」「寸法」を付け、並び順はフィルムストリップ（Photos の表示順）と同じにする
    /// （読込中・待機中も同列。キャッシュがフィルム上のどの範囲を覆っているかを読みやすくする）。
    /// ラベルはデバッグ専用オーバーレイなのでローカライズせず日本語ハードコードのまま（resw 追加は不要）。
    /// </para>
    /// <para>
    /// 1 回の写真切替でも「読込開始 → キャッシュ登録 → Trim」と <c>Changed</c> が複数回発火し、
    /// さらに切替側からも明示的に呼ばれる。<c>TryEnqueue</c> は同一処理を合体してくれないため、
    /// フラグで多重投入を潰す
    /// （実行までに何回呼ばれても、実際の再構築は 1 回で最新状態を反映する）。
    /// </para>
    /// </summary>
    private void RefreshCacheOverlay()
    {
        if (CacheOverlay.Visibility != Visibility.Visible) return;
        if (_cacheOverlayRefreshQueued) return;
        _cacheOverlayRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _cacheOverlayRefreshQueued = false;
            var items = _cache.Snapshot();
            var window = WindowEntries();
            // 窓分類の辞書（先勝ち＝WindowEntries の重複除去ルールと一致）。
            var windowSlots = new Dictionary<string, WindowSlot>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, slot) in window)
                if (!windowSlots.ContainsKey(path)) windowSlots[path] = slot;

            // Photos に無いパス（フィルタ変更で絞込結果から外れた残留キャッシュ等）は末尾にファイル名順。
            var photoIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var photos = _viewModel?.Photos;
            if (photos != null)
                for (int i = 0; i < photos.Count; i++)
                    photoIndex.TryAdd(photos[i].Meta.Path, i);

            var ordered = items
                .OrderBy(i => photoIndex.TryGetValue(i.Path, out int idx) ? idx : int.MaxValue)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // ファイル名列は全項目中の最大文字数で揃える（半角ファイル名前提の桁揃え）。
            int nameWidth = ordered.Count > 0 ? ordered.Max(i => i.Name.Length) : 0;

            CachedFileNames.Clear();
            foreach (var item in ordered)
            {
                string namePad = item.Name.PadRight(nameWidth);
                switch (item.State)
                {
                    case CacheItemState.Cached:
                        double mb = item.Bytes / (1024.0 * 1024.0);
                        string dims = $"{item.Width}×{item.Height}".PadRight(11);
                        string label = windowSlots.TryGetValue(item.Path, out var slot)
                            ? slot switch
                            {
                                WindowSlot.Focus => "フォーカス",
                                WindowSlot.Member => "選択窓",
                                _ => "位置窓",
                            }
                            : "窓外";
                        label += $"・LastUse {item.LastUse}";
                        CachedFileNames.Add(new CacheEntry(
                            $"{namePad}  {mb,4:0}MB  {dims}{label}", CachedBrush));
                        break;
                    case CacheItemState.Loading:
                        CachedFileNames.Add(new CacheEntry($"{namePad}  （読込中）", LoadingBrush));
                        break;
                    default: // Waiting
                        CachedFileNames.Add(new CacheEntry($"{namePad}  （待機中）", WaitingBrush));
                        break;
                }
            }

            // ヘッダ集計: デコード済み件数/合計MB/予算MB、直近デコード回数/レート予算、
            // バッファプールの在庫と再利用率、表示中の VRAM 目安。
            var cachedItems = items.Where(i => i.State == CacheItemState.Cached).ToList();
            double totalMb = cachedItems.Sum(i => i.Bytes) / (1024.0 * 1024.0);
            double budgetMb = _cache.MaxCacheBytes / (1024.0 * 1024.0);
            string summary = $"キャッシュ {cachedItems.Count}枚 {totalMb:0}MB / {budgetMb:0}MB" +
                              $"   直近デコード {PrunedDecodeCount(DateTime.UtcNow)}/{_rateBudget}";
            long rents = _cache.PoolHitCount + _cache.PoolMissCount;
            double pooledMb = _cache.PooledBytes / (1024.0 * 1024.0);
            double poolBudgetMb = _cache.MaxPoolBytes / (1024.0 * 1024.0);
            summary += $"\nプール {_cache.PooledBufferCount}本 {pooledMb:0}MB / {poolBudgetMb:0}MB" +
                       $"   再利用 {_cache.PoolHitCount}/{rents}" +
                       (rents > 0 ? $"（{_cache.PoolHitCount * 100.0 / rents:0}%）" : "");
            if (_bitmap != null && _currentMeta != null)
            {
                double vramMb = _bitmap.SizeInPixels.Width * (double)_bitmap.SizeInPixels.Height * 4 / (1024.0 * 1024.0);
                summary += $"\n表示中: {_currentMeta.FileName}（VRAM ≈{vramMb:0}MB）";
            }
            CacheOverlaySummary.Text = summary;
        });
    }

    /// <summary>
    /// 現在の保持窓（先読み対象＝Trim 保護対象）のファイルパス。<see cref="Prefetch"/>・
    /// <see cref="PreviewBitmapCache.Trim"/> の保護集合・<see cref="IsPathInWindow"/> の 3 箇所すべてが
    /// このメソッド経由なので、ここを変えるだけで全部に反映される。実体は <see cref="WindowEntries"/>
    /// （分類付き）で、本メソッドはその Path 射影。
    /// </summary>
    private IEnumerable<string> WindowPaths() => WindowEntries().Select(e => e.Path);

    /// <summary>
    /// 現在の保持窓を、由来分類（<see cref="WindowSlot"/>）付きで返す（デバッグオーバーレイのラベル用）。
    /// <see cref="WindowPaths"/> はこの Path 射影＝列挙順・内容は完全一致する。
    /// <para>
    /// この列挙順（index）がそのままゲート grant 時の優先度（<see cref="DecodePriorityOf"/>）になる。
    /// 投入順（<see cref="Prefetch"/> がこの列挙順でゲートに並ぶ順）は優先度が同値のときの
    /// タイブレークにすぎず、実際のデコード順は grant のたびに現在の窓で再評価される。
    /// 選択集合（<see cref="MainViewModel.SelectedPhotos"/>）が空のときは位置窓のみを
    /// <b>焦点 → +1 → -1 → +2 → -2 → …</b> の近接順・前方優先で返す＝順送りで次に表示される
    /// 可能性が高い側（直近の前後）を、より離れた側より優先させる。
    /// 選択集合があるときは「焦点 → メンバー窓（巡回順で前後）→ 位置窓（前後1）」の順＝巡回移動
    /// （素の ←/→）で次に表示される可能性が高いメンバーを位置的な隣接枚より優先させる。
    /// 重複除去は「先に足した分類が勝つ」（＝優先度が高くなる）。
    /// </para>
    /// </summary>
    private List<(string Path, WindowSlot Slot)> WindowEntries()
    {
        var vm = _viewModel;
        if (vm?.FocusedPhoto == null) return new List<(string, WindowSlot)>();

        if (vm.SelectedPhotos.Count == 0)
        {
            // 選択集合なし: 焦点の位置窓のみ。列挙順は近接順・前方優先（焦点→+1→-1→+2→-2→…）。
            // Photos の範囲内・各方向の上限（_prefetchForward/_prefetchBackward）内のみを対象にする。
            int index = vm.Photos.IndexOf(vm.FocusedPhoto);
            if (index < 0) return new List<(string, WindowSlot)>();

            int count = vm.Photos.Count;
            var positionOnly = new List<(string, WindowSlot)> { (vm.Photos[index].Meta.Path, WindowSlot.Focus) };

            int maxStep = Math.Max(_prefetchForward, _prefetchBackward);
            for (int d = 1; d <= maxStep; d++)
            {
                if (d <= _prefetchForward)
                {
                    int fwd = index + d;
                    if (fwd < count) positionOnly.Add((vm.Photos[fwd].Meta.Path, WindowSlot.Position));
                }
                if (d <= _prefetchBackward)
                {
                    int back = index - d;
                    if (back >= 0) positionOnly.Add((vm.Photos[back].Meta.Path, WindowSlot.Position));
                }
            }
            return positionOnly;
        }

        // 選択集合あり: 重複除去しつつ「焦点 → メンバー窓 → 位置窓」の順で返す（先勝ち）。
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Path, WindowSlot Slot)>();

        void Add(string path, WindowSlot slot)
        {
            if (seen.Add(path)) result.Add((path, slot));
        }

        Add(vm.FocusedPhoto.Meta.Path, WindowSlot.Focus);

        // メンバー窓: MainViewModel.MoveFocusWithinSelection と同じ「Photos 表示順のメンバー一覧＋
        // modulo 巻き戻し」でアンカーを決める（素の ←/→ が実際に辿る順序と一致させる）。
        // 焦点がメンバーに含まれる場合は焦点の位置を、含まれない場合（Ctrl+←/→ で集合外へ出た等）は
        // MoveFocusWithinSelection の「delta>0→先頭 / delta<0→末尾」規則に合わせて両端を基準にする。
        var ordered = vm.Photos.Where(p => p.IsInSelection).ToList();
        int n = ordered.Count;
        if (n > 0)
        {
            int cur = ordered.IndexOf(vm.FocusedPhoto); // 集合外なら -1

            for (int d = 1; d <= SelectionMemberForward; d++)
            {
                // 焦点がメンバー外のとき、delta>0（→ 相当）の着地点は先頭（index 0）なので
                // 1 手目はその先頭そのもの、以降は先頭から巡回して先読みする。
                int idx = cur >= 0 ? (((cur + d) % n) + n) % n : (d - 1) % n;
                Add(ordered[idx].Meta.Path, WindowSlot.Member);
            }
            for (int d = 1; d <= SelectionMemberBackward; d++)
            {
                // delta<0（← 相当）の着地点は末尾（index n-1）。
                int idx = cur >= 0 ? (((cur - d) % n) + n) % n : (n - 1 - (d - 1) % n);
                Add(ordered[idx].Meta.Path, WindowSlot.Member);
            }
        }

        // 位置窓（狭め）: Ctrl+←/→ で集合外へ焦点が出る操作にも備える。
        int posIndex = vm.Photos.IndexOf(vm.FocusedPhoto);
        if (posIndex >= 0)
        {
            int start = Math.Max(0, posIndex - SelectionPositionBackward);
            int end = Math.Min(vm.Photos.Count - 1, posIndex + SelectionPositionForward);
            for (int i = start; i <= end; i++)
                Add(vm.Photos[i].Meta.Path, WindowSlot.Position);
        }

        return result;
    }

    /// <summary>指定パスが現在の保持窓内かどうか。キャッシュのデコード可否判定に使う。</summary>
    private bool IsPathInWindow(string path)
    {
        foreach (var p in WindowPaths())
            if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// ゲート grant 時の優先度（<see cref="PreviewBitmapCache.DecodePriority"/> 用）。
    /// <see cref="WindowEntries"/> の index をそのまま返す（フォーカス=0 → 選択窓 → 位置窓の順で小さい）。
    /// 窓外は int.MaxValue（最下位。実際に順番が来ても <see cref="IsPathInWindow"/> で破棄される）。
    /// grant のたびに現在の窓で再評価されるため、投入後にフォーカスが移動しても順序が陳腐化しない。
    /// </summary>
    private int DecodePriorityOf(string path)
    {
        var entries = WindowEntries();
        for (int i = 0; i < entries.Count; i++)
            if (string.Equals(entries[i].Path, path, StringComparison.OrdinalIgnoreCase))
                return i;
        return int.MaxValue;
    }
}

/// <summary>先読みキャッシュオーバーレイの 1 行（表示文字＋状態色）。XAML の <c>x:Bind</c> 用に top-level 公開。</summary>
/// <remarks>
/// ポジショナル record だと <c>init</c> 専用プロパティになり XamlTypeInfo の生成（setter 代入）と
/// 衝突する（CS8852）。get-only クラスにして読み取り専用バインド（OneWay）に揃える。
/// </remarks>
public sealed class CacheEntry
{
    public CacheEntry(string text, Brush foreground)
    {
        Text = text;
        Foreground = foreground;
    }

    public string Text { get; }
    public Brush Foreground { get; }
}
