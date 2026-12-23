namespace SmartPhoto.Core.Retouching;

/// <summary>
/// 模型补一块：在源图上取正方形 <see cref="Square"/>（缩放到模型的 512），只补落在 <see cref="Part"/> 里的笔画。
/// </summary>
public readonly record struct RetouchBlock(PixelRect Square, PixelRect Part);

/// <summary>
/// 一笔怎么分块交给模型（docs/design/retouch.md 第 3.1 节）：
///   · 取笔画外接矩形放大 1.4 倍、最少 512 见方的正方形，碰到边就挪进来；
///   · 正方形最大是照片的短边。笔画大到 1.4 倍装不下时，把外接矩形切成几块（每块 ≤ 短边 / 1.4），
///     各取一个正方形，按顺序补，后一块在前一块的结果上补；相邻的块重叠一点，免得接缝。
/// </summary>
public static class RetouchPlanner
{
    /// <summary>取块时外接矩形放大的倍数（第 0 步：2 倍放大太多反而糊，1.4 倍台阶接得上）。</summary>
    public const double Context = 1.4;
    public const int MinSide = 512;
    /// <summary>切开的块之间重叠几个像素。</summary>
    public const int Overlap = 16;

    public static IReadOnlyList<RetouchBlock> Plan(PixelRect bounds, int imgW, int imgH)
    {
        if (bounds.IsEmpty) return [];
        int maxSide = Math.Min(imgW, imgH);
        double maxPart = maxSide / Context;
        int nx = Math.Max(1, (int)Math.Ceiling(bounds.Width / maxPart));
        int ny = Math.Max(1, (int)Math.Ceiling(bounds.Height / maxPart));
        var blocks = new List<RetouchBlock>(nx * ny);
        for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                int l = bounds.X + (int)Math.Floor((double)bounds.Width * i / nx), r = bounds.X + (int)Math.Ceiling((double)bounds.Width * (i + 1) / nx);
                int t = bounds.Y + (int)Math.Floor((double)bounds.Height * j / ny), b = bounds.Y + (int)Math.Ceiling((double)bounds.Height * (j + 1) / ny);
                var part = PixelRect.FromEdges(i > 0 ? l - Overlap : l, j > 0 ? t - Overlap : t, r, b).Intersect(bounds);
                blocks.Add(new RetouchBlock(SquareAround(part, imgW, imgH), part));
            }
        return blocks;
    }

    /// <summary>包住 <paramref name="part"/> 的正方形：边长 max(512, 1.4 × 长边)，不超过短边；中心对准，碰边挪进来。</summary>
    public static PixelRect SquareAround(PixelRect part, int imgW, int imgH)
    {
        int maxSide = Math.Min(imgW, imgH);
        int side = (int)Math.Min(maxSide, Math.Max(MinSide, Math.Ceiling(Context * Math.Max(part.Width, part.Height))));
        double cx = part.X + part.Width / 2.0, cy = part.Y + part.Height / 2.0;
        int x = (int)Math.Round(cx - side / 2.0), y = (int)Math.Round(cy - side / 2.0);
        x = Math.Clamp(x, 0, imgW - side);
        y = Math.Clamp(y, 0, imgH - side);
        return new PixelRect(x, y, side, side);
    }
}
