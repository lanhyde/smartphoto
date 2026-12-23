using SmartPhoto.Core.Editing;

namespace SmartPhoto.Core.Retouching;

/// <summary>像素矩形（左上角 + 宽高）。</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PixelRect FromEdges(int left, int top, int right, int bottom) => new(left, top, right - left, bottom - top);

    public PixelRect Intersect(PixelRect o)
    {
        int l = Math.Max(X, o.X), t = Math.Max(Y, o.Y), r = Math.Min(Right, o.Right), b = Math.Min(Bottom, o.Bottom);
        return r <= l || b <= t ? default : FromEdges(l, t, r, b);
    }

    public PixelRect Union(PixelRect o) =>
        IsEmpty ? o : o.IsEmpty ? this : FromEdges(Math.Min(X, o.X), Math.Min(Y, o.Y), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));

    public PixelRect Inflate(int d) => FromEdges(X - d, Y - d, Right + d, Bottom + d);
}

/// <summary>
/// 笔画画成遮罩（docs/design/retouch.md 第 3、5 节）：每一笔是一串圆头线段（点之间连线，宽度 = 2 × 半径）。
/// 源图 w × h 像素上，点 (x, y) 在 (x·w, y·h)，半径是 r·max(w, h)。
/// 多边形（<see cref="RetouchStroke.Fill"/>，点选）：里面填满（奇偶规则），边上按同样的方式往外扩，半径当 0。
/// </summary>
public static class RetouchMask
{
    /// <summary>模型那一边（512 里）遮罩往外扩几个像素：涂的时候边上漏掉的一圈会被模型当成线索补回来（第 0 步）。</summary>
    public const double ModelDilatePx = 4;
    /// <summary>自带补法往外扩几个像素。</summary>
    public const double ClassicDilatePx = 2;

    /// <summary>这一笔在 w × h 的源图上占的范围（往外多 <paramref name="extraPx"/>），夹在图里面。</summary>
    public static PixelRect Bounds(RetouchStroke s, int w, int h, double extraPx = 0)
    {
        double r = StrokeRadius(s, w, h) + extraPx;
        double l = double.MaxValue, t = double.MaxValue, rr = double.MinValue, b = double.MinValue;
        for (int i = 0; i < s.PointCount; i++)
        {
            double x = s.Points[2 * i] * w, y = s.Points[2 * i + 1] * h;
            l = Math.Min(l, x - r); t = Math.Min(t, y - r); rr = Math.Max(rr, x + r); b = Math.Max(b, y + r);
        }
        if (s.PointCount == 0) return default;
        var all = new PixelRect(0, 0, w, h);
        return PixelRect.FromEdges((int)Math.Floor(l), (int)Math.Floor(t), (int)Math.Ceiling(rr), (int)Math.Ceiling(b)).Intersect(all);
    }

    private static double StrokeRadius(RetouchStroke s, int w, int h) => s.Fill ? 0 : s.Radius * Math.Max(w, h);

