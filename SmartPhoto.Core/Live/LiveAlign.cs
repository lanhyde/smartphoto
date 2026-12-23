using System.Numerics;

namespace SmartPhoto.Core.Live;

/// <summary>
/// 一段实况视频的对齐结果（docs/design/live-effects.md 第 4 节）。
/// <see cref="Shifts"/>[i]：第 i 帧相对中间那一帧挪了多少，按画面宽、高的比例（和分辨率无关）——
/// 画第 i 帧时，输出的 (x, y) 取这一帧的 (x + dx·宽, y + dy·高)。
/// <see cref="Margin"/>：四边各裁掉多少（0–<see cref="LiveAlign.MaxMargin"/>，宽高一样的比例），裁完放大回原来的大小。
/// <see cref="Failed"/>：一大半算不准，没对齐（都是 0，不裁边）。
/// </summary>
public sealed record LiveAlignment(IReadOnlyList<(double Dx, double Dy)> Shifts, double Margin, bool Failed)
{
    public static LiveAlignment None(int frames) => new([.. Enumerable.Repeat((0.0, 0.0), frames)], 0, false);
}

/// <summary>
/// 对齐（防抖）：相邻两帧之间挪了多少（相位相关，整张画面一起算，只算平移），离群的一步换成前后几步的中位数，
/// 再从中间那一帧往两边加起来。第 0 步：加旋转反而更糊；每帧直接和中间那帧比，离得远的不像了，算不准。
/// </summary>
public static class LiveAlign
{
    /// <summary>算位移用的小图边长（2 的幂，FFT 要）。</summary>
    public const int Size = 256;

    /// <summary>一步和前后各 <see cref="Neighbors"/> 步的中位数差这么多（小图上的像素）就算离群。</summary>
    public const double OutlierPx = 1.5;
    public const int Neighbors = 3;

    /// <summary>相位相关的峰值低于它算「算不准」。</summary>
    public const double MinPeak = 0.05;

    /// <summary>四边最多裁这么多（第 0 步的 20 张最多要 7.7%）。</summary>
    public const double MaxMargin = 0.10;

    /// <summary>对齐一段视频的帧（缩小的灰度，大小都一样）。</summary>
    public static LiveAlignment Align(IReadOnlyList<GrayFrame> frames)
    {
        int n = frames.Count;
        if (n == 0) return LiveAlignment.None(0);
        int w = frames[0].Width, h = frames[0].Height;
        var sx = new double[n];
        var sy = new double[n];
        var trusted = new bool[n];
        trusted[0] = true;
        for (int k = 1; k < n; k++)
        {
            var (dx, dy, peak) = PhaseCorrelate(frames[k - 1], frames[k]);
            sx[k] = dx; sy[k] = dy; trusted[k] = peak >= MinPeak;
        }
        // 离群的一步：和前后几步的中位数比（中位数不受它自己影响太多）
        int replaced = 0;
        var fx = (double[])sx.Clone();
        var fy = (double[])sy.Clone();
        for (int k = 1; k < n; k++)
        {
            int lo = Math.Max(1, k - Neighbors), hi = Math.Min(n, k + Neighbors + 1);
            double mx = Median(sx, lo, hi), my = Median(sy, lo, hi);
            if (!trusted[k] || Math.Sqrt((sx[k] - mx) * (sx[k] - mx) + (sy[k] - my) * (sy[k] - my)) > OutlierPx)
            {
                fx[k] = mx; fy[k] = my; replaced++;
            }
        }
        if (n > 2 && replaced * 2 > n - 1) return LiveAlignment.None(n) with { Failed = true };

        var cx = new double[n];
        var cy = new double[n];
        for (int k = 1; k < n; k++) { cx[k] = cx[k - 1] + fx[k]; cy[k] = cy[k - 1] + fy[k]; }
        int mid = n / 2;
        var shifts = new (double, double)[n];
        double margin = 0;
        for (int k = 0; k < n; k++)
        {
            double dx = (cx[k] - cx[mid]) / w, dy = (cy[k] - cy[mid]) / h;
            shifts[k] = (dx, dy);
            margin = Math.Max(margin, Math.Max(Math.Abs(dx), Math.Abs(dy)));
        }
        return new LiveAlignment(shifts, Math.Min(margin, MaxMargin), false);
    }

