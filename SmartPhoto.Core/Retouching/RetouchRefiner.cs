using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Retouching;

/// <summary>
/// 补完再细化（docs/design/retouch.md 第 3.1 节）：模型在 512 上补，放大回原尺寸以后是软的（放大几倍就糊几倍）。
/// 这里在原分辨率上把细节「换成照片里真有的」：
///   · 多尺度 PatchMatch（Barnes 2009）+ 投票（Wexler 2007），从涂的地方周围没涂的像素里找相似的小块拼出来；
///   · 找的时候除了和现在的结果比，还和模型的结果（模糊后）比，所以大的结构、颜色跟着模型走，不会拼成别的东西；
///   · 最后只取拼出来的高频，低频还用模型的：final = 拼的 + 模糊(模型) − 模糊(拼的)。
/// 只在放大倍数 &gt; <see cref="MinUpscale"/> 时做（小块本来就在原尺寸上补，不糊）。
/// </summary>
public static class RetouchRefiner
{
    /// <summary>模型结果放大倍数超过它才细化。</summary>
    public const double MinUpscale = 1.3;
    public const int PatchRadius = 3;          // 7×7 的小块
    /// <summary>最粗一层的边长不超过它（在这一层全图随机找，更细的层只在附近找）。</summary>
    private const int TopSide = 320;
    /// <summary>更细的层随机搜索的最大半径（像素）。</summary>
    private const int LocalRadius = 24;

    /// <summary>
    /// 细化 <paramref name="img"/> 里 <paramref name="hole"/> ≠ 0 的像素（已经填好模型放大后的结果，就地改）。
    /// <paramref name="up"/>：模型结果放大了几倍（块的边长 / 512）。
    /// </summary>
    public static void Refine(BgraImage img, byte[] hole, double up, int seed, CancellationToken ct = default)
    {
        if (up <= MinUpscale) return;
        int W = img.Width, H = img.Height;
        if (Array.IndexOf(hole, (byte)0) < 0) return;   // 没有可以取样的地方

        // 金字塔：最粗一层大约是模型的分辨率，每层 ×2 到原尺寸
        int coarse = Math.Max(0, (int)Math.Floor(Math.Log2(up)));
        while (Math.Max(W, H) >> coarse > TopSide) coarse++;
        var levels = new Level[coarse + 1];
        levels[0] = Level.FromImage(img, hole);
        for (int i = 1; i <= coarse; i++)
        {
            if (levels[i - 1].W < 24 || levels[i - 1].H < 24) { Array.Resize(ref levels, i); break; }
            levels[i] = levels[i - 1].Half();
        }
        int top = levels.Length - 1;

        // 引导图：模型结果按它本来的模糊程度再糊一下（这一层像素里的模糊半径 = 0.5 × 放大倍数 / 2^层）
        for (int i = 0; i <= top; i++)
        {
            var lv = levels[i];
            double sigma = 0.5 * up / (1 << i);
            lv.Guide = sigma >= 0.5 ? Blur(lv.Coarse, lv.W, lv.H, sigma) : (float[])lv.Coarse.Clone();
        }

        var rng = new Random(seed);
        int[]? nnf = null;
        for (int i = top; i >= 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            var lv = levels[i];
            lv.Prepare();
            if (lv.TargetCount == 0 || lv.SourceCount == 0) { nnf = null; continue; }
            float[] est;
            bool fresh = nnf is null;
            if (fresh)
            {
                nnf = lv.RandomNnf(rng);
                est = (float[])lv.Coarse.Clone();
            }
            else
            {
                nnf = lv.UpsampleNnf(levels[i + 1], nnf!, rng);
                est = (float[])lv.Coarse.Clone();
                var dist0 = lv.Distances(nnf, est);
                lv.Vote(nnf, dist0, est);
            }
            // 最粗一层从随机开始，多走几轮、全图找；更细的层从上一层接着，少走几轮、只在附近找
            int iters = fresh ? 4 : 2;
            int maxRad = fresh ? Math.Max(lv.W, lv.H) : LocalRadius;
            int passes = i == 0 ? 2 : 3;
            for (int it = 0; it < iters; it++)
            {
                ct.ThrowIfCancellationRequested();
                var dist = lv.Distances(nnf, est);
                lv.PatchMatch(nnf, dist, est, seed + i * 31 + it, passes, maxRad);
                lv.Vote(nnf, dist, est);
            }
            // 最细一层：每个像素取盖住它的小块里最像的那一块的像素，不平均（平均会糊，Newson 2014）
            if (i == 0)
            {
                var dist = lv.Distances(nnf, est);
                lv.PatchMatch(nnf, dist, est, seed + 999, 1, maxRad);
                lv.VoteBest(nnf, dist, est);
            }
            lv.Estimate = est;
        }

        var fine = levels[0];
        if (fine.Estimate is not { } e) return;
        // 低频用模型的，高频用拼出来的
        double s0 = 0.5 * up;
        var be = Blur(e, W, H, s0);
        var bc = Blur(fine.Coarse, W, H, s0);
        for (int p = 0; p < W * H; p++)
        {
            if (hole[p] == 0) continue;
            for (int c = 0; c < 3; c++)
            {
                float v = e[p * 4 + c] + bc[p * 4 + c] - be[p * 4 + c];
                img.Pixels[p * 4 + c] = (byte)Math.Clamp(MathF.Round(v), 0, 255);
            }
        }
    }

