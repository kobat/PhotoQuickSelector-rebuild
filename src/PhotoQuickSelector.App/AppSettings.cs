using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhotoQuickSelector_App;

/// <summary>
/// アプリ設定（評価データの SQLite とは別物）。最近開いたフォルダ・お気に入り・
/// 左ペインの幅／折りたたみ状態を JSON で永続化する。
///
/// 保存先は <c>%LOCALAPPDATA%\{フォルダ名}\settings.json</c>（フォルダ名は <see cref="SettingsFolderName"/>。
/// Release=<c>PhotoQuickSelector</c> / Debug=<c>PhotoQuickSelector.Dev</c> で日常版と開発版の設定を分離）。
/// packaged（MSIX 開発）でも unpackaged（配布形態）でも使える素のファイルパスを用いる
/// （<see cref="Windows.Storage.ApplicationData"/> は unpackaged で例外になるため読み書きには使わない）。
/// ただし packaged 実行では書き込みが MSIX に仮想化され実体は別の場所になるため、
/// 画面に見せるパスは <see cref="SettingsFileDisplayPath"/> を使う。
/// </summary>
public sealed class AppSettings
{
    /// <summary>最近開いたフォルダ（先頭が最新）。</summary>
    public List<string> RecentFolders { get; set; } = new();

    /// <summary>お気に入りフォルダ（登録順）。</summary>
    public List<string> Favorites { get; set; } = new();

    /// <summary>左ペインの幅（px）。折りたたみ前の幅を保持する。</summary>
    public double LeftPaneWidth { get; set; } = 300;

    /// <summary>左ペインが折りたたまれているか。</summary>
    public bool LeftPaneCollapsed { get; set; }

    /// <summary>左ペインをサイドバーとしてピン留めするか（false=フライアウト表示モード）。</summary>
    public bool LeftPanePinned { get; set; } = true;

    /// <summary>フィルムストリップ（プレビュー下部）の高さ(px)。</summary>
    public double FilmStripHeight { get; set; } = 118;

    /// <summary>プレビュー右パネル（ズームルーペ/ナビゲーター）の幅(px)。</summary>
    public double RightPanelWidth { get; set; } = 260;

    /// <summary>右パネル内ナビゲーターの高さ(px)。ズームルーペはこの残り(*)。</summary>
    public double NavigatorHeight { get; set; } = 220;

    /// <summary>
    /// 旧: プレビューのメタ情報オーバーレイ（案B / I キー）を表示するか。<see cref="OverlayKind"/> 移行用に残す
    /// （<see cref="ViewModels.MainViewModel"/> のコンストラクタが <see cref="OverlayKind"/> が null のときだけ参照する）。
    /// </summary>
    public bool ShowInfoOverlay { get; set; } = true;

    /// <summary>プレビュー情報オーバーレイの種類（評価バッジ／詳細情報／オフ。I キーで巡回）。
    /// null＝旧設定 <see cref="ShowInfoOverlay"/> からの移行前（初回起動含む）。</summary>
    public InfoOverlayKind? OverlayKind { get; set; }

    /// <summary>旧: 情報オーバーレイの表示タイミング（種類共有の bool）。種類別化（<see cref="BadgeTransient"/>/
    /// <see cref="FullTransient"/>）へ移行済みで参照しない。旧 JSON との互換のためだけに残置。</summary>
    public bool OverlayTransient { get; set; }

    /// <summary>旧: 種類共有の保持時間（ミリ秒）。種類別化（<see cref="BadgeHoldMs"/>/<see cref="FullHoldMs"/>）へ移行済み。</summary>
    public int OverlayTransientHoldMs { get; set; } = 500;

    /// <summary>旧: 種類共有のフェード時間（ミリ秒）。種類別化（<see cref="BadgeFadeMs"/>/<see cref="FullFadeMs"/>）へ移行済み。</summary>
    public int OverlayTransientFadeMs { get; set; } = 400;

    // --- 情報オーバーレイのタイミングは種類（評価バッジ／詳細情報）ごとに独立して記憶する ---
    // タイミング（常時/切替時）と保持/フェード時間は「選択中の種類」の設定として扱う（Shift+I・メニュー・設定）。