    /// <summary>
    /// 画遮罩：输出 outW × outH，输出像素 (u, v) 的中心对应源图 (originX + (u + 0.5) / scale, originY + (v + 0.5) / scale)。
    /// 笔画半径（换算到输出像素）再加 <paramref name="extraPx"/>；<paramref name="featherPx"/> &gt; 0 时边缘按这个宽度渐变，
    /// 否则 0 / 255。<paramref name="clip"/>（源图像素）外面一律 0。
    /// </summary>
    public static byte[] Rasterize(RetouchStroke s, int imgW, int imgH, double originX, double originY, double scale,
        int outW, int outH, double extraPx, double featherPx = 0, PixelRect? clip = null)
    {
        var mask = new byte[outW * outH];
        int n = s.PointCount;
        if (n == 0) return mask;
        double R = StrokeRadius(s, imgW, imgH) * scale + extraPx;
        double reach = R + Math.Max(0, featherPx) / 2 + 1;
        int cl = 0, ct = 0, cr = outW, cb = outH;
        if (clip is { } c)
        {
            cl = Math.Max(0, (int)Math.Floor((c.X - originX) * scale));
            ct = Math.Max(0, (int)Math.Floor((c.Y - originY) * scale));
            cr = Math.Min(outW, (int)Math.Ceiling((c.Right - originX) * scale));
            cb = Math.Min(outH, (int)Math.Ceiling((c.Bottom - originY) * scale));
        }
        if (s.Fill && n >= 3) FillPolygon(s, imgW, imgH, originX, originY, scale, mask, outW, cl, ct, cr, cb);
        for (int i = 0; i < n; i++)
        {
            double ax = (s.Points[2 * i] * imgW - originX) * scale, ay = (s.Points[2 * i + 1] * imgH - originY) * scale;
            int j = s.Fill ? (i + 1) % n : Math.Min(i + 1, n - 1);   // 多边形最后一段连回起点
            double bx = (s.Points[2 * j] * imgW - originX) * scale, by = (s.Points[2 * j + 1] * imgH - originY) * scale;
            if (!s.Fill && n > 1 && i == n - 1) break;   // 最后一个点已经是上一段的终点
            int x0 = Math.Max(cl, (int)Math.Floor(Math.Min(ax, bx) - reach)), x1 = Math.Min(cr, (int)Math.Ceiling(Math.Max(ax, bx) + reach));
            int y0 = Math.Max(ct, (int)Math.Floor(Math.Min(ay, by) - reach)), y1 = Math.Min(cb, (int)Math.Ceiling(Math.Max(ay, by) + reach));
            double dx = bx - ax, dy = by - ay, len2 = dx * dx + dy * dy;
            for (int v = y0; v < y1; v++)
            {
                double py = v + 0.5;
                for (int u = x0; u < x1; u++)
                {
                    double px = u + 0.5;
                    double t = len2 > 0 ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len2, 0, 1) : 0;
                    double ex = px - (ax + t * dx), ey = py - (ay + t * dy);
                    double d = Math.Sqrt(ex * ex + ey * ey);
                    byte a = featherPx > 0
                        ? (byte)Math.Round(Math.Clamp((R - d) / featherPx + 0.5, 0, 1) * 255)
                        : d <= R ? (byte)255 : (byte)0;
                    ref byte m = ref mask[v * outW + u];
                    if (a > m) m = a;
                }
            }
        }
        return mask;
    }

    /// <summary>多边形里面（像素中心按奇偶规则）填 255。</summary>
    private static void FillPolygon(RetouchStroke s, int imgW, int imgH, double originX, double originY, double scale,
        byte[] mask, int outW, int cl, int ct, int cr, int cb)
    {
        int n = s.PointCount;
        var xs = new double[n];
        var ys = new double[n];
        for (int i = 0; i < n; i++)
        {
            xs[i] = (s.Points[2 * i] * imgW - originX) * scale;
            ys[i] = (s.Points[2 * i + 1] * imgH - originY) * scale;
        }
        var cross = new List<double>();
        for (int v = ct; v < cb; v++)
        {
            double py = v + 0.5;
            cross.Clear();
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                double y0 = ys[i], y1 = ys[j];
                if (y0 <= py && y1 > py || y1 <= py && y0 > py)
                    cross.Add(xs[i] + (py - y0) / (y1 - y0) * (xs[j] - xs[i]));
            }
            if (cross.Count < 2) continue;
            cross.Sort();
            for (int k = 0; k + 1 < cross.Count; k += 2)
            {
                // 像素中心 u + 0.5 落在 [a, b) 里
                int u0 = Math.Max(cl, (int)Math.Ceiling(cross[k] - 0.5)), u1 = Math.Min(cr, (int)Math.Ceiling(cross[k + 1] - 0.5));
                for (int u = u0; u < u1; u++) mask[v * outW + u] = 255;
            }
        }
    }

    /// <summary>提示下载模型的分界（第 3.2 节）：涂的范围长边超过照片长边的 4% 或 160 像素算「大块」。</summary>
    public static bool IsLarge(RetouchStroke s, int w, int h)
    {
        var b = Bounds(s, w, h);
        int side = Math.Max(b.Width, b.Height);
        return side > 160 || side > 0.04 * Math.Max(w, h);
    }
}