    /// <summary>可分离的高斯模糊（4 通道交错的 float，第 4 个通道不用）。</summary>
    internal static float[] Blur(float[] src, int w, int h, double sigma)
    {
        int r = Math.Max(1, (int)Math.Ceiling(sigma * 3));
        var k = new float[2 * r + 1];
        double sum = 0;
        for (int i = -r; i <= r; i++) { k[i + r] = (float)Math.Exp(-i * i / (2 * sigma * sigma)); sum += k[i + r]; }
        for (int i = 0; i < k.Length; i++) k[i] /= (float)sum;
        var tmp = new float[src.Length];
        var dst = new float[src.Length];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                var acc = Vector128<float>.Zero;
                for (int i = -r; i <= r; i++)
                {
                    int xx = Math.Clamp(x + i, 0, w - 1);
                    acc += Vector128.LoadUnsafe(ref src[0], (nuint)((y * w + xx) * 4)) * k[i + r];
                }
                acc.StoreUnsafe(ref tmp[0], (nuint)((y * w + x) * 4));
            }
        });
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                var acc = Vector128<float>.Zero;
                for (int i = -r; i <= r; i++)
                {
                    int yy = Math.Clamp(y + i, 0, h - 1);
                    acc += Vector128.LoadUnsafe(ref tmp[0], (nuint)((yy * w + x) * 4)) * k[i + r];
                }
                acc.StoreUnsafe(ref dst[0], (nuint)((y * w + x) * 4));
            }
        });
        return dst;
    }

    /// <summary>金字塔的一层。</summary>
    private sealed class Level
    {
        public int W, H;
        public float[] Coarse = [];     // 模型放大后的结果（洞里）+ 原图（洞外），每像素 4 个 float（B G R 0）
        public bool[] Hole = [];
        public float[] Guide = [];
        public float[]? Estimate;
        // 目标：小块碰到洞的中心；源：整个小块都在洞外、在图里的中心
        public int[] Targets = [];
        public bool[] IsTarget = [];
        public int[] Sources = [];
        public bool[] IsSource = [];
        public int TargetCount => Targets.Length;
        public int SourceCount => Sources.Length;

        public static Level FromImage(BgraImage img, byte[] hole)
        {
            int n = img.Width * img.Height;
            var lv = new Level { W = img.Width, H = img.Height, Coarse = new float[n * 4], Hole = new bool[n] };
            for (int p = 0; p < n; p++)
            {
                lv.Coarse[p * 4] = img.Pixels[p * 4];
                lv.Coarse[p * 4 + 1] = img.Pixels[p * 4 + 1];
                lv.Coarse[p * 4 + 2] = img.Pixels[p * 4 + 2];
                lv.Hole[p] = hole[p] != 0;
            }
            return lv;
        }

        /// <summary>缩小一半：颜色 2×2 平均；四个里有一个是洞就算洞。</summary>
        public Level Half()
        {
            int w = (W + 1) / 2, h = (H + 1) / 2;
            var lv = new Level { W = w, H = h, Coarse = new float[w * h * 4], Hole = new bool[w * h] };
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float a = 0, b = 0, c = 0; int cnt = 0; bool hl = false;
                    for (int dy = 0; dy < 2; dy++)
                        for (int dx = 0; dx < 2; dx++)
                        {
                            int sx = 2 * x + dx, sy = 2 * y + dy;
                            if (sx >= W || sy >= H) continue;
                            int o = sy * W + sx;
                            a += Coarse[o * 4]; b += Coarse[o * 4 + 1]; c += Coarse[o * 4 + 2]; cnt++;
                            hl |= Hole[o];
                        }
                    int d = y * w + x;
                    lv.Coarse[d * 4] = a / cnt; lv.Coarse[d * 4 + 1] = b / cnt; lv.Coarse[d * 4 + 2] = c / cnt;
                    lv.Hole[d] = hl;
                }
            return lv;
        }

        public void Prepare()
        {
            const int R = PatchRadius;
            int n = W * H;
            // 洞的积分图：判断一个小块里有没有洞
            var integ = new int[(W + 1) * (H + 1)];
            for (int y = 0; y < H; y++)
            {
                int row = 0;
                for (int x = 0; x < W; x++)
                {
                    row += Hole[y * W + x] ? 1 : 0;
                    integ[(y + 1) * (W + 1) + x + 1] = integ[y * (W + 1) + x + 1] + row;
                }
            }
            int HoleIn(int x0, int y0, int x1, int y1)
            {
                x0 = Math.Max(0, x0); y0 = Math.Max(0, y0); x1 = Math.Min(W, x1); y1 = Math.Min(H, y1);
                if (x1 <= x0 || y1 <= y0) return 0;
                return integ[y1 * (W + 1) + x1] - integ[y0 * (W + 1) + x1] - integ[y1 * (W + 1) + x0] + integ[y0 * (W + 1) + x0];
            }
            IsTarget = new bool[n];
            IsSource = new bool[n];
            var t = new List<int>();
            var s = new List<int>();
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int holes = HoleIn(x - R, y - R, x + R + 1, y + R + 1);
                    if (holes > 0) { IsTarget[y * W + x] = true; t.Add(y * W + x); }
                    else if (x >= R && y >= R && x < W - R && y < H - R) { IsSource[y * W + x] = true; s.Add(y * W + x); }
                }
            Targets = t.ToArray();
            Sources = s.ToArray();
        }

        public int[] RandomNnf(Random rng)
        {
            var nnf = new int[W * H];
            Array.Fill(nnf, -1);
            foreach (var t in Targets) nnf[t] = Sources[rng.Next(Sources.Length)];
            return nnf;
        }

        public int[] UpsampleNnf(Level coarser, int[] cn, Random rng)
        {
            var nnf = new int[W * H];
            Array.Fill(nnf, -1);
            foreach (var t in Targets)
            {
                int x = t % W, y = t / W;
                int cx = Math.Min(x / 2, coarser.W - 1), cy = Math.Min(y / 2, coarser.H - 1);
                int cs = cn[cy * coarser.W + cx];
                int cand = -1;
                if (cs >= 0)
                {
                    int sx = (cs % coarser.W) * 2 + (x & 1), sy = (cs / coarser.W) * 2 + (y & 1);
                    if (sx < W && sy < H && IsSource[sy * W + sx]) cand = sy * W + sx;
                }
                nnf[t] = cand >= 0 ? cand : Sources[rng.Next(Sources.Length)];
            }
            return nnf;
        }

        /// <summary>目标中心 t 的小块和源中心 s 的小块的距离（颜色 + 引导），超过 cutoff 就提前停。</summary>
        private float Dist(int t, int s, float[] est, float cutoff)
        {
            const int R = PatchRadius;
            int tx = t % W, ty = t / W, sx = s % W, sy = s / W;
            ref float e = ref MemoryMarshal.GetArrayDataReference(est);
            ref float c = ref MemoryMarshal.GetArrayDataReference(Coarse);
            ref float g = ref MemoryMarshal.GetArrayDataReference(Guide);
            int x0 = Math.Max(-R, -tx), x1 = Math.Min(R, W - 1 - tx);
            float d = 0;
            for (int dy = -R; dy <= R; dy++)
            {
                int yy = ty + dy;
                if (yy < 0 || yy >= H) continue;
                var acc = Vector128<float>.Zero;
                int a = (yy * W + tx + x0) * 4, b = ((sy + dy) * W + sx + x0) * 4;
                for (int dx = x0; dx <= x1; dx++, a += 4, b += 4)
                {
                    var de = Vector128.LoadUnsafe(ref e, (nuint)a) - Vector128.LoadUnsafe(ref c, (nuint)b);
                    var dg = Vector128.LoadUnsafe(ref g, (nuint)a) - Vector128.LoadUnsafe(ref g, (nuint)b);
                    acc += de * de + dg * dg;
                }
                d += Vector128.Sum(acc);
                if (d > cutoff) return d;
            }
            return d;
        }

        public float[] Distances(int[] nnf, float[] est)
        {
            var dist = new float[W * H];
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, Targets.Length), r =>
            {
                for (int i = r.Item1; i < r.Item2; i++) { int t = Targets[i]; dist[t] = Dist(t, nnf[t], est, float.MaxValue); }
            });
            return dist;
        }

        /// <summary>
        /// PatchMatch：按行分成几条并行，每条里顺着（偶数遍）/ 倒着（奇数遍）传播 + 随机搜索。
        /// 条数只看图高、传播不跨条，所以结果和机器有几个核无关、每次一样。
        /// </summary>
        public void PatchMatch(int[] nnf, float[] dist, float[] est, int seed, int passes, int maxRad)
        {
            int bands = Math.Clamp(H / 32, 1, 64);
            for (int pass = 0; pass < passes; pass++)
            {
                bool fwd = pass % 2 == 0;
                Parallel.For(0, bands, band =>
                {
                    var rng = new Random(seed * 7919 + pass * 104729 + band);
                    int y0 = band * H / bands, y1 = (band + 1) * H / bands;
                    for (int yi = 0; yi < y1 - y0; yi++)
                    {
                        int y = fwd ? y0 + yi : y1 - 1 - yi;
                        for (int xi = 0; xi < W; xi++)
                        {
                            int x = fwd ? xi : W - 1 - xi;
                            int t = y * W + x;
                            if (!IsTarget[t]) continue;
                            int best = nnf[t]; float bd = dist[t];
                            // 传播：左（右）、上（下）邻居的匹配挪一格
                            int step = fwd ? -1 : 1;
                            Try(x + step, y, -step, 0);
                            if (y + step >= y0 && y + step < y1) Try(x, y + step, 0, -step);
                            // 随机搜索：半径从整张图一路减半
                            int bx = best % W, by = best / W;
                            for (int rad = maxRad; rad >= 1; rad /= 2)
                            {
                                int cx = bx + rng.Next(-rad, rad + 1), cy = by + rng.Next(-rad, rad + 1);
                                if ((uint)cx >= (uint)W || (uint)cy >= (uint)H) continue;
                                int c = cy * W + cx;
                                if (!IsSource[c]) continue;
                                float d = Dist(t, c, est, bd);
                                if (d < bd) { bd = d; best = c; bx = cx; by = cy; }
                            }
                            nnf[t] = best; dist[t] = bd;

                            void Try(int nx, int ny, int ox, int oy)
                            {
                                if ((uint)nx >= (uint)W || (uint)ny >= (uint)H) return;
                                int n = ny * W + nx;
                                if (!IsTarget[n]) return;
                                int ns = nnf[n];
                                if (ns < 0) return;
                                int sx = ns % W + ox, sy = ns / W + oy;
                                if ((uint)sx >= (uint)W || (uint)sy >= (uint)H) return;
                                int c = sy * W + sx;
                                if (!IsSource[c] || c == best) return;
                                float d = Dist(t, c, est, bd);
                                if (d < bd) { bd = d; best = c; }
                            }
                        }
                    }
                });
            }
        }

        /// <summary>最后一步：洞里每个像素取盖住它的小块里距离最小的那一块对应的像素。</summary>
        public void VoteBest(int[] nnf, float[] dist, float[] est)
        {
            const int R = PatchRadius;
            var outp = (float[])est.Clone();
            Parallel.For(0, H, y =>
            {
                for (int x = 0; x < W; x++)
                {
                    int p = y * W + x;
                    if (!Hole[p]) continue;
                    float bd = float.MaxValue; int bo = -1;
                    for (int dy = -R; dy <= R; dy++)
                    {
                        int ty = y + dy;
                        if (ty < 0 || ty >= H) continue;
                        for (int dx = -R; dx <= R; dx++)
                        {
                            int tx = x + dx;
                            if (tx < 0 || tx >= W) continue;
                            int t = ty * W + tx;
                            if (!IsTarget[t] || nnf[t] < 0 || dist[t] >= bd) continue;
                            int s = nnf[t];
                            bd = dist[t]; bo = ((s / W - dy) * W + s % W - dx) * 4;
                        }
                    }
                    if (bo >= 0) { outp[p * 4] = Coarse[bo]; outp[p * 4 + 1] = Coarse[bo + 1]; outp[p * 4 + 2] = Coarse[bo + 2]; }
                }
            });
            Array.Copy(outp, est, est.Length);
        }

        /// <summary>投票：洞里每个像素 = 盖住它的各个小块对应像素的加权平均（距离小的权重大）。</summary>
        public void Vote(int[] nnf, float[] dist, float[] est)
        {
            const int R = PatchRadius;
            // 权重的尺度：距离的 75 百分位（Wexler 2007）
            var sample = new List<float>();
            int stepS = Math.Max(1, Targets.Length / 4000);
            for (int i = 0; i < Targets.Length; i += stepS) sample.Add(dist[Targets[i]]);
            sample.Sort();
            float sigma2 = Math.Max(1f, sample.Count > 0 ? sample[(int)(sample.Count * 0.75)] : 1f);
            var outp = (float[])est.Clone();
            Parallel.For(0, H, y =>
            {
                for (int x = 0; x < W; x++)
                {
                    int p = y * W + x;
                    if (!Hole[p]) continue;
                    double a = 0, b = 0, c = 0, ws = 0;
                    for (int dy = -R; dy <= R; dy++)
                    {
                        int ty = y + dy;
                        if (ty < 0 || ty >= H) continue;
                        for (int dx = -R; dx <= R; dx++)
                        {
                            int tx = x + dx;
                            if (tx < 0 || tx >= W) continue;
                            int t = ty * W + tx;
                            if (!IsTarget[t]) continue;
                            int s = nnf[t];
                            if (s < 0) continue;
                            int sx = s % W - dx, sy = s / W - dy;   // 源小块里对应 p 的像素
                            int o = (sy * W + sx) * 4;
                            double wgt = Math.Exp(-dist[t] / (2 * sigma2));
                            a += Coarse[o] * wgt; b += Coarse[o + 1] * wgt; c += Coarse[o + 2] * wgt; ws += wgt;
                        }
                    }
                    if (ws > 1e-12)
                    {
                        outp[p * 4] = (float)(a / ws); outp[p * 4 + 1] = (float)(b / ws); outp[p * 4 + 2] = (float)(c / ws);
                    }
                }
            });
            Array.Copy(outp, est, est.Length);
        }
    }
}
