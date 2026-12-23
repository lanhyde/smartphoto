using SmartPhoto.Core.Retouching;

namespace SmartPhoto.Core.Cutout;

/// <summary>抠出来的一张图：BGRA，直通透明度（颜色没乘透明度）。</summary>
public sealed record CutoutBitmap(byte[] Bgra, int Width, int Height)
{
    public byte AlphaAt(int x, int y) => Bgra[(y * Width + x) * 4 + 3];
}

/// <summary>
/// 抠出来的图（docs/design/subject-cutout.md 第 5 节）：裁范围、缩到 4096 以内、贴纸样式（白边 + 阴影）。
/// </summary>
public static class CutoutImage
{
    public const int MaxSide = 4096;
    public const float MarginFraction = 0.02f;
    /// <summary>贴纸白边宽度 = 主体短边 × 这个数。</summary>
    public const float StickerBorderFraction = 0.03f;
    public const float StickerShadowOpacity = 0.35f;

    /// <summary>
    /// 从原图上 <paramref name="rect"/> 那一块（BGRA，A = 透明度，<see cref="MatteRefiner.Decontaminate"/> 的结果）裁出主体：
    /// 透明度 ≥ 8 的外接矩形，四边各留长边的 2%（至少 2 像素，可以超出原图，超出的地方透明），长边超过 4096 时缩小。
    /// 一个像素都没有时返回 null。
    /// </summary>
    public static CutoutBitmap? Compose(PixelRect rect, byte[] bgra, int maxSide = MaxSide)
    {
        int w = rect.Width, h = rect.Height;
        int l = int.MaxValue, t = int.MaxValue, r = -1, b = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (bgra[(y * w + x) * 4 + 3] >= 8)
                {
                    if (x < l) l = x; if (x > r) r = x; if (y < t) t = y; if (y > b) b = y;
                }
        if (r < 0) return null;
        int bw = r - l + 1, bh = b - t + 1;
        int m = Math.Max(2, (int)MathF.Round(MarginFraction * Math.Max(bw, bh)));
        int cw = bw + 2 * m, ch = bh + 2 * m;
        var dst = new byte[cw * ch * 4];
        for (int y = 0; y < bh; y++)
            Array.Copy(bgra, ((t + y) * w + l) * 4, dst, ((m + y) * cw + m) * 4, bw * 4);
        // 透明度 < 8 的像素清干净（裁剪范围以外的那一点点残留）
        for (int i = 3; i < dst.Length; i += 4) if (dst[i] < 8) { dst[i - 3] = dst[i - 2] = dst[i - 1] = 0; dst[i] = 0; }
        return Fit(new CutoutBitmap(dst, cw, ch), maxSide);
    }

    /// <summary>长边超过 <paramref name="maxSide"/> 时按面积平均缩小（预乘透明度算，边上不会发黑）。</summary>
    public static CutoutBitmap Fit(CutoutBitmap c, int maxSide = MaxSide)
    {
        int side = Math.Max(c.Width, c.Height);
        if (side <= maxSide) return c;
        double s = (double)maxSide / side;
        int ow = Math.Max(1, (int)Math.Round(c.Width * s)), oh = Math.Max(1, (int)Math.Round(c.Height * s));
        var dst = new byte[ow * oh * 4];
        double fx = (double)c.Width / ow, fy = (double)c.Height / oh;
        Parallel.For(0, oh, v =>
        {
            double ya = v * fy, yb = ya + fy;
            for (int u = 0; u < ow; u++)
            {
                double xa = u * fx, xb = xa + fx;
                double B = 0, G = 0, R = 0, A = 0, W = 0;
                for (int y = (int)ya; y < Math.Min(c.Height, (int)Math.Ceiling(yb)); y++)
                {
                    double wy = Math.Min(yb, y + 1) - Math.Max(ya, y);
                    for (int x = (int)xa; x < Math.Min(c.Width, (int)Math.Ceiling(xb)); x++)
                    {
                        double k = wy * (Math.Min(xb, x + 1) - Math.Max(xa, x));
                        int o = (y * c.Width + x) * 4;
                        double a = c.Bgra[o + 3] / 255.0;
                        B += c.Bgra[o] * a * k; G += c.Bgra[o + 1] * a * k; R += c.Bgra[o + 2] * a * k; A += a * k; W += k;
                    }
                }
                int q = (v * ow + u) * 4;
                if (A > 1e-9)
                {
                    dst[q] = (byte)Math.Clamp(B / A + 0.5, 0, 255);
                    dst[q + 1] = (byte)Math.Clamp(G / A + 0.5, 0, 255);
                    dst[q + 2] = (byte)Math.Clamp(R / A + 0.5, 0, 255);
                }
                dst[q + 3] = (byte)Math.Clamp(A / W * 255 + 0.5, 0, 255);
            }
        });
        return new CutoutBitmap(dst, ow, oh);
    }