    /// <summary>評価バッジの表示タイミング（false=常時表示 / true=切替時のみ）。既定＝切替時のみ。</summary>
    public bool BadgeTransient { get; set; } = true;

    /// <summary>詳細情報の表示タイミング（false=常時表示 / true=切替時のみ）。既定＝常時表示。</summary>
    public bool FullTransient { get; set; }

    /// <summary>評価バッジ「切替時のみ」の保持時間（ミリ秒）。既定＝0（即フェード開始）。</summary>
    public int BadgeHoldMs { get; set; }

    /// <summary>評価バッジ「切替時のみ」のフェード時間（ミリ秒）。既定＝400。</summary>
    public int BadgeFadeMs { get; set; } = 400;

    /// <summary>詳細情報「切替時のみ」の保持時間（ミリ秒）。既定＝1000。</summary>
    public int FullHoldMs { get; set; } = 1000;

    /// <summary>詳細情報「切替時のみ」のフェード時間（ミリ秒）。既定＝400。</summary>
    public int FullFadeMs { get; set; } = 400;

    /// <summary>
    /// プレビュー右パネル上段の表示（false=ルーペ / true=画像情報。E キーで切替）。
    /// キー名は「EXIF 詳細パネル」時代のまま＝既存ユーザーの設定を保つため改名していない。
    /// </summary>
    public bool PreviewExifPanel { get; set; }

    /// <summary>プレビューの構図グリッドの種類（G キーで巡回）。</summary>
    public GridOverlayKind GridKind { get; set; } = GridOverlayKind.None;

    /// <summary>構図グリッドを描く基準（画像 / Canvas、Shift+G で切替）。</summary>
    public GridOverlayReference GridReference { get; set; } = GridOverlayReference.Image;

    /// <summary>正方形グリッドの短辺分割数 N（≧2）。セル一辺＝短辺/N。</summary>
    public int GridSquareDivisions { get; set; } = 8;

    /// <summary>プレビューの鮮鋭度スコア表示モード（S キーで巡回）。</summary>
    public SharpnessMode SharpnessMode { get; set; } = SharpnessMode.None;

    /// <summary>鮮鋭度解析（Tenengrad・被写体領域・比較4手法共通）のタイル一辺 px の選択肢。</summary>
    /// <remarks>
    /// 小さすぎると比較手法・被写体領域の固定サンプル数下限（エッジ幅 100・方向ビン 50）を満たすタイルが激減し、
    /// 大きすぎると解析の並列単位（タイル 1 段＝1 バンド）が減って多コア機で遅くなるため、この範囲に限る。
    /// </remarks>
    public static IReadOnlyList<int> SharpnessTileSizeChoices { get; } = new[] { 128, 192, 256, 384, 512 };

    /// <summary>鮮鋭度解析のタイル一辺 px（高度な設定）。値の異なる結果どうしは比較できない。
    /// 選択肢外の値は <see cref="NormalizeSharpnessTileSize"/> で最寄りの選択肢へ丸めて使う。</summary>
    public int SharpnessTileSize { get; set; } = 256;

    /// <summary><paramref name="value"/> を <see cref="SharpnessTileSizeChoices"/> の最寄り値へ丸める
    /// （設定ファイルの手編集等で選択肢外になった場合の保護）。</summary>
    public static int NormalizeSharpnessTileSize(int value)
    {
        int best = SharpnessTileSizeChoices[0];
        foreach (var c in SharpnessTileSizeChoices)
            if (Math.Abs(c - value) < Math.Abs(best - value)) best = c;
        return best;
    }

    /// <summary>「リネームしてコピー」で最後に使ったファイル名テンプレート（次回の初期値）。</summary>
    public string CopyRenameTemplate { get; set; } = "{name}";

    // --- プレビューのズーム段（一般設定） ---

    /// <summary>ズーム段の既定値（表示倍率 DeviceScale ＝ 物理px/画像px、100%=1.0）。</summary>
    public static IReadOnlyList<double> DefaultZoomStops { get; } = new[]
    {
        0.05, 0.0833, 0.125, 0.1667, 0.25, 0.3333, 0.5, 0.6667,
        1.0, 1.5, 2.0, 3.0, 4.0, 6.0, 8.0, 12.0, 16.0,
    };

