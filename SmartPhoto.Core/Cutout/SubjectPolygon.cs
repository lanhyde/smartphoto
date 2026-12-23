using SmartPhoto.Core.Retouching;

namespace SmartPhoto.Core.Cutout;

/// <summary>
/// 透明度图 → 轮廓多边形（docs/design/subject-cutout.md 第 4 节，修补页「点选」存进配方）：透明度 ≥ 128 的部分，
/// 洞填上（补掉一个人时里面也要补），每个够大的连通块沿外边走一圈，Douglas–Peucker 化简到不超过 <see cref="MaxPoints"/> 个点。
/// </summary>
public static class SubjectPolygon
{
    public const int MaxPoints = 2000;
    /// <summary>比最大那块的这个比例还小的碎块不要。</summary>
    public const float MinPieceFraction = 0.01f;

    /// <summary>
    /// <paramref name="alpha"/> 是 <paramref name="rect"/> 那一块（在 imgW × imgH 的图上）。返回每个连通块一个多边形，
    /// 点是 0..1 的相对坐标（x0, y0, x1, y1…，按像素边走，所以面积和像素数一样），所有多边形的点加起来不超过 <see cref="MaxPoints"/>。
    /// </summary>
    public static List<double[]> FromAlpha(byte[] alpha, PixelRect rect, int imgW, int imgH, int maxPoints = MaxPoints)
    {
        int w = rect.Width, h = rect.Height;
        var fg = new bool[w * h];
        for (int i = 0; i < fg.Length; i++) fg[i] = alpha[i] >= 128;
        FillHoles(fg, w, h);
        var (labels, count) = SubjectFinder.Components(fg, w, h);
        if (count == 0) return [];
        var size = new int[count + 1];
        var start = new int[count + 1];
        Array.Fill(start, -1);
        for (int i = 0; i < labels.Length; i++)
        {
            int l = labels[i];
            if (l == 0) continue;
            size[l]++;
            if (start[l] < 0) start[l] = i;   // 行优先第一个 = 最上面一行最左边
        }
        int biggest = size.Max();
        var rings = new List<List<(int X, int Y)>>();
        for (int l = 1; l <= count; l++)
        {
            if (size[l] < MinPieceFraction * biggest) continue;
            rings.Add(Trace(labels, w, h, l, start[l] % w, start[l] / w));
        }
        // 总点数超了就加大容差再化简
        double tol = 0.5;
        List<List<(int X, int Y)>> simplified;
        while (true)
        {
            simplified = rings.Select(r => Simplify(r, tol)).ToList();
            if (simplified.Sum(r => r.Count) <= maxPoints) break;
            tol *= 1.5;
        }
        return simplified.Where(r => r.Count >= 3).Select(r =>
        {
            var pts = new double[r.Count * 2];
            for (int i = 0; i < r.Count; i++)
            {
                pts[2 * i] = (double)(rect.X + r[i].X) / imgW;
                pts[2 * i + 1] = (double)(rect.Y + r[i].Y) / imgH;
            }
            return pts;
        }).ToList();
    }

    /// <summary>不和外圈连通的背景（洞）填成前景。</summary>
    public static void FillHoles(bool[] fg, int w, int h)
    {
        var outside = new bool[w * h];
        var stack = new Stack<int>();
        void Seed(int x, int y) { int p = y * w + x; if (!fg[p] && !outside[p]) { outside[p] = true; stack.Push(p); } }
        for (int x = 0; x < w; x++) { Seed(x, 0); Seed(x, h - 1); }
        for (int y = 0; y < h; y++) { Seed(0, y); Seed(w - 1, y); }
        while (stack.Count > 0)
        {
            int p = stack.Pop(), x = p % w, y = p / w;
            if (x > 0) Seed(x - 1, y);
            if (x < w - 1) Seed(x + 1, y);
            if (y > 0) Seed(x, y - 1);
            if (y < h - 1) Seed(x, y + 1);
        }
        for (int i = 0; i < fg.Length; i++) if (!outside[i]) fg[i] = true;
    }

