using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Retouching;

/// <summary>
/// 补一笔（docs/design/retouch.md 第 3 节）：算出这一笔的 <see cref="RetouchPatch"/>，不改输入的图（调用方再贴上去）。
///   · 模型：按 <see cref="RetouchPlanner"/> 分块，每块缩到 512 交给模型，结果放大回来只换涂过的地方（边缘渐变）；
///     后一块在前一块的结果上补；放大得多的再用 <see cref="RetouchRefiner"/> 在原尺寸上细化。
///   · 自带的：<see cref="ClassicInpaint"/>，在原分辨率上补。
/// </summary>
public static class RetouchEngine
{
    public static RetouchPatch Classic(BgraImage img, RetouchStroke s)
    {
        int W = img.Width, H = img.Height;
        var bounds = RetouchMask.Bounds(s, W, H, RetouchMask.ClassicDilatePx + 1);
        if (bounds.IsEmpty) return new RetouchPatch(W, H, default, []);
        var region = bounds.Inflate(ClassicInpaint.Radius + 2).Intersect(new PixelRect(0, 0, W, H));
        var hole = RetouchMask.Rasterize(s, W, H, region.X, region.Y, 1, region.Width, region.Height, RetouchMask.ClassicDilatePx);
        var tmp = Crop(img, region);
        ClassicInpaint.Fill(tmp, new PixelRect(0, 0, region.Width, region.Height), hole, StableSeed(s));
        var bgra = new byte[region.Width * region.Height * 4];
        for (int i = 0; i < hole.Length; i++)
        {
            if (hole[i] == 0) continue;
            bgra[i * 4] = tmp.Pixels[i * 4]; bgra[i * 4 + 1] = tmp.Pixels[i * 4 + 1]; bgra[i * 4 + 2] = tmp.Pixels[i * 4 + 2];
            bgra[i * 4 + 3] = 255;
        }
        return Trim(W, H, region, bgra);
    }

    public static RetouchPatch Model(BgraImage img, RetouchStroke s, IInpaintModel model, CancellationToken ct = default)
    {
        int W = img.Width, H = img.Height, M = model.Size;
        var bounds = RetouchMask.Bounds(s, W, H, 8);
        var blocks = RetouchPlanner.Plan(bounds, W, H);
        if (blocks.Count == 0) return new RetouchPatch(W, H, default, []);
        var area = blocks.Aggregate(default(PixelRect), (u, b) => u.Union(b.Square));
        var tmp = Crop(img, area);
        var patch = new byte[area.Width * area.Height * 4];
        double up = 0;
        foreach (var block in blocks)
        {
            ct.ThrowIfCancellationRequested();
            var sq = block.Square;
            int side = sq.Width;
            double down = (double)M / side;
            var local = sq with { X = sq.X - area.X, Y = sq.Y - area.Y };
            var rgb = ResampleRgb(tmp, local, M);
            var clip = ClipOf(block.Part, bounds, W, H);
            var mask = RetouchMask.Rasterize(s, W, H, sq.X, sq.Y, down, M, M, RetouchMask.ModelDilatePx, 0, clip);
            if (Array.IndexOf(mask, (byte)255) < 0) continue;
            var outRgb = model.Inpaint(rgb, mask);
            up = Math.Max(up, side / (double)M);
            var alpha = RetouchMask.Rasterize(s, W, H, sq.X, sq.Y, 1, side, side,
                RetouchMask.ModelDilatePx / down, Math.Max(1.5, 2 / down), clip);
            for (int v = 0; v < side; v++)
                for (int u = 0; u < side; u++)
                {
                    byte a = alpha[v * side + u];
                    if (a == 0) continue;
                    // 输出像素中心在 512 图里的位置
                    double px = (u + 0.5) * down - 0.5, py = (v + 0.5) * down - 0.5;
                    SampleRgb(outRgb, M, px, py, out double r, out double g, out double b);
                    int tx = local.X + u, ty = local.Y + v, o = (ty * area.Width + tx) * 4;
                    double k = a / 255.0;
                    tmp.Pixels[o] = (byte)Math.Round(tmp.Pixels[o] + (b - tmp.Pixels[o]) * k);
                    tmp.Pixels[o + 1] = (byte)Math.Round(tmp.Pixels[o + 1] + (g - tmp.Pixels[o + 1]) * k);
                    tmp.Pixels[o + 2] = (byte)Math.Round(tmp.Pixels[o + 2] + (r - tmp.Pixels[o + 2]) * k);
                    // 补丁记「补出来的颜色」和最大的不透明度；重叠的块后一块为准
                    patch[o] = (byte)Math.Round(b); patch[o + 1] = (byte)Math.Round(g); patch[o + 2] = (byte)Math.Round(r);
                    if (a > patch[o + 3]) patch[o + 3] = a;
                }
        }
        if (up > RetouchRefiner.MinUpscale) Refine(tmp, patch, up, StableSeed(s), ct);
        return Trim(W, H, area, patch);
    }

    /// <summary>
    /// 补完再细化（第 3.1 节）：补丁不透明的地方先放补出来的颜色（不混合），细化后把颜色写回补丁，不透明度不变。
    /// </summary>
    private static void Refine(BgraImage tmp, byte[] patch, double up, int seed, CancellationToken ct)
    {
        var fill = new BgraImage((byte[])tmp.Pixels.Clone(), tmp.Width, tmp.Height);
        var hole = new byte[tmp.Width * tmp.Height];
        for (int i = 0; i < hole.Length; i++)
        {
            if (patch[i * 4 + 3] == 0) continue;
            hole[i] = 255;
            fill.Pixels[i * 4] = patch[i * 4]; fill.Pixels[i * 4 + 1] = patch[i * 4 + 1]; fill.Pixels[i * 4 + 2] = patch[i * 4 + 2];
        }
        RetouchRefiner.Refine(fill, hole, up, seed, ct);
        for (int i = 0; i < hole.Length; i++)
        {
            if (hole[i] == 0) continue;
            patch[i * 4] = fill.Pixels[i * 4]; patch[i * 4 + 1] = fill.Pixels[i * 4 + 1]; patch[i * 4 + 2] = fill.Pixels[i * 4 + 2];
        }
    }