    /// <summary>
    /// プレビューのホイール/キーボード（+/-）ズーム段（表示倍率＝倍率で保持。100%=1.0）。
    /// 空/無効なら <see cref="DefaultZoomStops"/> にフォールバックする（<see cref="Controls.PreviewControl"/> 側で検証）。
    /// </summary>
    public List<double> ZoomStops { get; set; } = new(DefaultZoomStops);

    // --- 先読みキャッシュ（高度な設定） ---

    /// <summary>
    /// 先読みキャッシュの合計バイト予算（GB）。デコード済み画像とバッファ再利用プールの**合計**で、
    /// メインメモリ常駐量はこの値で頭打ちになる。内訳は <see cref="CachePoolRatioPercent"/> で決まる。
    /// </summary>
    public double CacheBudgetGB { get; set; } = 2.5;

    /// <summary>
    /// <see cref="CacheBudgetGB"/> のうちバッファ再利用プールへ割り当てる割合（%）。
    /// 例: 予算 2.5GB・20%（既定）なら デコード済みキャッシュ 2GB／プール 0.5GB。
    /// プールはデコードのたびの巨大な <c>byte[]</c> 新規確保をなくし、マネージドヒープの肥大
    /// （＝OS から見たメモリ使用量が予算の 2 倍以上になる問題）を抑える。0 でプール無効。
    /// 1 枚あたりのサイズが大きいカメラほど必要な割合は大きく、予算を増やすほど必要な割合は小さくなる
    /// （プールに要る本数は同時デコード数に比例し、予算には比例しないため）。
    /// </summary>
    public int CachePoolRatioPercent { get; set; } = 20;

    /// <summary>
    /// メモリ掃除係のブロッキング gen2 GC（Aggressive＝OS への返却込み）を発行する、回収待ちの
    /// 不要メモリ（概算）のバイト閾値（MB）。概算＝未回収のゴミ＋回収済みでも OS 未返却の分（在庫）の
    /// 合計。この合計が閾値を超えたら緊急回収し、連続閲覧中に通常水準（キャッシュ予算＋ネイティブ基礎
    /// ~0.9GB）へ一時的に上乗せされる分をおおむね閾値程度に抑える（瞬間値は判定の離散性で数百 MB
    /// 上振れし得る＝完全な頭打ち保証ではない）。捨てバイトが閾値の半分たまるごとにしか再発火しない
    /// 再武装ガード付き（概算の推定誤差だけで連打されるのを防ぐ）。発行中は UI が止まる
    /// （~140〜300ms 実測）ため、カクつきが気になる場合は大きく、メモリを厳しく抑えたい場合は小さくする。
    /// 0 以下で無効（背景 GC とアイドル GC のみ）。
    /// </summary>
    public int BlockingGcThresholdMB { get; set; } = 0;

    /// <summary>
    /// マネージドヒープ（GC）コミットの絶対上限（GB。<c>System.GC.HeapHardLimit</c>）。起動時と
    /// 設定保存時に <see cref="MemoryDiagnostics.TryApplyHeapHardLimit"/>（<see cref="GC.RefreshMemoryLimit"/>）
    /// で適用する。適用直前に <see cref="HeapHardLimitPolicy.ClampGB"/> で「キャッシュ予算＋1GB」を
    /// 下限にクランプし、設定画面からクラッシュ必至の組み合わせ（上限がキャッシュ予算を下回る）を
    /// 作れないようにする。0 以下＝無効（上限なし。<see cref="HeapHardLimitPolicy.ClampGB"/> が素通しする）。
    /// </summary>
    public double HeapHardLimitGB { get; set; } = 0;

    /// <summary>先読み枚数（表示中より前方＝次に進む向き）。</summary>
    public int PrefetchForward { get; set; } = 2;

    /// <summary>先読み枚数（表示中より後方＝前に戻る向き）。</summary>
    public int PrefetchBackward { get; set; } = 2;

    /// <summary>同時に走らせるデコード本数。変更は次回起動後に反映される（Semaphore を構築時にサイズ決定するため）。</summary>
    public int MaxConcurrentDecodes { get; set; } = 2;