    // 方向：0 右、1 下、2 左、3 上（y 向下）。沿像素边走，主体一直在右手边。
    private static readonly int[] s_dx = [1, 0, -1, 0], s_dy = [0, 1, 0, -1];
    // 在角点 (cx, cy) 朝方向 d 看：前方右手边、左手边的像素相对角点的偏移
    private static readonly (int X, int Y)[] s_aheadRight = [(0, 0), (-1, 0), (-1, -1), (0, -1)];
    private static readonly (int X, int Y)[] s_aheadLeft = [(0, -1), (0, 0), (-1, 0), (-1, -1)];

    /// <summary>沿标号 l 的连通块的外边走一圈（从最上面一行最左边那个像素的左上角出发，向右），返回拐点（像素角坐标）。</summary>
    private static List<(int X, int Y)> Trace(int[] labels, int w, int h, int l, int sx, int sy)
    {
        bool In(int x, int y) => (uint)x < (uint)w && (uint)y < (uint)h && labels[y * w + x] == l;
        // 不变式：正要走的这条边，前方右手边的像素在里面、左手边的不在。起点（最上面一行最左边的像素的左上角，向右）满足。
        var pts = new List<(int, int)> { (sx, sy) };
        int cx = sx, cy = sy, d = 0, steps = 0, limit = 4 * (w + 1) * (h + 1) + 8;
        while (++steps < limit)
        {
            cx += s_dx[d]; cy += s_dy[d];
            var (lx, ly) = s_aheadLeft[d];
            var (rx, ry) = s_aheadRight[d];
            // 左边进来了就左转（斜着相连的算一块，和 8 连通标号一致）；右边还在就直走；都不在就右转
            int nd = In(cx + lx, cy + ly) ? (d + 3) % 4 : In(cx + rx, cy + ry) ? d : (d + 1) % 4;
            if (cx == sx && cy == sy && nd == 0) break;
            if (nd != d) pts.Add((cx, cy));
            d = nd;
        }
        return pts;
    }

    /// <summary>闭合折线的 Douglas–Peucker（先在离起点最远的点处切成两段）。</summary>
    private static List<(int X, int Y)> Simplify(List<(int X, int Y)> ring, double tol)
    {
        int n = ring.Count;
        if (n <= 4) return ring;
        int far = 0; double fd = -1;
        for (int i = 1; i < n; i++)
        {
            double dx = ring[i].X - ring[0].X, dy = ring[i].Y - ring[0].Y, dd = dx * dx + dy * dy;
            if (dd > fd) { fd = dd; far = i; }
        }
        var keep = new bool[n];
        keep[0] = keep[far] = true;
        Dp(ring, 0, far, tol, keep);
        Dp(ring, far, n, tol, keep);
        var res = new List<(int, int)>();
        for (int i = 0; i < n; i++) if (keep[i]) res.Add(ring[i]);
        return res;
    }

    private static void Dp(List<(int X, int Y)> r, int a, int b, double tol, bool[] keep)
    {
        // b 可以等于 Count（代表回到 0）
        var pa = r[a]; var pb = r[b % r.Count];
        int idx = -1; double best = tol;
        double dx = pb.X - pa.X, dy = pb.Y - pa.Y, len = Math.Sqrt(dx * dx + dy * dy);
        for (int i = a + 1; i < b; i++)
        {
            double d = len < 1e-9
                ? Math.Sqrt((r[i].X - pa.X) * (r[i].X - pa.X) + (r[i].Y - pa.Y) * (r[i].Y - pa.Y))
                : Math.Abs(dy * (r[i].X - pa.X) - dx * (r[i].Y - pa.Y)) / len;
            if (d > best) { best = d; idx = i; }
        }
        if (idx < 0) return;
        keep[idx] = true;
        Dp(r, a, idx, tol, keep);
        Dp(r, idx, b, tol, keep);
    }

    /// <summary>多边形面积（鞋带公式，像素坐标），测试和检查用。</summary>
    public static double Area(double[] pts, int imgW, int imgH)
    {
        double s = 0;
        int n = pts.Length / 2;
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            s += pts[2 * i] * imgW * pts[2 * j + 1] * imgH - pts[2 * j] * imgW * pts[2 * i + 1] * imgH;
        }
        return Math.Abs(s) / 2;
    }
}
