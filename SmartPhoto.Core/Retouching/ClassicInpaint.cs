using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Retouching;

/// <summary>
/// 没有修补模型时的补法（docs/design/retouch.md 第 3.2 节）：快速行进法（Telea 2004，不带梯度项的简化版）
/// 从洞的边上往里一圈一圈填，每个像素取周围已知像素按距离和先后加权的平均；填完再加一点从洞外随机取的高频纹理，
/// 免得补出来一块光滑的。天空、皮肤这种平的地方补得好，有纹理的地方能看出斑（第 0 步）。
/// 纯 CPU、确定的（同样的输入和 seed 得到同样的结果）。
/// </summary>
public static class ClassicInpaint
{
    /// <summary>每个像素看周围多远的已知像素。</summary>
    public const int Radius = 6;
    /// <summary>纹理的强度（高频乘这个数加上去）。</summary>
    public const double Grain = 0.8;

    /// <summary>
    /// 在 <paramref name="img"/> 的 <paramref name="region"/> 里，把 <paramref name="hole"/>（region 大小，非 0 = 要补）补上。
    /// 洞要离 region 的边留一圈已知像素（调用方把 region 往外扩 <see cref="Radius"/> + 2）。
    /// </summary>
    public static void Fill(BgraImage img, PixelRect region, byte[] hole, int seed)
    {
        region = region.Intersect(new PixelRect(0, 0, img.Width, img.Height));
        int W = region.Width, H = region.Height;
        if (W <= 0 || H <= 0 || hole.Length < W * H) return;
        const byte Known = 0, Band = 1, Inside = 2;
        var flag = new byte[W * H];
        var T = new float[W * H];
        var col = new float[W * H * 3];
        int holes = 0;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x, p = ((region.Y + y) * img.Width + region.X + x) * 4;
                for (int c = 0; c < 3; c++) col[i * 3 + c] = img.Pixels[p + c];
                if (hole[i] != 0) { flag[i] = Inside; T[i] = float.MaxValue; holes++; }
            }
        if (holes == 0 || holes == W * H) return;

        var pq = new PriorityQueue<int, float>();
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int i = y * W + x;
                if (flag[i] != Known) continue;
                if ((x > 0 && flag[i - 1] == Inside) || (x < W - 1 && flag[i + 1] == Inside) ||
                    (y > 0 && flag[i - W] == Inside) || (y < H - 1 && flag[i + W] == Inside))
                {
                    flag[i] = Band;
                    pq.Enqueue(i, 0);
                }
            }

        Span<int> dxs = [1, -1, 0, 0], dys = [0, 0, 1, -1];
        while (pq.TryDequeue(out int i, out _))
        {
            if (flag[i] == Known) continue;
            flag[i] = Known;
            int x = i % W, y = i / W;
            for (int k = 0; k < 4; k++)
            {
                int nx = x + dxs[k], ny = y + dys[k];
                if ((uint)nx >= (uint)W || (uint)ny >= (uint)H) continue;
                int j = ny * W + nx;
                if (flag[j] != Inside) continue;
                float t = float.MaxValue;
                t = Math.Min(t, Solve(nx - 1, ny, nx, ny - 1));
                t = Math.Min(t, Solve(nx + 1, ny, nx, ny - 1));
                t = Math.Min(t, Solve(nx - 1, ny, nx, ny + 1));
                t = Math.Min(t, Solve(nx + 1, ny, nx, ny + 1));
                T[j] = t;
                flag[j] = Band;
                Paint(nx, ny);
                pq.Enqueue(j, t);
            }
        }

        // 纹理：洞里每个像素加上洞外随机一个像素的高频（它减去周围 3×3 的平均）
        var known = new List<int>();
        for (int y = 1; y < H - 1; y++)
            for (int x = 1; x < W - 1; x++)
                if (hole[y * W + x] == 0) known.Add(y * W + x);
        var rnd = new Random(seed);
        var orig = (float[])col.Clone();
        for (int i = 0; i < W * H; i++)
        {
            if (hole[i] == 0) continue;
            int o = ((region.Y + i / W) * img.Width + region.X + i % W) * 4;
            for (int c = 0; c < 3; c++)
            {
                double v = orig[i * 3 + c];
                if (known.Count > 0)
                {
                    int j = known[rnd.Next(known.Count)];
                    double mean = 0;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                            mean += orig[(j + dy * W + dx) * 3 + c];
                    v += Grain * (orig[j * 3 + c] - mean / 9);
                }
                img.Pixels[o + c] = (byte)Math.Clamp(Math.Round(v), 0, 255);
            }
        }
        return;

        float Solve(int ax, int ay, int bx, int by)
        {
            float a = TimeAt(ax, ay), b = TimeAt(bx, by);
            if (a == float.MaxValue && b == float.MaxValue) return float.MaxValue;
            if (a == float.MaxValue || b == float.MaxValue) return Math.Min(a, b) + 1;
            float d = 2 - (a - b) * (a - b);
            return d > 0 ? (a + b + MathF.Sqrt(d)) / 2 : Math.Min(a, b) + 1;
        }

        float TimeAt(int x, int y) =>
            (uint)x >= (uint)W || (uint)y >= (uint)H || flag[y * W + x] == Inside ? float.MaxValue : T[y * W + x];

        void Paint(int x, int y)
        {
            int i = y * W + x;
            double s0 = 0, s1 = 0, s2 = 0, ws = 0;
            for (int yy = Math.Max(0, y - Radius); yy <= Math.Min(H - 1, y + Radius); yy++)
                for (int xx = Math.Max(0, x - Radius); xx <= Math.Min(W - 1, x + Radius); xx++)
                {
                    int j = yy * W + xx;
                    if (j == i || flag[j] == Inside) continue;
                    int dx = x - xx, dy = y - yy, d2 = dx * dx + dy * dy;
                    if (d2 > Radius * Radius) continue;
                    double w = 1.0 / d2 / (1 + Math.Abs(T[j] - T[i]));
                    s0 += w * col[j * 3]; s1 += w * col[j * 3 + 1]; s2 += w * col[j * 3 + 2];
                    ws += w;
                }
            if (ws <= 0) return;
            col[i * 3] = (float)(s0 / ws); col[i * 3 + 1] = (float)(s1 / ws); col[i * 3 + 2] = (float)(s2 / ws);
        }
    }
}