    /// <summary>主体（透明度 ≥ 128）的外接矩形；没有时为空。</summary>
    public static PixelRect SolidBounds(CutoutBitmap c)
    {
        int l = int.MaxValue, t = int.MaxValue, r = -1, b = -1;
        for (int y = 0; y < c.Height; y++)
            for (int x = 0; x < c.Width; x++)
                if (c.Bgra[(y * c.Width + x) * 4 + 3] >= 128)
                {
                    if (x < l) l = x; if (x > r) r = x; if (y < t) t = y; if (y > b) b = y;
                }
        return r < 0 ? default : PixelRect.FromEdges(l, t, r + 1, b + 1);
    }

    /// <summary>白边宽度（像素）：主体短边的 3%，至少 2。</summary>
    public static int StickerBorder(CutoutBitmap c)
    {
        var s = SolidBounds(c);
        return s.IsEmpty ? 2 : Math.Max(2, (int)MathF.Round(StickerBorderFraction * Math.Min(s.Width, s.Height)));
    }

    /// <summary>
    /// 贴纸样式：主体外面一圈白边（宽 <see cref="StickerBorder"/>，按距离算，拐角自然是圆的，边缘抗锯齿），
    /// 下面一点柔和的阴影（往下错开半个白边宽、模糊一个白边宽、不透明度 0.35）。画布四边加够放白边和阴影的地方。
    /// </summary>
    public static CutoutBitmap Sticker(CutoutBitmap c, int maxSide = MaxSide)
    {
        int bw = StickerBorder(c);
        int off = Math.Max(1, bw / 2), blur = bw;
        int pad = bw + blur + off + 2;
        int W = c.Width + 2 * pad, H = c.Height + 2 * pad, N = W * H;
        var seed = new bool[N];
        var subjA = new float[N];
        for (int y = 0; y < c.Height; y++)
            for (int x = 0; x < c.Width; x++)
            {
                int a = c.Bgra[(y * c.Width + x) * 4 + 3];
                int p = (y + pad) * W + x + pad;
                subjA[p] = a / 255f;
                seed[p] = a >= 128;
            }
        var d2 = DistanceTransform.ToNearest(seed, W, H);
        var border = new float[N];
        for (int i = 0; i < N; i++) border[i] = Math.Clamp(bw + 0.5f - MathF.Sqrt(d2[i]), 0, 1);
        // 阴影：白边的形状往下挪，模糊（三遍盒子 ≈ 高斯）
        var shadow = new float[N];
        for (int y = off; y < H; y++) Array.Copy(border, (y - off) * W, shadow, y * W, W);
        int br = Math.Max(1, blur / 2);
        for (int k = 0; k < 3; k++) shadow = MatteRefiner.BoxMean(shadow, W, H, br);

        var dst = new byte[N * 4];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int p = y * W + x;
                // 从下往上叠：黑色阴影 → 白边 → 主体（都是直通透明度的 over）
                float aS = shadow[p] * StickerShadowOpacity, aB = border[p], aF = subjA[p];
                float r = 0, g = 0, b = 0, a = aS;          // 阴影颜色 0
                // 白边
                float na = aB + a * (1 - aB);
                if (na > 0) { r = (1 * aB + r * a * (1 - aB)) / na; g = (1 * aB + g * a * (1 - aB)) / na; b = (1 * aB + b * a * (1 - aB)) / na; }
                a = na;
                // 主体
                if (aF > 0)
                {
                    int sx = x - pad, sy = y - pad, o = (sy * c.Width + sx) * 4;
                    float fb = c.Bgra[o] / 255f, fg = c.Bgra[o + 1] / 255f, fr = c.Bgra[o + 2] / 255f;
                    na = aF + a * (1 - aF);
                    r = (fr * aF + r * a * (1 - aF)) / na; g = (fg * aF + g * a * (1 - aF)) / na; b = (fb * aF + b * a * (1 - aF)) / na;
                    a = na;
                }
                int q = p * 4;
                dst[q] = (byte)Math.Clamp(b * 255 + 0.5f, 0, 255);
                dst[q + 1] = (byte)Math.Clamp(g * 255 + 0.5f, 0, 255);
                dst[q + 2] = (byte)Math.Clamp(r * 255 + 0.5f, 0, 255);
                dst[q + 3] = (byte)Math.Clamp(a * 255 + 0.5f, 0, 255);
            }
        return Fit(new CutoutBitmap(dst, W, H), maxSide);
    }
}
