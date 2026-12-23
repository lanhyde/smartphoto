using System;
using System.Collections.Generic;

namespace SmartPhoto.Core.Compare;

/// <summary>对比视图里一格的位置和大小（DIP）。</summary>
public readonly record struct CompareCell(double X, double Y, double Width, double Height);

/// <summary>对比视图的格子怎么摆、哪张最清晰（docs/design/compare.md 第 1、3 节）。</summary>
public static class CompareLayout
{
    public const int MinPhotos = 2, MaxPhotos = 4;

    /// <summary>「最清晰」至少要比第二清晰的高这么多（10%）才标。</summary>
    public const double SharpestMargin = 0.10;

    /// <summary>
    /// <paramref name="count"/> 格放进 <paramref name="width"/> × <paramref name="height"/>，格子之间隔 <paramref name="gap"/>：
    /// 1–3 张排成一行（各占一栏），4 张 2×2。
    /// </summary>
    public static IReadOnlyList<CompareCell> Cells(int count, double width, double height, double gap)
    {
        count = Math.Clamp(count, 0, MaxPhotos);
        var cells = new List<CompareCell>(count);
        if (count == 0 || width <= 0 || height <= 0) return cells;
        int cols = count == 4 ? 2 : count, rows = count == 4 ? 2 : 1;
        double w = Math.Max(0, (width - gap * (cols - 1)) / cols), h = Math.Max(0, (height - gap * (rows - 1)) / rows);
        for (int i = 0; i < count; i++)
        {
            int r = i / cols, c = i % cols;
            cells.Add(new CompareCell(c * (w + gap), r * (h + gap), w, h));
        }
        return cells;
    }

    /// <summary>
    /// 最清晰的是第几张：分数最高、而且比第二高的至少高 <see cref="SharpestMargin"/>；有没算出来的、或者差得不多返回 null（不标）。
    /// 分数是拉普拉斯方差（越大越清晰）。
    /// </summary>
    public static int? Sharpest(IReadOnlyList<double?> scores)
    {
        if (scores.Count < 2) return null;
        int best = -1;
        double top = double.NegativeInfinity, second = double.NegativeInfinity;
        for (int i = 0; i < scores.Count; i++)
        {
            if (scores[i] is not { } s || double.IsNaN(s)) return null;
            if (s > top) { second = top; top = s; best = i; }
            else if (s > second) second = s;
        }
        return top > 0 && top >= second * (1 + SharpestMargin) - 1e-9 * Math.Abs(second) ? best : null;   // 正好 10% 也算（浮点误差）
    }
}