    /// <summary>
    /// 一块只补哪儿：块与块之间按 <paramref name="part"/> 的边分开；挨着笔画外圈的边不限（外扩和渐变会超出外接矩形，
    /// 限了就是一条硬的直边，第 1 步在真照片上看到过）。
    /// </summary>
    internal static PixelRect ClipOf(PixelRect part, PixelRect bounds, int w, int h) => PixelRect.FromEdges(
        part.X <= bounds.X ? 0 : part.X, part.Y <= bounds.Y ? 0 : part.Y,
        part.Right >= bounds.Right ? w : part.Right, part.Bottom >= bounds.Bottom ? h : part.Bottom);

    /// <summary>从 <paramref name="src"/> 取正方形 <paramref name="sq"/>，缩放到 size × size 的 RGB（缩小时每个输出像素取一格里的多个点平均）。</summary>
    internal static byte[] ResampleRgb(BgraImage src, PixelRect sq, int size)
    {
        var rgb = new byte[size * size * 3];
        double step = (double)sq.Width / size;
        int n = Math.Max(1, (int)Math.Ceiling(step));
        Span<byte> px = stackalloc byte[4];
        for (int v = 0; v < size; v++)
            for (int u = 0; u < size; u++)
            {
                double sb = 0, sg = 0, sr = 0;
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        float x = (float)(sq.X + (u + (i + 0.5) / n) * step - 0.5), y = (float)(sq.Y + (v + (j + 0.5) / n) * step - 0.5);
                        src.Sample(Math.Clamp(x, 0, src.Width - 1), Math.Clamp(y, 0, src.Height - 1), px, 0);
                        sb += px[0]; sg += px[1]; sr += px[2];
                    }
                int o = (v * size + u) * 3, nn = n * n;
                rgb[o] = (byte)Math.Round(sr / nn); rgb[o + 1] = (byte)Math.Round(sg / nn); rgb[o + 2] = (byte)Math.Round(sb / nn);
            }
        return rgb;
    }

    private static void SampleRgb(byte[] rgb, int size, double px, double py, out double r, out double g, out double b)
    {
        px = Math.Clamp(px, 0, size - 1); py = Math.Clamp(py, 0, size - 1);
        int x0 = (int)px, y0 = (int)py, x1 = Math.Min(x0 + 1, size - 1), y1 = Math.Min(y0 + 1, size - 1);
        double fx = px - x0, fy = py - y0;
        double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        int a = (y0 * size + x0) * 3, bb = (y0 * size + x1) * 3, c = (y1 * size + x0) * 3, d = (y1 * size + x1) * 3;
        r = rgb[a] * w00 + rgb[bb] * w10 + rgb[c] * w01 + rgb[d] * w11;
        g = rgb[a + 1] * w00 + rgb[bb + 1] * w10 + rgb[c + 1] * w01 + rgb[d + 1] * w11;
        b = rgb[a + 2] * w00 + rgb[bb + 2] * w10 + rgb[c + 2] * w01 + rgb[d + 2] * w11;
    }

    internal static BgraImage Crop(BgraImage img, PixelRect r)
    {
        var p = new byte[r.Width * r.Height * 4];
        for (int y = 0; y < r.Height; y++)
            Buffer.BlockCopy(img.Pixels, ((r.Y + y) * img.Width + r.X) * 4, p, y * r.Width * 4, r.Width * 4);
        return new BgraImage(p, r.Width, r.Height);
    }

    /// <summary>补丁裁到不透明度 &gt; 0 的范围。</summary>
    private static RetouchPatch Trim(int W, int H, PixelRect area, byte[] bgra)
    {
        int l = int.MaxValue, t = int.MaxValue, r = -1, b = -1;
        for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
                if (bgra[(y * area.Width + x) * 4 + 3] != 0)
                {
                    if (x < l) l = x; if (x > r) r = x; if (y < t) t = y; if (y > b) b = y;
                }
        if (r < 0) return new RetouchPatch(W, H, default, []);
        var rect = PixelRect.FromEdges(l, t, r + 1, b + 1);
        var outp = new byte[rect.Width * rect.Height * 4];
        for (int y = 0; y < rect.Height; y++)
            Buffer.BlockCopy(bgra, ((rect.Y + y) * area.Width + rect.X) * 4, outp, y * rect.Width * 4, rect.Width * 4);
        return new RetouchPatch(W, H, rect with { X = rect.X + area.X, Y = rect.Y + area.Y }, outp);
    }

    /// <summary>纹理用的随机种子：只看笔画本身（不能用 GetHashCode，每次运行不一样）。</summary>
    internal static int StableSeed(RetouchStroke s)
    {
        unchecked
        {
            ulong h = 1469598103934665603;
            void Mix(double d) { h ^= (ulong)BitConverter.DoubleToInt64Bits(d); h *= 1099511628211; }
            Mix(s.Radius);
            if (s.Fill) Mix(-1);   // 没有 Fill 的笔画种子和以前一样
            foreach (var p in s.Points) Mix(p);
            return (int)(h ^ (h >> 32));
        }
    }
}
