using PhotoQuickSelector.Core;

namespace PhotoQuickSelector_App.ViewModels;

/// <summary>
/// 「全手法」表示モード（<see cref="SharpnessMode.All"/>）で焦点写真に計算する、Tenengrad 以外の
/// 4 手法（<see cref="SharpnessMetrics"/>）の結果一式。4 手法すべて完了して初めて
/// <see cref="PhotoItemViewModel.SharpnessExtras"/> へセットする（部分結果は保持しない）。
/// </summary>
/// <param name="TileSize">計算に使ったタイル一辺 px。現在の設定と違う結果は未計算として扱う
/// （<see cref="SharpnessScore.TileSize"/>／<see cref="SubjectRegionScore.TileSize"/> と同じ役目）。</param>
public sealed record SharpnessExtraScores(
    MetricScores LaplacianVariance,
    MetricScores Brenner,
    MetricScores Reblur,
    MetricScores EdgeWidth,
    int TileSize);
