using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoQuickSelector_App.ViewModels;
using Windows.System;

namespace PhotoQuickSelector_App.Controls;

/// <summary>
/// 右ペイン上部のステータスバー（フォルダパス等のステータス＋選択写真のメタ情報パネル案A＋GPS＋読み込み中表示）。
/// 件数はフィルタボタン（<see cref="FilterBar"/>）の FilteredCountText に集約し、ここには表示しない。
/// 共有 <see cref="MainViewModel"/> を <see cref="MainPage"/> が注入する。
/// 左ペイン開閉ボタンは骨組み側（<see cref="MainPage"/> の LeftColumn）を操作するため、
/// <see cref="ToggleLeftPaneRequested"/> イベントで委譲する。
/// </summary>
public sealed partial class PhotoStatusBar : UserControl
{
    private MainViewModel? _viewModel;

    public PhotoStatusBar()
    {
        InitializeComponent();
        BuildSharpnessTileItems();
    }

    /// <summary>「鮮鋭度」サブメニュー後半のタイルサイズ項目（<see cref="AppSettings.SharpnessTileSizeChoices"/> と同順）。</summary>
    private readonly List<(RadioMenuFlyoutItem Item, int Size)> _sharpnessTileItems = new();

    /// <summary>
    /// 「鮮鋭度」サブメニューのモード項目（XAML 定義）の下に、区切り線＋タイルサイズのラジオ群を追加する
    /// （構図グリッドの「種類／基準」と同じ 2 群構成）。選択肢を二重管理しないよう XAML ではなくコードで生成する。
    /// </summary>
    private void BuildSharpnessTileItems()
    {
        SharpnessSubItem.Items.Add(new MenuFlyoutSeparator());
        foreach (var size in AppSettings.SharpnessTileSizeChoices)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = string.Format(CultureInfo.InvariantCulture, Loc.Get("Menu_SharpnessTileFormat"), size),
                GroupName = "MenuSharpnessTile",
            };
            item.Click += (_, _) =>
            {
                if (_viewModel is not null) _viewModel.SharpnessTileSize = size;
            };
            SharpnessSubItem.Items.Add(item);
            _sharpnessTileItems.Add((item, size));
        }
    }

    /// <summary>表示対象のビューモデル。<see cref="MainPage"/> が生成後に注入する。</summary>
    public MainViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value)) return;
            _viewModel = value;
            FilterControl.ViewModel = value; // 内包するフィルタボタンへも注入
            Bindings.Update();
        }
    }

    /// <summary>左ペインの表示/非表示ボタンが押されたとき発火する（開閉は <see cref="MainPage"/> が担う）。</summary>
    public event EventHandler? ToggleLeftPaneRequested;

    /// <summary>全画面表示ボタンが押されたとき発火する（切替は AppWindow を持つ <see cref="MainWindow"/> が担う）。</summary>
    public event EventHandler? ToggleFullScreenRequested;

    /// <summary>完全全画面モードの切替要求（<see cref="MainPage.ToggleFullImageMode"/> を呼ぶ）。</summary>
    public event EventHandler? ToggleFullImageRequested;

    /// <summary>イマーシブ表示の切替要求（<see cref="MainPage"/> が <see cref="PreviewControl.SetImmersive"/> を呼ぶ）。</summary>
    public event EventHandler? ToggleImmersiveRequested;

    /// <summary>画像情報パネルの切替要求（<see cref="MainPage"/> が <see cref="PreviewControl.ToggleExifPanel"/> を呼ぶ）。</summary>
    public event EventHandler? ToggleExifPanelRequested;

    /// <summary>設定ダイアログが保存されたとき発火する（<see cref="MainPage"/> が <see cref="PreviewControl.ApplyPreviewSettings"/> を呼ぶ）。</summary>
    public event EventHandler? SettingsChanged;

    /// <summary>イマーシブ表示中かを返す（メニューのチェック表示用。<see cref="MainPage"/> が Preview から供給）。</summary>
    public Func<bool>? IsImmersiveProvider { get; set; }

    /// <summary>画像情報パネル表示中かを返す（メニューのチェック表示用。<see cref="MainPage"/> が Preview から供給）。</summary>
    public Func<bool>? IsExifPanelProvider { get; set; }

    /// <summary>全画面表示中かを返す（メニューのチェック表示用。<see cref="MainPage"/> が <see cref="MainWindow"/> から供給）。</summary>
    public Func<bool>? IsFullScreenProvider { get; set; }

    private void ToggleButton_Click(object sender, RoutedEventArgs e)
        => ToggleLeftPaneRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// 左ペイン開閉ボタンのグリフ／ツールチップを実際の開閉状態へ追従させる。開閉のきっかけ
    /// （ボタン／スプリッタードラッグ／完全全画面／復元）に依らず、<see cref="MainPage"/> が左ペインの
    /// 幅変化を観測して呼ぶ（＝唯一の更新起点）。開いている時は「隠す」、閉じている時は「表示」を示す。
    /// </summary>
    public void UpdateLeftPaneGlyph(bool open)
    {
        LeftPaneIcon.Glyph = open ? "" : ""; // open=OpenPane(E8A0, left arrow) / closed=ClosePane(E89F, right arrow)
        ToolTipService.SetToolTip(LeftPaneButton,
            Loc.Get(open ? "StatusBar_HideLeftPane" : "StatusBar_ShowLeftPane"));
    }

    private void FullScreenButton_Click(object sender, RoutedEventArgs e)
        => ToggleFullScreenRequested?.Invoke(this, EventArgs.Empty);

    // === ハンバーガーメニュー（クリックで実行。各実体はキー処理と共通） ===

    /// <summary>メニューを開く直前に、トグル項目のチェック状態と有効/無効を現在の VM 状態へ同期する。</summary>
    private void Menu_Opening(object sender, object e)
    {
        if (_viewModel is null) return;

        FilterToggleItem.IsChecked = _viewModel.Filter.Enabled;
        FullScreenToggleItem.IsChecked = IsFullScreenProvider?.Invoke() ?? false;
        // グリッド表示中はまだイマーシブ状態を持たない（プレビューに入って初めて意味を持つ）ためチェックなし。
        // 有効/無効は写真の有無のみで決める（クリックで EnterPreview する分岐は MainPage 側が担う）。
        ImmersiveToggleItem.IsChecked = _viewModel.IsPreviewMode && (IsImmersiveProvider?.Invoke() ?? false);
        ImmersiveToggleItem.IsEnabled = _viewModel.Photos.Count > 0;
        ExifPanelToggleItem.IsChecked = IsExifPanelProvider?.Invoke() ?? false;

        OverlayKindBadgeItem.IsChecked = _viewModel.OverlayKind == InfoOverlayKind.Badge;
        OverlayKindFullItem.IsChecked = _viewModel.OverlayKind == InfoOverlayKind.Full;
        OverlayKindOffItem.IsChecked = _viewModel.OverlayKind == InfoOverlayKind.Off;
        // タイミングは「選択中の種類」に対する設定。オフのときは対象が無いので両方を無効化する。
        OverlayTimingAlwaysItem.IsEnabled = _viewModel.IsOverlayOn;
        OverlayTimingTransientItem.IsEnabled = _viewModel.IsOverlayOn;
        OverlayTimingAlwaysItem.IsChecked = _viewModel.IsOverlayOn && !_viewModel.CurrentOverlayTransient;
        OverlayTimingTransientItem.IsChecked = _viewModel.IsOverlayOn && _viewModel.CurrentOverlayTransient;

        GridNoneItem.IsChecked = _viewModel.GridKind == GridOverlayKind.None;
        GridCrossItem.IsChecked = _viewModel.GridKind == GridOverlayKind.CenterCross;
        GridThirdsItem.IsChecked = _viewModel.GridKind == GridOverlayKind.RuleOfThirds;
        GridSquareItem.IsChecked = _viewModel.GridKind == GridOverlayKind.Square;
        GridRefImageItem.IsChecked = _viewModel.GridReference == GridOverlayReference.Image;
        GridRefCanvasItem.IsChecked = _viewModel.GridReference == GridOverlayReference.Canvas;

        SharpnessNoneItem.IsChecked = _viewModel.SharpnessMode == SharpnessMode.None;
        SharpnessCompactItem.IsChecked = _viewModel.SharpnessMode == SharpnessMode.Compact;
        SharpnessTenengradItem.IsChecked = _viewModel.SharpnessMode == SharpnessMode.Tenengrad;
        SharpnessAllItem.IsChecked = _viewModel.SharpnessMode == SharpnessMode.All;
        // タイルサイズはモード「なし」でも選べる（次に表示したときそのサイズで計算される）。
        foreach (var (item, size) in _sharpnessTileItems)
            item.IsChecked = _viewModel.SharpnessTileSize == size;

        // プレビュー専用群はプレビュー時のみ有効。
        PreviewSubItem.IsEnabled = _viewModel.IsPreviewMode;

        BuildFileMenu();
    }

    /// <summary>
    /// ハンバーガー「ファイル」サブメニューを、右クリックメニュー（<see cref="PhotoContextMenu"/>）と共通の
    /// <see cref="PhotoContextMenu.AddFileItems"/> で毎回組み立て直す。<see cref="MenuFlyoutSubItem.Items"/> は
    /// メニュー表示のたび Clear→再追加しても問題ない（メニューは開くたびに使い捨て）。
    /// 対象は選択集合があれば集合全体、無ければ焦点の1枚（<see cref="PhotoContextMenu.ResolveCurrentTargets"/>）。
    /// </summary>
    private void BuildFileMenu()
    {
        FileSubItem.Items.Clear();
        if (_viewModel is null) return;

        var targets = PhotoContextMenu.ResolveCurrentTargets(_viewModel, out var primary);
        FileSubItem.IsEnabled = targets.Count > 0;
        if (targets.Count == 0) return;

        // 複数対象のときは先頭に「N 枚が対象」の見出し（無効項目）＋接尾辞「(全選択ファイル)」を付す
        // （右クリックメニューと同じ見分け方）。
        string suffix = "";
        if (targets.Count > 1)
        {
            FileSubItem.Items.Add(new MenuFlyoutItem
            {
                Text = Loc.Get("Ctx_TargetCount", targets.Count),
                IsEnabled = false,
            });
            FileSubItem.Items.Add(new MenuFlyoutSeparator());
            suffix = " " + Loc.Get("Ctx_AllFilesSuffix");
        }

        PhotoContextMenu.AddFileItems(
            FileSubItem.Items, _viewModel, targets, primary, suffix, XamlRoot, withAcceleratorText: true);
    }

    private void MenuFilter_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.Filter.Enabled = FilterToggleItem.IsChecked;
    }

    private void MenuFullScreen_Click(object sender, RoutedEventArgs e)
        => ToggleFullScreenRequested?.Invoke(this, EventArgs.Empty);

    private void MenuFullImage_Click(object sender, RoutedEventArgs e)
        => ToggleFullImageRequested?.Invoke(this, EventArgs.Empty);

    private void MenuImmersive_Click(object sender, RoutedEventArgs e)
        => ToggleImmersiveRequested?.Invoke(this, EventArgs.Empty);

    private void MenuExifPanel_Click(object sender, RoutedEventArgs e)
        => ToggleExifPanelRequested?.Invoke(this, EventArgs.Empty);

    private void MenuOverlayKindBadge_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.OverlayKind = InfoOverlayKind.Badge;
    }

    private void MenuOverlayKindFull_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.OverlayKind = InfoOverlayKind.Full;
    }

    private void MenuOverlayKindOff_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.OverlayKind = InfoOverlayKind.Off;
    }

    private void MenuOverlayTimingAlways_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.SetCurrentOverlayTransient(false);
    }

    private void MenuOverlayTimingTransient_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.SetCurrentOverlayTransient(true);
    }

    // 構図グリッド（種類×基準）はラジオ選択式（PreviewControl の右クリックメニューと同じ流儀）。
    // 旧・巡回式（MenuGridKind_Click/MenuGridRef_Click）は廃止。

    private void MenuGridNone_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.GridKind = GridOverlayKind.None;
    }

    private void MenuGridCross_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.GridKind = GridOverlayKind.CenterCross;
    }

    private void MenuGridThirds_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.GridKind = GridOverlayKind.RuleOfThirds;
    }

    private void MenuGridSquare_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.GridKind = GridOverlayKind.Square;
    }

    private void MenuGridRefImage_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.GridReference = GridOverlayReference.Image;
    }

    private void MenuGridRefCanvas_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.GridReference = GridOverlayReference.Canvas;
    }

    private void MenuSharpnessNone_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.SharpnessMode = SharpnessMode.None;
    }

    private void MenuSharpnessCompact_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.SharpnessMode = SharpnessMode.Compact;
    }

    private void MenuSharpnessTenengrad_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.SharpnessMode = SharpnessMode.Tenengrad;
    }

    private void MenuSharpnessAll_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _viewModel.SharpnessMode = SharpnessMode.All;
    }

    /// <summary>GPS 地図ボタン。撮影位置をブラウザの地図で開く（十進緯度経度がある場合）。</summary>
    private async void GpsButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PhotoItemViewModel { MapUri: { } uri })
            await Launcher.LaunchUriAsync(uri);
    }

    /// <summary>メニュー「設定…」。設定ダイアログを開き、保存されたら <see cref="AppSettings"/> へ反映する。</summary>
    private async void MenuSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;

        var dialog = new SettingsDialog { XamlRoot = XamlRoot };
        dialog.Configure(_viewModel.Settings);

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var s = _viewModel.Settings;
            s.SharePath = dialog.SharePath;
            s.Language = dialog.SelectedLanguage;
            s.ZoomStops = dialog.ZoomStops;
            s.BadgeHoldMs = dialog.BadgeHoldMs;
            s.BadgeFadeMs = dialog.BadgeFadeMs;
            s.FullHoldMs = dialog.FullHoldMs;
            s.FullFadeMs = dialog.FullFadeMs;
            s.CacheBudgetGB = dialog.CacheBudgetGB;
            s.CachePoolRatioPercent = dialog.CachePoolRatioPercent;
            s.BlockingGcThresholdMB = dialog.BlockingGcThresholdMB;
            // クランプ後の値を保存する（次に設定画面を開いた時にクランプ結果が見えるように）。
            s.HeapHardLimitGB = HeapHardLimitPolicy.ClampGB(dialog.HeapHardLimitGB, s.CacheBudgetGB);
            // 0（無効）でも無条件で呼ぶ＝実行中に上限を有効→無効へ切り替える撤去適用になる。
            MemoryDiagnostics.TryApplyHeapHardLimit(s.HeapHardLimitGB);
            s.PrefetchForward = dialog.PrefetchForward;
            s.PrefetchBackward = dialog.PrefetchBackward;
            s.MaxConcurrentDecodes = dialog.MaxConcurrentDecodes;
            s.RateBudget = dialog.RateBudget;
            s.RateWindowMs = dialog.RateWindowMs;
            // ViewModel 経由で書く＝メニューと同じ経路でプレビューが再計算する（Settings へも反映される）。
            _viewModel.SharpnessTileSize = dialog.SharpnessTileSize;
            s.Save();
            // ズーム段・先読み・レート・キャッシュ予算・鮮鋭度タイルはプレビューへ即時反映（同時デコード数のみ再起動後）。
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>メニュー「ショートカット一覧…」。チートシートをモーダルで表示する（F1 と同経路）。</summary>
    private async void MenuShortcuts_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ShortcutsDialog { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
    }

    /// <summary>メニュー「バージョン情報…」。About を表示し、「ライセンス情報」が押されたら
    /// About を閉じてから License を開く（ContentDialog の入れ子表示はクラッシュ要因のため連鎖させる）。</summary>
    private async void MenuAbout_Click(object sender, RoutedEventArgs e)
    {
        var about = new AboutDialog { XamlRoot = XamlRoot };
        if (await about.ShowAsync() == ContentDialogResult.Primary)
        {
            var license = new LicenseDialog { XamlRoot = XamlRoot };
            await license.ShowAsync();
        }
    }
}