    /// <summary>
    /// <paramref name="b"/> 相对 <paramref name="a"/> 挪了多少（b 里 (x + dx, y + dy) 是 a 里 (x, y) 的东西）和相位相关的峰值（0–1，越高越可信）。
    /// 两帧边长都要是 2 的幂。
    /// </summary>
    public static (double Dx, double Dy, double Peak) PhaseCorrelate(GrayFrame a, GrayFrame b)
    {
        int w = a.Width, h = a.Height;
        if (b.Width != w || b.Height != h) throw new ArgumentException(L("两帧大小不一致"));
        if (!BitOperations.IsPow2(w) || !BitOperations.IsPow2(h)) throw new ArgumentException(L("边长必须是 2 的幂"));
        var A = Windowed(a);
        var B = Windowed(b);
        Fft2(A, w, h, inverse: false);
        Fft2(B, w, h, inverse: false);
        for (int i = 0; i < A.Length; i++)
        {
            var r = Complex.Conjugate(A[i]) * B[i];
            double m = r.Magnitude;
            A[i] = m > 1e-12 ? r / m : Complex.Zero;
        }
        Fft2(A, w, h, inverse: true);
        int best = 0;
        for (int i = 1; i < A.Length; i++) if (A[i].Real > A[best].Real) best = i;
        int px = best % w, py = best / w;
        double peak = A[best].Real;
        double Sub(Func<int, double> at, int c, int len)
        {
            double l = at((c - 1 + len) % len), m = at(c), r = at((c + 1) % len);
            double d = l - 2 * m + r;
            return c + (Math.Abs(d) > 1e-12 ? 0.5 * (l - r) / d : 0);
        }
        double dx = Sub(x => A[py * w + x].Real, px, w);
        double dy = Sub(y => A[y * w + px].Real, py, h);
        if (dx > w / 2.0) dx -= w;
        if (dy > h / 2.0) dy -= h;
        return (dx, dy, peak);
    }

    private static Complex[] Windowed(GrayFrame f)
    {
        int w = f.Width, h = f.Height;
        double mean = 0;
        foreach (var v in f.Pixels) mean += v;
        mean /= f.Pixels.Length;
        var c = new Complex[w * h];
        for (int y = 0; y < h; y++)
        {
            double wy = 0.5 - 0.5 * Math.Cos(2 * Math.PI * y / (h - 1));
            for (int x = 0; x < w; x++)
            {
                double wx = 0.5 - 0.5 * Math.Cos(2 * Math.PI * x / (w - 1));
                c[y * w + x] = new Complex((f[x, y] - mean) * wx * wy, 0);
            }
        }
        return c;
    }

    /// <summary>二维 FFT（先每一行，再每一列）；逆变换除以 w·h。</summary>
    private static void Fft2(Complex[] data, int w, int h, bool inverse)
    {
        var row = new Complex[w];
        for (int y = 0; y < h; y++)
        {
            Array.Copy(data, y * w, row, 0, w);
            Fft(row, inverse);
            Array.Copy(row, 0, data, y * w, w);
        }
        var col = new Complex[h];
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++) col[y] = data[y * w + x];
            Fft(col, inverse);
            for (int y = 0; y < h; y++) data[y * w + x] = col[y];
        }
        if (inverse)
        {
            double s = 1.0 / (w * h);
            for (int i = 0; i < data.Length; i++) data[i] *= s;
        }
    }

    /// <summary>一维基 2 FFT（原地）。</summary>
    private static void Fft(Complex[] a, bool inverse)
    {
        int n = a.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (a[i], a[j]) = (a[j], a[i]);
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
            var wl = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (int i = 0; i < n; i += len)
            {
                var wn = Complex.One;
                for (int j = 0; j < len / 2; j++)
                {
                    var u = a[i + j];
                    var v = a[i + j + len / 2] * wn;
                    a[i + j] = u + v;
                    a[i + j + len / 2] = u - v;
                    wn *= wl;
                }
            }
        }
    }

    private static double Median(double[] v, int from, int to)
    {
        var s = v[from..to];
        Array.Sort(s);
        int n = s.Length;
        return n == 0 ? 0 : n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
    }
}