    /// <summary>連打抑制: 直近 <see cref="RateWindowMs"/> 内で即デコードを許す枚数。</summary>
    public int RateBudget { get; set; } = 3;

    /// <summary>連打抑制: デコード回数を数える時間窓（ミリ秒）。</summary>
    public int RateWindowMs { get; set; } = 1500;

    /// <summary>
    /// 共有（Alt+S）で起動する外部アプリの exe パス。空なら Windows 標準の共有シートにフォールバックする。
    /// 旧アプリは Google Nearby Share の固定パスだったが、本アプリでは設定化する（SPEC §6-3）。
    /// </summary>
    public string SharePath { get; set; } = "";

    /// <summary>
    /// 表示言語。空文字＝自動（OS の表示言語に追従）／"ja"＝日本語／"en"＝英語。
    /// 反映は次回起動時（<see cref="App"/> が起動直後に PrimaryLanguageOverride を設定する。
    /// override は一度設定するとプロセス内で解除できないため、自動のときは一切設定しない）。
    /// </summary>
    public string Language { get; set; } = "";

    /// <summary>前回終了時のセッション（開いていたフォルダ・選択・表示モード・フィルタ）。</summary>
    public SessionState LastSession { get; set; } = new();

    /// <summary>最近フォルダの保持件数。</summary>
    private const int MaxRecentFolders = 15;

    [JsonIgnore]
    public bool HasRecentFolders => RecentFolders.Count > 0;

    [JsonIgnore]
    public bool HasFavorites => Favorites.Count > 0;

    // --- 操作 ---

    /// <summary>フォルダを最近一覧の先頭へ。重複は除去し、上限で切り詰める。</summary>
    public void AddRecentFolder(string path)
    {
        RecentFolders.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFolders.Insert(0, path);
        if (RecentFolders.Count > MaxRecentFolders)
            RecentFolders.RemoveRange(MaxRecentFolders, RecentFolders.Count - MaxRecentFolders);
    }

