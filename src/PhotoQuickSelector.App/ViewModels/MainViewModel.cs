using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using PhotoQuickSelector.Core;
using Windows.UI;

namespace PhotoQuickSelector_App.ViewModels;

/// <summary>
/// メイン画面のビューモデル。フォルダ読み込み（メタデータ並列抽出＋評価のマージ）と
/// 右ペインのサムネイル一覧、およびアプリ設定（最近/お気に入り）を管理する。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private MetadataStore? _store;

    /// <summary>
    /// 評価データファイル（sqlite）をまだ作成していないフォルダで、最初の評価操作時に
    /// 作成可否を確認する非同期コールバック（OK=true）。View（<see cref="MainPage"/>）が
    /// ContentDialog を出して登録する。VM は XamlRoot を持たないためコールバックで委譲する。
    /// </summary>
    public Func<Task<bool>>? ConfirmCreateAsync { get; set; }

    /// <summary>アプリ設定（最近フォルダ・お気に入り・左ペイン状態）。</summary>
    public AppSettings Settings { get; } = AppSettings.Load();

    /// <summary>読み込んだ全写真（恒久。サムネイル等の状態を保持する）。</summary>
    public ObservableCollection<PhotoItemViewModel> AllPhotos { get; } = new();

    /// <summary>絞り込み結果（<see cref="AllPhotos"/> から <see cref="Filter"/> を通した表示用ビュー）。</summary>
    public ObservableCollection<PhotoItemViewModel> Photos { get; } = new();

    /// <summary>
    /// 複数選択（一括評価の対象）の集合。焦点（<see cref="FocusedPhoto"/>）とは独立で 0..N 枚を保持する。
    /// 各メンバーは <see cref="PhotoItemViewModel.IsInSelection"/> も true になる。
    /// </summary>
    public ObservableCollection<PhotoItemViewModel> SelectedPhotos { get; } = new();

    /// <summary>Shift+←/→ レンジ選択の起点（軸）。</summary>
    private PhotoItemViewModel? _selectionPivot;

    /// <summary>
    /// 複数選択メソッドが焦点（<see cref="FocusedPhoto"/>）を動かす間 true。立っている間は
    /// <see cref="OnFocusedPhotoChanged(PhotoItemViewModel?, PhotoItemViewModel?)"/> が選択集合を
    /// リセットしないようにする（素の焦点移動・マウス選択だけが集合をクリアする）。
    /// </summary>
    private bool _managingSelection;

    /// <summary>絞り込み条件（SPEC §3-4）。変更で <see cref="ApplyFilter"/> を再実行する。</summary>
    public FilterViewModel Filter { get; } = new();

    /// <summary>フィルタフライアウトの件数表示 "絞込件数 / 全件数"。</summary>
    public string FilteredCountText => $"{Photos.Count} / {AllPhotos.Count}";

    // === 空状態（グリッドに写真を出せないとき）===

    /// <summary>
    /// グリッドが空になる理由。<see cref="Controls.EmptyStateView"/> がアイコン＋1 行で示す。
    /// 読み込み中は確定していないので出さない（ちらつき防止）。
    /// </summary>
    public EmptyStateKind EmptyState
    {
        get
        {
            if (IsLoading) return EmptyStateKind.None;
            if (string.IsNullOrEmpty(CurrentFolder)) return EmptyStateKind.NoFolder;
            if (AllPhotos.Count == 0) return EmptyStateKind.NoPhotos;
            if (Photos.Count == 0) return EmptyStateKind.FilteredOut;
            return EmptyStateKind.None;
        }
    }

    /// <summary>空状態パネルの表示。</summary>
    public Visibility EmptyStateVisibility =>
        EmptyState == EmptyStateKind.None ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>空状態のグリフ（Segoe Fluent Icons）。</summary>
    public string EmptyStateGlyph => EmptyState switch
    {
        EmptyStateKind.NoFolder => "", // Folder
        EmptyStateKind.NoPhotos => "", // Photo
        _ => "",                       // Filter
    };

    /// <summary>
    /// グリフに重ねる斜線の表示。「〜が無い」ケースだけ引く
    /// （<see cref="EmptyStateKind.NoFolder"/> は不在ではなく次の操作の案内なので引かない）。
    /// </summary>
    public Visibility EmptyStateSlashVisibility =>
        EmptyState is EmptyStateKind.NoPhotos or EmptyStateKind.FilteredOut
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>空状態の説明文（1 行）。件数・条件はフィルタボタンと重複するため出さない。</summary>
    public string EmptyStateMessage => EmptyState switch
    {
        EmptyStateKind.NoFolder => Loc.Get("Empty_NoFolder"),
        EmptyStateKind.NoPhotos => Loc.Get("Empty_NoPhotos"),
        EmptyStateKind.FilteredOut => Loc.Get("Empty_FilteredOut"),
        _ => "",
    };

    // フィルタボタンの状態色。テーマは Dark 固定（MainWindow の RootGrid）なのでリテラル指定
    // （PhotoItemViewModel の評価色と同じ流儀。ThemeResource は RootGrid スコープにあり VM から引けない）。
    private static readonly Brush FilterInactiveBrush = new SolidColorBrush(Colors.White);
    private static readonly Brush FilterActiveBrush =
        new SolidColorBrush(Color.FromArgb(0xFF, 0x99, 0xE4, 0xFF)); // アクセント文字色より明るい水色
    private static readonly Brush FilterEmptyBrush =
        new SolidColorBrush(Color.FromArgb(0xFF, 0xFC, 0xE1, 0x00)); // SystemFillColorCaution(Dark)

    /// <summary>
    /// フィルタボタン（アイコン＋件数）の文字色。絞り込みが効いているかを一目で判るようにする。
    /// 白＝絞り込みなし／アクセント＝絞り込み中／注意色＝絞り込み中かつ 0 件。
    /// プレビュー中（フィルムストリップ）でもステータスバーは出ているので、そこでも状態が判る。
    /// </summary>
    public Brush FilterIndicatorBrush
    {
        get
        {
            if (!Filter.Model.Enabled || !Filter.Model.HasConditions) return FilterInactiveBrush;
            return Photos.Count == 0 && AllPhotos.Count > 0 ? FilterEmptyBrush : FilterActiveBrush;
        }
    }

    /// <summary>
    /// 枚数・絞り込み状態に依存する表示（件数／空状態／フィルタボタンの色）をまとめて更新する。
    /// 件数が変わり得る箇所（フォルダ読み込み・絞り込み・読み込み状態の変化）から呼ぶ。
    /// </summary>
    private void NotifyPhotoCountChanged()
    {
        OnPropertyChanged(nameof(FilteredCountText));
        OnPropertyChanged(nameof(EmptyState));
        OnPropertyChanged(nameof(EmptyStateVisibility));
        OnPropertyChanged(nameof(EmptyStateGlyph));
        OnPropertyChanged(nameof(EmptyStateSlashVisibility));
        OnPropertyChanged(nameof(EmptyStateMessage));
        OnPropertyChanged(nameof(FilterIndicatorBrush));
    }

    /// <summary>左ペイン上部「お気に入り」一覧（<see cref="AppSettings.Favorites"/> の投影）。</summary>
    public ObservableCollection<FolderShortcut> Favorites { get; } = new();

    /// <summary>左ペイン上部「最近開いたフォルダ」一覧（<see cref="AppSettings.RecentFolders"/> の投影）。</summary>
    public ObservableCollection<FolderShortcut> RecentFolders { get; } = new();

    public MainViewModel()
    {
        RebuildShortcuts();
        Filter.Changed += (_, _) => ApplyFilter();
        // 旧設定（ShowInfoOverlay・bool）からの移行: OverlayKind が未設定（null）なら旧値を引き継ぐ。
        OverlayKind = Settings.OverlayKind ?? (Settings.ShowInfoOverlay ? InfoOverlayKind.Full : InfoOverlayKind.Off);
        BadgeTransient = Settings.BadgeTransient;
        FullTransient = Settings.FullTransient;
        GridKind = Settings.GridKind;
        GridReference = Settings.GridReference;
        SharpnessMode = Settings.SharpnessMode;
        SharpnessTileSize = AppSettings.NormalizeSharpnessTileSize(Settings.SharpnessTileSize);
    }

    /// <summary>
    /// <see cref="AllPhotos"/> を <see cref="Filter"/> に通して <see cref="Photos"/> を作り直す。
    /// 絞り込み後もフォーカス中の写真が結果に残っていれば選択を維持する（SPEC §3-4）。
    /// </summary>
    public void ApplyFilter()
    {
        Photos.Clear();
        foreach (var item in AllPhotos)
            if (Filter.Model.Matches(item.Eval))
                Photos.Add(item);

        NotifyPhotoCountChanged();

        // 焦点と選択集合を絞り込み結果に合わせて調停する（集合は素の焦点移動で消えないようガード ON で）。
        _managingSelection = true;
        try
        {
            // アンカー（最後に焦点だった写真）が結果に残っていれば焦点を復元、外れていれば焦点解除。
            // アンカー自体は保持し続け、再び結果に入れば次回ここで復元される。
            FocusedPhoto = (_focusAnchor != null && Photos.Contains(_focusAnchor))
                ? _focusAnchor : null;

            // 絞り込みで結果から外れたメンバーは選択集合からも外す（残ったメンバーは維持）。
            for (int i = SelectedPhotos.Count - 1; i >= 0; i--)
            {
                if (!Photos.Contains(SelectedPhotos[i]))
                {
                    SelectedPhotos[i].IsInSelection = false;
                    SelectedPhotos.RemoveAt(i);
                }
            }
            if (SelectedPhotos.Count == 0) _selectionPivot = null;
        }
        finally { _managingSelection = false; }
    }

    // === Reject 移動（採用フラグなし＆未評価をフォルダ配下の Reject サブフォルダへ） ===

    /// <summary>Reject 移動の対象（採用フラグなし＆未評価）。UI フィルタ非依存で全件から抽出する。</summary>
    public IReadOnlyList<PhotoItemViewModel> GetRejectTargets()
        => AllPhotos.Where(p => RejectMove.IsRejectTarget(p.Eval)).ToList();

    /// <summary>Reject サブフォルダの絶対パス（現在フォルダ配下）。</summary>
    public string RejectFolderPath
        => Path.Combine(CurrentFolder ?? "", RejectMove.RejectFolderName);

    /// <summary>
    /// 移動対象のうち、Reject フォルダに既に同名（拡張子込み）ファイルが存在するものを列挙する。
    /// Reject フォルダ未作成なら衝突なし。
    /// </summary>
    public IReadOnlyList<string> FindRejectCollisions(IEnumerable<PhotoItemViewModel> targets)
        => FindCollisions(RejectFolderPath, targets);

    /// <summary>
    /// 移動対象のうち、<paramref name="destDir"/> に既に同名（拡張子込み）ファイルが存在するものを
    /// 列挙する。<paramref name="destDir"/> 未作成なら衝突なし。Reject 移動／ファイル移動の双方から使う。
    /// </summary>
    public IReadOnlyList<string> FindCollisions(string destDir, IEnumerable<PhotoItemViewModel> targets)
    {
        if (!Directory.Exists(destDir)) return Array.Empty<string>();
        return targets
            .Select(t => t.FileName)
            .Where(name => File.Exists(Path.Combine(destDir, name)))
            .ToList();
    }

    /// <summary>移動対象から Reject 移動バッチ本文を生成する。</summary>
    public string BuildRejectBatchText(IReadOnlyList<PhotoItemViewModel> targets, string generatedAt)
        => RejectMove.BuildBatch(
            CurrentFolder ?? "",
            generatedAt,
            targets.Count,
            AllPhotos.Count,
            targets.Select(p => p.FileName));

    /// <summary>Reject 移動の実行結果。</summary>
    public sealed record RejectRunResult(
        bool Success, int ExitCode, string BatPath, string LogPath, int TargetCount);

    /// <summary>
    /// Reject フォルダを作成（既存なら再利用）して bat を保存し、cmd 経由で実行する。
    /// ログは <c>Reject_yyyyMMddHHmmss.log</c> へリダイレクトする。実行後はフォルダを再読込し、
    /// 移動済みの写真を一覧から除く。
    /// </summary>
    public async Task<RejectRunResult> RunRejectBatchAsync(
        string batText, string timestamp, int targetCount)
    {
        var (success, exitCode, batPath, logPath) =
            await SaveAndRunBatchAsync(RejectFolderPath, batText, $"Reject_{timestamp}");

        // 移動でフォルダ内容が変わったので再読込（移動済みは一覧から消える）。
        var folder = CurrentFolder;
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            await LoadFolderAsync(folder);

        return new RejectRunResult(success, exitCode, batPath, logPath, targetCount);
    }

    /// <summary>
    /// bat をファイルへ保存（UTF-8・BOM なし）して <c>cmd /c</c> で実行し、標準出力/エラーを
    /// <c>{batBaseName}.log</c> へリダイレクトする。Reject 移動／リネームコピー／ファイル移動の
    /// 3 系統で共通の下位処理（bat・ログの保存先・作業ディレクトリの意味づけは呼び出し側の責務）。
    /// </summary>
    /// <param name="destDir">bat・ログの保存先兼作業ディレクトリ（存在しなければ作成）。</param>
    /// <param name="batText">bat 本文。</param>
    /// <param name="batBaseName">拡張子を除いた bat/ログのファイル名（例: <c>Reject_20260621120000</c>）。</param>
    private static async Task<(bool Success, int ExitCode, string BatPath, string LogPath)> SaveAndRunBatchAsync(
        string destDir, string batText, string batBaseName)
    {
        Directory.CreateDirectory(destDir);   // 冪等（既存フォルダはそのまま利用）

        var batPath = Path.Combine(destDir, $"{batBaseName}.bat");
        var logPath = Path.Combine(destDir, $"{batBaseName}.log");

        // UTF-8（BOM なし）で保存。bat 先頭の chcp 65001 と整合し、日本語ファイル名にも対応。
        await File.WriteAllTextAsync(batPath, batText, new UTF8Encoding(false));

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            // bat の実行とログ出力。最初の引用符で外側の囲みを剥がす cmd の作法に合わせる。
            Arguments = $"/c \"\"{batPath}\" > \"{logPath}\" 2>&1\"",
            WorkingDirectory = destDir,   // bat 内の相対パス（FROMDIR=.. / TODIR=. 等）の基準
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        int exitCode = -1;
        using (var process = Process.Start(psi))
        {
            if (process != null)
            {
                await process.WaitForExitAsync();
                exitCode = process.ExitCode;
            }
        }

        return (exitCode == 0, exitCode, batPath, logPath);
    }

    // === リネームコピー（絞込結果を任意の宛先へリネームしながらコピー） ===

    /// <summary>リネームコピーの対象（絞込結果＝現在表示中の写真）。</summary>
    public IReadOnlyList<PhotoItemViewModel> GetCopyTargets() => Photos.ToList();

    private static IReadOnlyList<CopyRename.RenameContext> ToContexts(
        IEnumerable<PhotoItemViewModel> items)
        => items.Select(p => new CopyRename.RenameContext(
            p.FileName,
            p.Meta.TakenDateTimeOffset == DateTimeOffset.MinValue
                ? null : p.Meta.TakenDateTimeOffset)).ToList();

    /// <summary>
    /// テンプレートを各対象に適用した「元名 → 新ベース名」の一覧。UI のライブプレビュー用。
    /// </summary>
    public IReadOnlyList<(string SourceName, string NewBase)> PreviewCopyNames(
        string template, IReadOnlyList<PhotoItemViewModel> items)
        => CopyRename.ResolveAll(
            template, Path.GetFileName(CurrentFolder ?? ""), ToContexts(items), out _);

    /// <summary>テンプレート適用後に新ベース名が衝突する（同名になる）ものを列挙する。</summary>
    public IReadOnlyList<string> FindCopyNameDuplicates(
        string template, IReadOnlyList<PhotoItemViewModel> items)
    {
        CopyRename.ResolveAll(
            template, Path.GetFileName(CurrentFolder ?? ""), ToContexts(items), out var dups);
        return dups;
    }

    /// <summary>リネームコピーのバッチ本文を生成する。</summary>
    public string BuildCopyRenameBatchText(
        string destDir, string template, CopyRename.OnExist policy,
        IReadOnlyList<PhotoItemViewModel> items, string generatedAt)
        => CopyRename.BuildBatch(
            CurrentFolder ?? "", destDir, template, policy, generatedAt, ToContexts(items));

    /// <summary>リネームコピーの実行結果。</summary>
    public sealed record CopyRunResult(
        bool Success, int ExitCode, string BatPath, string LogPath, int TargetCount);

    /// <summary>
    /// 宛先フォルダを作成（既存なら再利用）して bat を保存し、cmd 経由で実行する。
    /// bat・ログともに宛先フォルダ直下（<c>CopyRename_yyyyMMddHHmmss.bat/.log</c>）。
    /// コピーは元フォルダを変更しないので一覧の再読込は行わない。
    /// </summary>
    public async Task<CopyRunResult> RunCopyRenameBatchAsync(
        string batText, string destDir, string timestamp, int targetCount)
    {
        var (success, exitCode, batPath, logPath) =
            await SaveAndRunBatchAsync(destDir, batText, $"CopyRename_{timestamp}");
        return new CopyRunResult(success, exitCode, batPath, logPath, targetCount);
    }

    // === ファイル移動（絞込結果を任意の宛先へ） ===

    /// <summary>
    /// 「ファイルを移動」で最後に指定した移動先。アプリ起動中だけ保持する（永続化しない＝
    /// 再起動後の初期値は表示中フォルダに戻る）。<see cref="LastCopyDestination"/> とは別枠
    /// （コピー先と移動先は別の操作なので混同しない）。OK（バッチ生成）時にのみ更新する。
    /// </summary>
    public string? LastMoveDestination { get; set; }

    /// <summary>ファイル移動の対象（絞込結果＝現在表示中の写真）。</summary>
    public IReadOnlyList<PhotoItemViewModel> GetMoveTargets() => Photos.ToList();

    /// <summary>移動対象からファイル移動バッチ本文を生成する。</summary>
    public string BuildFileMoveBatchText(
        string destDir, IReadOnlyList<PhotoItemViewModel> targets, string generatedAt)
        => FileMove.BuildBatch(
            CurrentFolder ?? "", destDir, generatedAt, targets.Count, AllPhotos.Count,
            Filter.Model.DescribeConditions(), targets.Select(p => p.FileName));

    /// <summary>ファイル移動の実行結果。</summary>
    public sealed record MoveRunResult(
        bool Success, int ExitCode, string BatPath, string LogPath, int TargetCount);

    /// <summary>
    /// 移動先フォルダを作成（既存なら再利用）して bat を保存し、cmd 経由で実行する。
    /// bat・ログともに移動先フォルダ直下（<c>Move_yyyyMMddHHmmss.bat/.log</c>）。
    /// 移動元フォルダの内容が変わるため、実行後は表示中フォルダを再読込する
    /// （<see cref="RunRejectBatchAsync"/> と同じく移動済みの写真は一覧から消える）。
    /// </summary>
    public async Task<MoveRunResult> RunFileMoveBatchAsync(
        string batText, string destDir, string timestamp, int targetCount)
    {
        var (success, exitCode, batPath, logPath) =
            await SaveAndRunBatchAsync(destDir, batText, $"Move_{timestamp}");

        var folder = CurrentFolder;
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
            await LoadFolderAsync(folder);

        return new MoveRunResult(success, exitCode, batPath, logPath, targetCount);
    }

    /// <summary>設定の最近/お気に入りから表示用コレクションを作り直す。</summary>
    private void RebuildShortcuts()
    {
        Favorites.Clear();
        foreach (var path in Settings.Favorites)
            Favorites.Add(new FolderShortcut(path));

        RecentFolders.Clear();
        foreach (var path in Settings.RecentFolders)
            RecentFolders.Add(new FolderShortcut(path));
    }

    /// <summary>
    /// true の間 <see cref="CaptureSession"/> を no-op にする。membench（Debug 限定の自動ベンチマーク
    /// モード。<see cref="MemBenchConfig"/>）が実行時に開くベンチ用フォルダで、ユーザーの「前回開いていた
    /// フォルダ」設定を上書きしないためのガード。Debug 専用の用途だが、#if を散らかすほどでもないため
    /// 常設のプロパティにしてある。
    /// </summary>
    public bool SuppressSessionCapture { get; set; }

    /// <summary>
    /// 現在のセッション（開いていたフォルダ・選択ファイル・表示モード・フィルタ）を
    /// <see cref="Settings"/> へ書き出す（実保存は終了時の <c>Settings.Save()</c> で一括）。
    /// </summary>
    public void CaptureSession()
    {
        if (SuppressSessionCapture) return;

        Settings.LastSession = new SessionState
        {
            FolderPath = CurrentFolder,
            SelectedFileName = FocusedPhoto?.FileName,
            IsPreviewMode = IsPreviewMode,
            Filter = Filter.CaptureState(),
        };
    }

    public bool IsFavorite(string path) => Settings.IsFavorite(path);

    /// <summary>お気に入りの登録/解除を切り替え、即時保存する。</summary>
    public void ToggleFavorite(string path)
    {
        if (Settings.IsFavorite(path)) Settings.RemoveFavorite(path);
        else Settings.AddFavorite(path);
        Settings.Save();
        RebuildShortcuts();
    }

    public void RemoveFavorite(string path)
    {
        Settings.RemoveFavorite(path);
        Settings.Save();
        RebuildShortcuts();
    }

    public void RemoveRecentFolder(string path)
    {
        Settings.RecentFolders.RemoveAll(
            p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Settings.Save();
        RebuildShortcuts();
    }

    [ObservableProperty]
    public partial string StatusText { get; set; } = Loc.Get("Status_Initial");

    /// <summary>
    /// パス表示モード時の親ディレクトリ部（末尾セパレータなし）。<see cref="StatusPathTail"/> が
    /// 空ならメッセージ表示モード（<see cref="StatusText"/> をそのまま表示）。
    /// </summary>
    [ObservableProperty]
    public partial string StatusPathHead { get; set; } = "";

    /// <summary>
    /// パス表示モード時の「セパレータ＋末尾フォルダ名」（例 `\20260228`）。末尾省略の対象から外し、
    /// 常に全体表示することで幅が狭くても一番重要な末尾フォルダ名が見切れないようにする。
    /// </summary>
    [ObservableProperty]
    public partial string StatusPathTail { get; set; } = "";

    public Visibility StatusPathVisibility => StatusPathTail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StatusMessageVisibility => StatusPathTail.Length > 0 ? Visibility.Collapsed : Visibility.Visible;

    partial void OnStatusPathTailChanged(string value)
    {
        OnPropertyChanged(nameof(StatusPathVisibility));
        OnPropertyChanged(nameof(StatusMessageVisibility));
    }

    // メッセージ系（読み込み中/エラー等）の代入はここでパスモードを解除する。
    // SetStatusPath 内の StatusText 代入も本ハンドラを通るが、直後に head/tail を再設定するため問題ない。
    partial void OnStatusTextChanged(string value)
    {
        StatusPathHead = "";
        StatusPathTail = "";
    }

    /// <summary>
    /// ステータスバーへフォルダパスを表示する。末尾フォルダ名（tail）を末尾省略の対象から外すため
    /// head/tail に分割して保持する（<see cref="StatusPathHead"/>/<see cref="StatusPathTail"/>）。
    /// </summary>
    private void SetStatusPath(string folderPath)
    {
        StatusText = folderPath; // ツールチップ全文＋フォールバック表示用。この代入で head/tail は一旦クリアされる。

        var trimmed = Path.TrimEndingDirectorySeparator(folderPath);
        var name = Path.GetFileName(trimmed);
        // ルート（例 `D:\`）や、セパレータを含まない裸の名前（範囲外スライスになる）は単一表示のまま
        if (string.IsNullOrEmpty(name) || trimmed.Length <= name.Length) return;

        StatusPathTail = Path.DirectorySeparatorChar + name;
        StatusPathHead = trimmed[..^(name.Length + 1)]; // name とその直前のセパレータを除去（末尾セパレータなし）
    }

    [ObservableProperty]
    public partial string? CurrentFolder { get; set; }

    // 空状態はフォルダ有無・読み込み中かで変わるため、両者の変化で表示を更新する。
    partial void OnCurrentFolderChanged(string? value) => NotifyPhotoCountChanged();

    /// <summary>
    /// 「リネームしてコピー」で最後に指定したコピー先。アプリ起動中だけ保持する（永続化しない＝
    /// 再起動後の初期値は表示中フォルダに戻る）。OK（バッチ生成）時にのみ更新する。
    /// </summary>
    public string? LastCopyDestination { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    partial void OnIsLoadingChanged(bool value) => NotifyPhotoCountChanged();

    /// <summary>
    /// 焦点の写真（常に 1 枚。プレビュー表示・通常評価・ステータスバー・セッション復元を駆動）。
    /// 複数選択（一括評価の対象）の集合は <see cref="SelectedPhotos"/> を参照。
    /// </summary>
    [ObservableProperty]
    public partial PhotoItemViewModel? FocusedPhoto { get; set; }

    /// <summary>
    /// 最後に「実際に焦点だった」写真。絞り込みで <see cref="FocusedPhoto"/> が null になっても保持し、
    /// 再び結果に入れば焦点を復元する／外れている間の前後移動の基準にする。
    /// </summary>
    private PhotoItemViewModel? _focusAnchor;

    /// <summary>ステータスバーのメタ情報パネル表示（写真選択時のみ）。</summary>
    public Visibility PhotoInfoVisibility =>
        FocusedPhoto != null ? Visibility.Visible : Visibility.Collapsed;

    partial void OnFocusedPhotoChanged(PhotoItemViewModel? value) =>
        OnPropertyChanged(nameof(PhotoInfoVisibility));

    // 旧／新セルの焦点フラグを更新（フィルムストリップのディミング＋アクセント外枠の駆動）。
    partial void OnFocusedPhotoChanged(PhotoItemViewModel? oldValue, PhotoItemViewModel? newValue)
    {
        if (oldValue != null) oldValue.IsFocused = false;
        if (newValue != null)
        {
            newValue.IsFocused = true;
            _focusAnchor = newValue;  // 絞り込みで外れても保持する（再表示時の復元／外れ中の移動基準）
        }

        // 素の焦点移動（マウス選択・集合が空の前後移動・入場/読込）は選択集合をリセットする。
        // 複数選択メソッドが焦点を動かすときは _managingSelection を立てるのでここは素通り。
        if (!_managingSelection) ClearSelection();
    }

    // --- プレビュー画面（右ペインのサムネイル一覧 ⇄ 大画面プレビュー切替） ---

    [ObservableProperty]
    public partial bool IsPreviewMode { get; set; }

    /// <summary>構図グリッドの種類（SPEC §3-6 / G キーで巡回）。変更で Settings へ反映し再描画を促す。</summary>
    [ObservableProperty]
    public partial GridOverlayKind GridKind { get; set; }

    partial void OnGridKindChanged(GridOverlayKind value) =>
        Settings.GridKind = value;  // in-memory。実保存は終了時の Settings.Save() で一括。

    /// <summary>構図グリッドを描く基準（画像 / Canvas。Shift+G で切替）。</summary>
    [ObservableProperty]
    public partial GridOverlayReference GridReference { get; set; }

    partial void OnGridReferenceChanged(GridOverlayReference value) =>
        Settings.GridReference = value;

    /// <summary>構図グリッドの種類を巡回する（None→十字→三分割→正方形→None）。G キーとメニューから共用。</summary>
    public void CycleGridKind() =>
        GridKind = GridKind switch
        {
            GridOverlayKind.None => GridOverlayKind.CenterCross,
            GridOverlayKind.CenterCross => GridOverlayKind.RuleOfThirds,
            GridOverlayKind.RuleOfThirds => GridOverlayKind.Square,
            _ => GridOverlayKind.None,
        };

    /// <summary>構図グリッドの基準を切替する（画像 ⇄ Canvas）。Shift+G キーとメニューから共用。</summary>
    public void ToggleGridReference() =>
        GridReference = GridReference == GridOverlayReference.Image
            ? GridOverlayReference.Canvas
            : GridOverlayReference.Image;

    /// <summary>正方形グリッドの短辺分割数 N（設定値。Core/UI 非依存ロジックから参照）。</summary>
    public int GridSquareDivisions => Settings.GridSquareDivisions;

    /// <summary>鮮鋭度スコア表示モード（None/Compact/Tenengrad/All。S キーで巡回）。</summary>
    [ObservableProperty]
    public partial SharpnessMode SharpnessMode { get; set; }

    partial void OnSharpnessModeChanged(SharpnessMode value)
    {
        Settings.SharpnessMode = value;  // in-memory。実保存は終了時の Settings.Save() で一括。
        OnPropertyChanged(nameof(SharpnessVisibility));
        OnPropertyChanged(nameof(SharpnessExtrasVisibility));
        OnPropertyChanged(nameof(SharpnessCompactVisibility));
        OnPropertyChanged(nameof(SharpnessBasicVisibility));
    }

    /// <summary>
    /// 鮮鋭度解析のタイル一辺 px（<see cref="AppSettings.SharpnessTileSizeChoices"/> のいずれか）。メニュー（ハンバーガー／
    /// メイン画像の右クリック）と設定ダイアログの共通の書き込み先。プレビューは変更通知を受けて再計算する。
    /// </summary>
    [ObservableProperty]
    public partial int SharpnessTileSize { get; set; }

    partial void OnSharpnessTileSizeChanged(int value) =>
        Settings.SharpnessTileSize = value;  // in-memory。実保存は終了時の Settings.Save()（設定ダイアログ経由なら保存時）。

    /// <summary>鮮鋭度スコア表示モードを巡回する（None→コンパクト→基本→全手法→None）。S キーとメニューから共用。</summary>
    public void CycleSharpnessMode() =>
        SharpnessMode = SharpnessMode switch
        {
            SharpnessMode.None => SharpnessMode.Compact,
            SharpnessMode.Compact => SharpnessMode.Tenengrad,
            SharpnessMode.Tenengrad => SharpnessMode.All,
            _ => SharpnessMode.None,
        };

    /// <summary>鮮鋭度表示（Tenengrad 行を含む）の表示可否。None 以外で表示。</summary>
    public Visibility SharpnessVisibility =>
        SharpnessMode != SharpnessMode.None ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>鮮鋭度の比較 4 手法（全手法モードのみの追加行）の表示可否。</summary>
    public Visibility SharpnessExtrasVisibility =>
        SharpnessMode == SharpnessMode.All ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>鮮鋭度のコンパクト表示（見出し・注記なしの4行のみ）の表示可否。<see cref="SharpnessMode.Compact"/> のみ。</summary>
    public Visibility SharpnessCompactVisibility =>
        SharpnessMode == SharpnessMode.Compact ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>鮮鋭度の基本表示（既存の SharpnessText/SubjectRegionText 行）の表示可否。
    /// Tenengrad・全手法のみ（Compact は専用の <see cref="SharpnessCompactVisibility"/> 側で表示）。</summary>
    public Visibility SharpnessBasicVisibility =>
        SharpnessMode is SharpnessMode.Tenengrad or SharpnessMode.All ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// フルパスから写真 VM を引く辞書（<see cref="AllPhotos"/> と同じ寿命）。プレビューの鮮鋭度計算
    /// （<c>PreviewControl.Sharpness.cs</c>）がデコード完了フック等でパスから対応する VM を安価に
    /// 探すために使う。<see cref="LoadFolderAsync"/> が <see cref="AllPhotos"/> と同時に作り直す。
    /// **読み手はデコードのワーカースレッド**（<see cref="TryGetPhotoByPath"/>）なので、UI スレッド側は
    /// この辞書を in-place で書き換えず、作り終えた新しい辞書への参照差し替えだけを行う
    /// （Dictionary は読み書き同時アクセスで例外・破損し得るため。参照の代入は原子的）。
    /// </summary>
    private volatile Dictionary<string, PhotoItemViewModel> _photosByPath =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>フルパスから写真 VM を引く。フォルダ切替で消えた古いパスは false。</summary>
    public bool TryGetPhotoByPath(string path, out PhotoItemViewModel vm) =>
        _photosByPath.TryGetValue(path, out vm!);

    /// <summary>プレビュー情報オーバーレイの種類（評価バッジ／詳細情報／オフ。I キーで巡回）。</summary>
    [ObservableProperty]
    public partial InfoOverlayKind OverlayKind { get; set; }

    /// <summary>評価バッジの表示タイミング（false=常時表示 / true=切替時のみ）。種類ごとに独立して記憶する。</summary>
    [ObservableProperty]
    public partial bool BadgeTransient { get; set; }

    /// <summary>詳細情報の表示タイミング（false=常時表示 / true=切替時のみ）。種類ごとに独立して記憶する。</summary>
    [ObservableProperty]
    public partial bool FullTransient { get; set; }

    /// <summary>現在選択中のオーバーレイ種類の表示タイミング（true=切替時のみ）。Off のときは常に false（無効扱い）。
    /// メニューのチェック表示・プレビューのフェード判定が参照する。Shift+I／メニューは「選択中の種類」に作用する。</summary>
    public bool CurrentOverlayTransient => OverlayKind switch
    {
        InfoOverlayKind.Badge => BadgeTransient,
        InfoOverlayKind.Full => FullTransient,
        _ => false,
    };

    /// <summary>情報オーバーレイが表示中か（Off でない）。メニューのタイミング項目の活性判定に使う。</summary>
    public bool IsOverlayOn => OverlayKind != InfoOverlayKind.Off;

    /// <summary>詳細情報オーバーレイ（<see cref="Controls.PreviewControl"/> の InfoOverlay）の表示可否。</summary>
    public Visibility InfoOverlayVisibility =>
        OverlayKind == InfoOverlayKind.Full ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>評価バッジオーバーレイ（<see cref="Controls.PreviewControl"/> の RatingBadge）の表示可否。</summary>
    public Visibility RatingBadgeVisibility =>
        OverlayKind == InfoOverlayKind.Badge ? Visibility.Visible : Visibility.Collapsed;

    partial void OnOverlayKindChanged(InfoOverlayKind value)
    {
        Settings.OverlayKind = value;  // in-memory。実保存は終了時の Settings.Save() で一括。
        OnPropertyChanged(nameof(InfoOverlayVisibility));
        OnPropertyChanged(nameof(RatingBadgeVisibility));
        OnPropertyChanged(nameof(CurrentOverlayTransient));  // 種類切替でタイミング表示が変わる
        OnPropertyChanged(nameof(IsOverlayOn));
    }

    partial void OnBadgeTransientChanged(bool value)
    {
        Settings.BadgeTransient = value;  // in-memory。実保存は終了時の Settings.Save() で一括。
        if (OverlayKind == InfoOverlayKind.Badge) OnPropertyChanged(nameof(CurrentOverlayTransient));
    }

    partial void OnFullTransientChanged(bool value)
    {
        Settings.FullTransient = value;  // in-memory。実保存は終了時の Settings.Save() で一括。
        if (OverlayKind == InfoOverlayKind.Full) OnPropertyChanged(nameof(CurrentOverlayTransient));
    }

    /// <summary>情報オーバーレイの種類を巡回する（評価バッジ→詳細情報→オフ→評価バッジ…）。I キーとメニューから共用。</summary>
    public void CycleOverlayKind() =>
        OverlayKind = OverlayKind switch
        {
            InfoOverlayKind.Badge => InfoOverlayKind.Full,
            InfoOverlayKind.Full => InfoOverlayKind.Off,
            _ => InfoOverlayKind.Badge,
        };

    /// <summary>選択中のオーバーレイ種類の表示タイミングを切替える（常時表示 ⇄ 切替時のみ）。
    /// オフのときは何もしない。Shift+I キーとメニューから共用。</summary>
    public void ToggleOverlayTiming()
    {
        switch (OverlayKind)
        {
            case InfoOverlayKind.Badge: BadgeTransient = !BadgeTransient; break;
            case InfoOverlayKind.Full: FullTransient = !FullTransient; break;
            // Off: 選択中のオーバーレイが無いので何もしない。
        }
    }

    /// <summary>選択中のオーバーレイ種類の表示タイミングを指定値にする（メニューの「常時表示／切替時のみ」から）。
    /// オフのときは何もしない（メニュー側で無効化されている）。</summary>
    public void SetCurrentOverlayTransient(bool transient)
    {
        switch (OverlayKind)
        {
            case InfoOverlayKind.Badge: BadgeTransient = transient; break;
            case InfoOverlayKind.Full: FullTransient = transient; break;
        }
    }

    public Visibility ThumbnailVisibility => IsPreviewMode ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PreviewVisibility => IsPreviewMode ? Visibility.Visible : Visibility.Collapsed;

    partial void OnIsPreviewModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ThumbnailVisibility));
        OnPropertyChanged(nameof(PreviewVisibility));
        OnPropertyChanged(nameof(ZoomVisibility));
    }

    /// <summary>プレビューの現在倍率（物理px / 画像px ＝ <c>PreviewViewport.DeviceScale</c>）。
    /// プレビュー側がズーム/パン/ロードのたびに更新する。ピクセル等倍で 1.0（＝100%）。</summary>
    [ObservableProperty]
    public partial double ZoomScale { get; set; } = 1.0;

    /// <summary>ステータスバーに出す倍率テキスト（ピクセル等倍＝100%）。</summary>
    public string ZoomText => $"{ZoomScale * 100:0}%";

    /// <summary>倍率表示はプレビュー時のみ。</summary>
    public Visibility ZoomVisibility =>
        IsPreviewMode ? Visibility.Visible : Visibility.Collapsed;

    partial void OnZoomScaleChanged(double value) => OnPropertyChanged(nameof(ZoomText));

    /// <summary>サムネイルをダブルクリック等でプレビュー（大画面）へ遷移する。</summary>
    public void EnterPreview()
    {
        if (FocusedPhoto == null && Photos.Count > 0)
            FocusedPhoto = Photos[0];
        if (FocusedPhoto == null) return;
        IsPreviewMode = true;
        MemoryLog.Current.Note("preview-enter");
    }

    /// <summary>プレビューからサムネイル一覧へ戻る（フィルムストリップのダブルクリック。Esc では抜けない）。</summary>
    public void ExitPreview()
    {
        IsPreviewMode = false;
        MemoryLog.Current.Note("preview-exit");
    }

    /// <summary>
    /// 次の写真へ。選択集合があるときはメンバー内で焦点を進める／無いときは絞込ビュー内で前後移動。
    /// 複数枚あるとき末尾はそのまま。
    /// </summary>
    public void MoveNext()
    {
        if (SelectedPhotos.Count > 0) MoveFocusWithinSelection(1);
        else MoveFocus(1);
    }

    /// <summary>前の写真へ。選択集合があるときはメンバー内で焦点を戻す。先頭はそのまま。</summary>
    public void MovePrevious()
    {
        if (SelectedPhotos.Count > 0) MoveFocusWithinSelection(-1);
        else MoveFocus(-1);
    }

    /// <summary>素の焦点移動（選択集合なし）。絞込ビュー内 or アンカー基準で前後の可視写真へ。</summary>
    private void MoveFocus(int delta)
    {
        if (Photos.Count == 0) return;

        // 通常: 焦点の写真を基準に絞込ビュー内で前後移動。
        if (FocusedPhoto != null)
        {
            int index = Photos.IndexOf(FocusedPhoto);
            if (index < 0) return;
            int next = Math.Clamp(index + delta, 0, Photos.Count - 1);
            if (next != index) FocusedPhoto = Photos[next];
            return;
        }

        // 絞り込みで焦点が外れている間: もともとの写真（アンカー）の位置を基準に、
        // 絞込結果に含まれる直近の後ろ／前の写真を選ぶ（AllPhotos は表示順で安定）。
        if (_focusAnchor == null) return;
        int aIdx = AllPhotos.IndexOf(_focusAnchor);
        if (aIdx < 0) return;

        if (delta > 0)
        {
            for (int i = aIdx + 1; i < AllPhotos.Count; i++)
                if (Filter.Model.Matches(AllPhotos[i].Eval)) { FocusedPhoto = AllPhotos[i]; return; }
        }
        else
        {
            for (int i = aIdx - 1; i >= 0; i--)
                if (Filter.Model.Matches(AllPhotos[i].Eval)) { FocusedPhoto = AllPhotos[i]; return; }
        }
        // 該当方向に可視写真が無ければ何もしない（端と同じ＝空のまま）。
    }

    // === 複数選択（フィルムストリップ/グリッド共通） ===

    /// <summary>複数選択メソッドが焦点を動かすときに使う（集合をリセットしないようガードする）。</summary>
    private void SetFocusManaged(PhotoItemViewModel photo)
    {
        _managingSelection = true;
        try { FocusedPhoto = photo; }
        finally { _managingSelection = false; }
    }

    /// <summary>Shift+←/→ : レンジ起点から新しい焦点までを連続選択し、焦点も移動する。</summary>
    public void ExtendSelectionTo(int delta)
    {
        if (Photos.Count == 0 || FocusedPhoto == null) return;
        int focusIdx = Photos.IndexOf(FocusedPhoto);
        if (focusIdx < 0) return;

        if (_selectionPivot == null || !Photos.Contains(_selectionPivot))
            _selectionPivot = FocusedPhoto;

        int next = Math.Clamp(focusIdx + delta, 0, Photos.Count - 1);
        SetFocusManaged(Photos[next]);
        SetSelectionRange(_selectionPivot!, Photos[next]);
    }

    /// <summary>Ctrl+クリック: 指定写真へ焦点を移し、選択集合への参加/解除をトグルする。</summary>
    public void ToggleSelectionAt(PhotoItemViewModel photo)
    {
        if (!Photos.Contains(photo)) return;
        // 集合が空の状態から始めるときは、元の焦点も集合に残す（Ctrl+←/→ と同じ流儀）。
        // ただしクリック先が焦点そのものなら Ctrl+Space と同じ単純トグル。
        if (SelectedPhotos.Count == 0 && FocusedPhoto != null && !ReferenceEquals(FocusedPhoto, photo))
        {
            FocusedPhoto.IsInSelection = true;
            SelectedPhotos.Add(FocusedPhoto);
        }
        SetFocusManaged(photo);
        ToggleFocusInSelection();
    }

    /// <summary>Shift+クリック: レンジ起点（pivot）からクリック写真までを連続選択し、焦点をそこへ移す。</summary>
    public void ExtendSelectionTo(PhotoItemViewModel photo)
    {
        if (!Photos.Contains(photo)) return;
        if (_selectionPivot == null || !Photos.Contains(_selectionPivot))
            _selectionPivot = FocusedPhoto ?? photo;
        SetFocusManaged(photo);
        SetSelectionRange(_selectionPivot!, photo);
    }

    /// <summary>
    /// 素のクリック（修飾なし）による焦点移動。クリック先が選択集合のメンバーなら集合を維持したまま
    /// 焦点だけ移し、集合外なら通常の焦点移動（＝集合リセット）にフォールバックする。
    /// </summary>
    public void FocusByClick(PhotoItemViewModel? photo)
    {
        if (photo != null && photo.IsInSelection) SetFocusManaged(photo);
        else FocusedPhoto = photo;
    }

    /// <summary>Ctrl+←/→ : 選択集合を変えずに焦点だけ移動する（焦点は集合外へも出られる）。</summary>
    public void MoveFocusKeepingSelection(int delta)
    {
        if (Photos.Count == 0 || FocusedPhoto == null) return;
        int idx = Photos.IndexOf(FocusedPhoto);
        if (idx < 0) return;

        // 選択集合が空の状態から動き出すときは、もともと焦点だった1枚を選択メンバーに残す
        // （焦点だけ先へ動いても、見ていた写真は選択状態のまま）。
        if (SelectedPhotos.Count == 0)
        {
            FocusedPhoto.IsInSelection = true;
            SelectedPhotos.Add(FocusedPhoto);
            _selectionPivot = FocusedPhoto;
        }

        int next = Math.Clamp(idx + delta, 0, Photos.Count - 1);
        if (next != idx) SetFocusManaged(Photos[next]);
    }

    /// <summary>Ctrl+Space : 焦点の写真を選択集合へ参加/解除し、レンジ起点を焦点に置き直す。</summary>
    public void ToggleFocusInSelection()
    {
        if (FocusedPhoto is not { } f) return;
        if (f.IsInSelection)
        {
            f.IsInSelection = false;
            SelectedPhotos.Remove(f);
        }
        else
        {
            f.IsInSelection = true;
            SelectedPhotos.Add(f);
        }
        _selectionPivot = f;
    }

    /// <summary>
    /// 選択集合がある状態の素 ←/→ : メンバー（表示順）の中で焦点を巡回する。端ではもう一方の端へ
    /// 巻き戻す（一番右で → なら一番左、一番左で ← なら一番右）。
    /// </summary>
    public void MoveFocusWithinSelection(int delta)
    {
        var ordered = Photos.Where(p => p.IsInSelection).ToList();
        if (ordered.Count == 0) { MoveFocus(delta); return; }

        int cur = FocusedPhoto != null ? ordered.IndexOf(FocusedPhoto) : -1;
        int n = ordered.Count;
        int next = cur < 0
            ? (delta > 0 ? 0 : n - 1)                       // 焦点が集合外なら端のメンバーへ
            : ((cur + delta) % n + n) % n;                  // 端で反対側へ巻き戻し
        SetFocusManaged(ordered[next]);
    }

    /// <summary>
    /// 絞込結果（<see cref="Photos"/>）の全件を選択集合にする（右クリックメニュー「すべて選択」）。
    /// 焦点は据え置き（未設定なら先頭）。焦点移動で集合が消えないよう <see cref="_managingSelection"/> で囲う。
    /// </summary>
    public void SelectAll()
    {
        if (Photos.Count == 0) return;
        _managingSelection = true;
        try
        {
            foreach (var p in SelectedPhotos) p.IsInSelection = false;
            SelectedPhotos.Clear();
            foreach (var p in Photos)
            {
                p.IsInSelection = true;
                SelectedPhotos.Add(p);
            }
            if (FocusedPhoto == null || !Photos.Contains(FocusedPhoto))
                FocusedPhoto = Photos[0];
            _selectionPivot = FocusedPhoto;
        }
        finally { _managingSelection = false; }
    }

    /// <summary>Esc : 選択集合を解除する（焦点は据え置き）。</summary>
    public void ClearSelection()
    {
        if (SelectedPhotos.Count > 0)
        {
            foreach (var p in SelectedPhotos) p.IsInSelection = false;
            SelectedPhotos.Clear();
        }
        _selectionPivot = null;
    }

    /// <summary><see cref="Photos"/> 上の a..b を選択集合にし、範囲外の旧メンバーは外す。</summary>
    private void SetSelectionRange(PhotoItemViewModel a, PhotoItemViewModel b)
    {
        int ia = Photos.IndexOf(a), ib = Photos.IndexOf(b);
        if (ia < 0 || ib < 0) return;
        if (ia > ib) (ia, ib) = (ib, ia);

        var inRange = new HashSet<PhotoItemViewModel>();
        for (int i = ia; i <= ib; i++) inRange.Add(Photos[i]);

        // 範囲外になった旧メンバーを外す。
        for (int i = SelectedPhotos.Count - 1; i >= 0; i--)
        {
            if (!inRange.Contains(SelectedPhotos[i]))
            {
                SelectedPhotos[i].IsInSelection = false;
                SelectedPhotos.RemoveAt(i);
            }
        }
        // 範囲内の未メンバーを追加する。
        for (int i = ia; i <= ib; i++)
        {
            var p = Photos[i];
            if (!p.IsInSelection)
            {
                p.IsInSelection = true;
                SelectedPhotos.Add(p);
            }
        }
    }

    /// <summary>
    /// 評価操作を <paramref name="targets"/> の各写真へ適用する（単一＝焦点1枚／一括＝選択集合の全メンバー）。
    /// 対象フォルダの sqlite がまだ無い場合は、実行前に <see cref="ConfirmCreateAsync"/> で作成可否を確認し、
    /// OK のときだけ適用する（＝ファイル生成）。キャンセル時は何もしない（ファイルも作らず評価も変えない）。
    /// 既にファイルが在れば確認なしで即適用する。確認は対象が複数でも一度だけ。
    /// </summary>
    public async Task ApplyEvaluationAsync(Action<PhotoItemViewModel> op, IReadOnlyList<PhotoItemViewModel> targets)
    {
        if (targets.Count == 0) return;
        if (_store is { DatabaseExists: false })
        {
            if (ConfirmCreateAsync == null) return;
            if (!await ConfirmCreateAsync()) return; // キャンセル＝何もしない
        }
        foreach (var t in targets) op(t);
    }

    /// <summary>
    /// <paramref name="targets"/> の評価をリセットする（DB の行ごと削除＝未評価へ戻す）。
    /// <see cref="ApplyEvaluationAsync"/> と違い作成確認は挟まない。消すだけの操作なので
    /// sqlite がまだ無ければ何も起きず、ファイルも作られないため（<see cref="MetadataStore.ClearEvaluation"/>）。
    /// </summary>
    public void ResetEvaluations(IReadOnlyList<PhotoItemViewModel> targets)
    {
        foreach (var t in targets) t.ResetEvaluation();
    }

    /// <summary>
    /// フォルダ内の JPEG を読み込み、メタデータを並列抽出してサムネイル一覧を構築する。
    /// 評価は既存の <see cref="MetadataStore"/>（フォルダ内 sqlite）からマージする。
    /// </summary>
    /// <param name="folderPath">読み込むフォルダ。</param>
    /// <param name="restoreSelectedFile">
    /// 復元したい選択ファイル名（フォルダ相対）。絞込結果に在れば選択する。
    /// null（通常のフォルダ読み込み）なら従来どおり先頭を選ぶ。
    /// </param>
    /// <param name="restorePreviewMode">
    /// 復元したい表示モード（true=プレビュー / false=グリッド）。null なら従来どおりプレビューへ。
    /// </param>
    public async Task LoadFolderAsync(
        string folderPath,
        string? restoreSelectedFile = null,
        bool? restorePreviewMode = null)
    {
        if (IsLoading) return;
        IsLoading = true;
        AllPhotos.Clear();
        _photosByPath = new(StringComparer.OrdinalIgnoreCase); // in-place Clear はワーカー読取と競合するため参照差し替え
        Photos.Clear();
        SelectedPhotos.Clear();    // 別フォルダの古い複数選択を残さない
        _selectionPivot = null;
        _focusAnchor = null;       // 別フォルダの古い写真を基準に残さない
        NotifyPhotoCountChanged();
        CurrentFolder = folderPath;
        StatusText = Loc.Get("Status_Loading", folderPath);

        try
        {
            // 1) 対象ファイル列挙（JPEG のみ）
            var paths = Directory.GetFiles(folderPath)
                .Where(MetadataReader.IsSupported)
                .ToArray();

            // 列挙に成功＝有効なフォルダ。最近一覧へ記録して永続化する。
            Settings.AddRecentFolder(folderPath);
            Settings.Save();
            RebuildShortcuts();

            if (paths.Length == 0)
            {
                StatusText = Loc.Get("Status_NoJpeg", folderPath);
                return;
            }

            // 2) メタデータを並列抽出（CPU バウンドなのでバックグラウンドで）
            var metas = await Task.Run(() =>
            {
                var result = new ImageMetadata?[paths.Length];
                Parallel.For(0, paths.Length, i =>
                {
                    try { result[i] = MetadataReader.Read(paths[i]); }
                    catch { result[i] = null; }
                });
                return result
                    .Where(m => m != null)
                    .Select(m => m!)
                    .OrderBy(m => m.TakenDateTimeOffset == DateTimeOffset.MinValue ? 1 : 0)
                    .ThenBy(m => m.TakenDateTimeOffset)
                    .ThenBy(m => m.FileName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            });

            // 3) 評価ストア（フォルダ内 sqlite）を開き、評価をマージして VM 化
            _store?.Dispose();
            _store = new MetadataStore(folderPath, AppSettings.DatabaseFileName);

            // 評価は 1 クエリで全行まとめて読む（写真ごとに引くと枚数分のクエリになる）。
            // キー比較は SQLite の既定（BINARY＝バイナリ比較）と一致させるため Ordinal 固定。
            // OrdinalIgnoreCase にすると大文字小文字だけ違う旧行を拾い始めて挙動が変わる。
            var records = _store.LoadAllRecords()
                .ToDictionary(r => r.FileName, StringComparer.Ordinal);

            var byPath = new Dictionary<string, PhotoItemViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var meta in metas)
            {
                records.TryGetValue(meta.FileName, out var record);
                var vm = new PhotoItemViewModel(
                    meta,
                    PhotoEvaluation.FromRecord(record, meta.ExifRating),
                    EvaluationTimestamps.FromRecord(record),
                    _store);
                AllPhotos.Add(vm);
                byPath[meta.Path] = vm;
            }
            _photosByPath = byPath; // 作り終えてから公開（ワーカー側は旧辞書か新辞書のどちらかだけを見る）

            ApplyFilter();
            // 枚数はフィルタボタンの件数表示（FilteredCountText）と重複するため、ここでは開いているフォルダのパスのみ表示する。
            SetStatusPath(folderPath);
            // メモリ時系列ログの collapse 点（読み込み完了。フォルダ切替がメモリ推移に与える影響を追う目印）。
            MemoryLog.Current.Note("folder", folderPath);

            // 選択の復元: 指定ファイルが絞込結果に在れば選択する（消えた/絞り込みで外れた場合は下のフォールバック）。
            if (restoreSelectedFile != null)
            {
                var target = Photos.FirstOrDefault(p =>
                    string.Equals(p.FileName, restoreSelectedFile, StringComparison.OrdinalIgnoreCase));
                if (target != null) FocusedPhoto = target;
            }

            // 表示モードの復元。既定（null）は従来どおりプレビュー初期表示。
            // プレビュー指定時は EnterPreview() が FocusedPhoto 未設定なら先頭を選ぶ（空なら no-op でグリッドのまま）。
            if (restorePreviewMode ?? true)
                EnterPreview();
            else if (FocusedPhoto == null && Photos.Count > 0)
                FocusedPhoto = Photos[0]; // グリッド復元でも何か選んでおく

            // 4) サムネイル（圧縮バイト）を順次先読み（UI を塞がない）。世代トークンで古い読込を中断。
            //    デコード（BitmapImage 化）は表示中のコンテナ分だけ行うのでここでは軽量。
            _ = LoadThumbnailsAsync(++_loadGeneration);
        }
        catch (Exception ex)
        {
            StatusText = Loc.Get("Status_LoadError", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private int _loadGeneration;

    /// <summary>背景先読みの中心（最後に画面へ実体化されたサムネイルのインデックス）。</summary>
    private int _prefetchAnchor;

    /// <summary>
    /// グリッドが項目を実体化したときに呼ぶ。背景先読みをこの近傍から進めるためのアンカー。
    /// 中央へジャンプしてもその周辺のバイトが優先的に揃う。
    /// </summary>
    public void NotePrefetchAnchor(int index) => _prefetchAnchor = index;

    private async Task LoadThumbnailsAsync(int generation)
    {
        // 全件分のバイトを先読み（デコードはしない）。別フォルダを開いて世代が進んだら中断。
        // 0..N の固定順ではなく、現在のアンカー（可視範囲）から外側へ広げて読むので、
        // 直後に中央へジャンプしても近傍が優先される。絞り込み中でも全件読む（フィルタ変更で再ロード不要）。
        var items = AllPhotos.ToArray();
        int n = items.Length;
        if (n == 0) return;

        var attempted = new bool[n];
        for (int done = 0; done < n; done++)
        {
            if (generation != _loadGeneration) break;
            int anchor = Math.Clamp(_prefetchAnchor, 0, n - 1);
            int idx = NearestUnattempted(attempted, anchor, n);
            if (idx < 0) break;
            attempted[idx] = true;
            await items[idx].EnsureThumbnailBytesAsync().ConfigureAwait(false);
        }
    }

    /// <summary>アンカーから外側（anchor, +1, -1, +2, -2 …）へ広げ、未試行で最も近い添字を返す。無ければ -1。</summary>
    private static int NearestUnattempted(bool[] attempted, int anchor, int n)
    {
        for (int r = 0; r < n; r++)
        {
            int hi = anchor + r;
            if (hi < n && !attempted[hi]) return hi;
            int lo = anchor - r;
            if (r > 0 && lo >= 0 && !attempted[lo]) return lo;
        }
        return -1;
    }
}