    public bool IsFavorite(string path) =>
        Favorites.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));

    public void AddFavorite(string path)
    {
        if (!IsFavorite(path)) Favorites.Add(path);
    }

    public void RemoveFavorite(string path) =>
        Favorites.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));

    // --- 永続化 ---

    // source generator のリゾルバ（トリミング安全）はそのまま、日本語パスを \uXXXX に
    // エスケープせず生の UTF-8 で書き出すよう encoder だけ差し替える。
    private static readonly JsonSerializerOptions JsonOptions =
        new(AppSettingsJsonContext.Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

    /// <summary>
    /// 設定フォルダ名。日常利用のリリース版（Release 構成）と開発版（Debug 構成）で設定を混ぜないよう
    /// ビルド構成で分ける。Release は従来どおり <c>PhotoQuickSelector</c>（既存 settings.json を継承）。
    /// packaged 開発は MSIX リダイレクトで元々別だが、unpackaged で開発起動した場合も
    /// この分岐で日常版と別フォルダになる。
    /// </summary>
    private const string SettingsFolderName =
#if DEBUG
        "PhotoQuickSelector.Dev";
#else
        "PhotoQuickSelector";
#endif

    /// <summary>
    /// 評価データ（フォルダごとの sqlite）のファイル名。開発中の評価操作が日常利用の評価データを
    /// 書き換えないよう、<see cref="SettingsFolderName"/> と同じくビルド構成で分ける。
    /// Release は旧アプリ互換の既定名。Debug の DB は空から始まる
    /// （実データで確認したい場合は日常版のファイルを手動でコピーしてリネームする）。
    /// </summary>
    public const string DatabaseFileName =
#if DEBUG
        "PhotoQuickSelector.Dev.sqlite3";
#else
        PhotoQuickSelector.Core.MetadataStore.DefaultDatabaseFileName;
#endif

    private const string SettingsFileName = "settings.json";

    /// <summary>
    /// 設定フォルダの絶対パス（<c>settings.json</c> の親）。<see cref="LogsFolder"/> や
    /// membench（<see cref="MemBenchConfig"/>）のトリガーファイル探索元として共有する。
    /// </summary>
    internal static string SettingsFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        SettingsFolderName);

    private static string SettingsPath => Path.Combine(SettingsFolder, SettingsFileName);

    /// <summary>
    /// 画面表示・エクスプローラで開く用の設定ファイルパス（実体の位置）。
    /// packaged 実行では <c>%LOCALAPPDATA%</c> への書き込みが MSIX のファイルシステム仮想化で
    /// <c>…\Packages\{PFN}\LocalCache\Local\</c> 配下へリダイレクトされるため、読み書きに使う
    /// <see cref="SettingsPath"/> と実体の位置が食い違う。unpackaged（配布形態）では両者は同じ。
    /// </summary>
    public static string SettingsFileDisplayPath
    {
        get
        {
            try
            {
                // ApplicationData は unpackaged だと例外。取れた＝packaged なのでリダイレクト先を組み立てる。
                var localCache = Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path;
                return Path.Combine(localCache, "Local", SettingsFolderName, SettingsFileName);
            }
            catch
            {
                return SettingsPath;
            }
        }
    }

    /// <summary>
    /// メモリ時系列ログ（<see cref="MemoryLog"/>。<c>Ctrl+Shift+M</c>）の出力先フォルダ。
    /// 設定フォルダ（<see cref="SettingsFolderName"/>）配下の <c>logs\</c>＝Debug/Release で
    /// 親フォルダが分かれる既存の分離にそのまま乗る。<see cref="SettingsPath"/> と同じ素のパスを使う
    /// （packaged 実行では実体が MSIX 仮想化でリダイレクトされる点も settings.json と同じ）。
    /// </summary>
    internal static string LogsFolder => Path.Combine(SettingsFolder, "logs");

    /// <summary>設定を読み込む。ファイルが無い／壊れている場合は既定値を返す。</summary>
    public static AppSettings Load()
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path)) return new AppSettings();
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                   ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    /// <summary>設定を保存する（保存失敗は無視）。</summary>
    public void Save()
    {
        try
        {
            var path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(path, json);
        }
        catch
        {
            // 保存失敗（権限・ディスク等）はアプリ動作を止めない
        }
    }
}

/// <summary>
/// 前回終了時のセッション状態。再起動時に「開いていたフォルダ／選択ファイル／表示モード／
/// フィルタ条件」を復元するためのスナップショット。フォルダ/ファイル消失等のイレギュラーは
/// 復元側（<see cref="MainViewModel"/>）が防御的に処理する。
/// </summary>
public sealed class SessionState
{
    /// <summary>開いていたフォルダ（絶対パス）。未設定なら復元しない。</summary>
    public string? FolderPath { get; set; }

    /// <summary>選択していたファイル（フォルダ相対の名前のみ。パスは持たない）。</summary>
    public string? SelectedFileName { get; set; }

    /// <summary>true=大画面プレビュー / false=サムネイルグリッド。</summary>
    public bool IsPreviewMode { get; set; }

    /// <summary>絞り込み条件のスナップショット。</summary>
    public FilterState Filter { get; set; } = new();
}

/// <summary>
/// 絞り込み条件（<see cref="ViewModels.FilterViewModel"/>）の永続化用スナップショット。
/// </summary>
public sealed class FilterState
{
    public bool Enabled { get; set; } = true;
    public int RatingValue { get; set; }
    public bool RatingGreaterEqual { get; set; } = true;
    public bool NoRating { get; set; }
    public bool FlagAccept { get; set; }
    public bool FlagNeutral { get; set; }
    public bool FlagReject { get; set; }
    public bool Red { get; set; }
    public bool Yellow { get; set; }
    public bool Green { get; set; }
    public bool Blue { get; set; }
    public bool Purple { get; set; }
}

/// <summary>
/// JSON を source generator で扱う（リフレクション非依存）。現在は全構成 <c>PublishTrimmed=false</c>
/// （WinUI/Win2D はトリミング不可）だが、将来の構成変更にも安全なように維持する。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(SessionState))]
[JsonSerializable(typeof(FilterState))]
internal partial class AppSettingsJsonContext : JsonSerializerContext
{
}
