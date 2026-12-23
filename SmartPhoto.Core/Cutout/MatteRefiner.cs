using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;

namespace SmartPhoto.Core.Cutout;

/// <summary>
/// 透明度图放大回原尺寸、修边、去背景色残留（docs/design/subject-cutout.md 第 3 节第 4 条、第 5 节）。
/// </summary>
public static class MatteRefiner
{
    public const float GuidedEps = 1e-4f;

    /// <summary>导向滤波的半径：原图越大越大（2048 → 4，4032 → 8）。</summary>
    public static int RadiusFor(int fullW, int fullH) => Math.Clamp((int)MathF.Round(Math.Max(fullW, fullH) / 512f), 2, 16);

    /// <summary>
    /// 把分析图（workW × workH）上 <paramref name="workRect"/> 那一块的透明度 <paramref name="workAlpha"/> 放大到原图 <paramref name="full"/>：
    /// 返回原图上的范围（按比例换算、往外多 2 个滤波半径，裁到图里）和那一块的透明度（双线性放大 + 用原图灰度做导向滤波，
    /// 边贴着原图的颜色边界走）。
    /// </summary>
    public static (PixelRect Rect, byte[] Alpha) Upscale(byte[] workAlpha, PixelRect workRect, int workW, int workH, BgraImage full)
    {
        float sx = (float)full.Width / workW, sy = (float)full.Height / workH;
        int r = RadiusFor(full.Width, full.Height);
        var rect = PixelRect.FromEdges((int)MathF.Floor(workRect.X * sx), (int)MathF.Floor(workRect.Y * sy),
                (int)MathF.Ceiling(workRect.Right * sx), (int)MathF.Ceiling(workRect.Bottom * sy))
            .Inflate(2 * r).Intersect(new PixelRect(0, 0, full.Width, full.Height));
        if (rect.IsEmpty) return (default, []);
        int w = rect.Width, h = rect.Height, n = w * h;

        // 分析图上的透明度（0..1），workRect 外面是 0
        var p = new float[n];
        int ww = workRect.Width, wh = workRect.Height;
        var map = new float[ww * wh];
        for (int i = 0; i < map.Length; i++) map[i] = workAlpha[i] / 255f;
        Resample.MapInto(map, ww, wh, workRect.X * sx - rect.X, workRect.Y * sy - rect.Y, ww * sx, wh * sy,
            p, w, 0, 0, w, h, (_, v) => v);
        // MapInto 在 workRect 外面会取边上的值：外面清零
        float ox0 = workRect.X * sx - rect.X, oy0 = workRect.Y * sy - rect.Y, ox1 = ox0 + ww * sx, oy1 = oy0 + wh * sy;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (x + 0.5f < ox0 || x + 0.5f > ox1 || y + 0.5f < oy0 || y + 0.5f > oy1) p[y * w + x] = 0;

        var guide = new float[n];
        var px = full.Pixels;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = ((rect.Y + y) * full.Width + rect.X + x) * 4;
                guide[y * w + x] = (px[o] * 0.114f + px[o + 1] * 0.587f + px[o + 2] * 0.299f) / 255f;
            }
        var q = GuidedFilter(guide, p, w, h, r, GuidedEps);
        var alpha = new byte[n];
        for (int i = 0; i < n; i++) alpha[i] = (byte)Math.Clamp(q[i] * 255f + 0.5f, 0, 255);
        return (rect, alpha);
    }

    /// <summary>灰度导向滤波（He et al.），盒子滤波用积分图。输出夹到 0..1。</summary>
    public static float[] GuidedFilter(float[] I, float[] p, int w, int h, int r, float eps)
    {
        int n = w * h;
        var Ip = new float[n];
        var II = new float[n];
        for (int i = 0; i < n; i++) { Ip[i] = I[i] * p[i]; II[i] = I[i] * I[i]; }
        var mI = BoxMean(I, w, h, r);
        var mp = BoxMean(p, w, h, r);
        var mIp = BoxMean(Ip, w, h, r);
        var mII = BoxMean(II, w, h, r);
        var a = new float[n];
        var b = new float[n];
        for (int i = 0; i < n; i++)
        {
            float cov = mIp[i] - mI[i] * mp[i], v = mII[i] - mI[i] * mI[i];
            a[i] = cov / (v + eps);
            b[i] = mp[i] - a[i] * mI[i];
        }
        var ma = BoxMean(a, w, h, r);
        var mb = BoxMean(b, w, h, r);
        var q = new float[n];
        for (int i = 0; i < n; i++) q[i] = Math.Clamp(ma[i] * I[i] + mb[i], 0, 1);
        return q;
    }

    /// <summary>(2r+1)² 的盒子平均（边上只算图里面的像素）。</summary>
    public static float[] BoxMean(float[] src, int w, int h, int r)
    {
        var sum = new double[(w + 1) * (h + 1)];
        for (int y = 0; y < h; y++)
        {
            double row = 0;
            for (int x = 0; x < w; x++)
            {
                row += src[y * w + x];
                sum[(y + 1) * (w + 1) + x + 1] = sum[y * (w + 1) + x + 1] + row;
            }
        }
        var dst = new float[w * h];
        Parallel.For(0, h, y =>
        {
            int y0 = Math.Max(0, y - r), y1 = Math.Min(h, y + r + 1);
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Max(0, x - r), x1 = Math.Min(w, x + r + 1);
                double s = sum[y1 * (w + 1) + x1] - sum[y0 * (w + 1) + x1] - sum[y1 * (w + 1) + x0] + sum[y0 * (w + 1) + x0];
                dst[y * w + x] = (float)(s / ((x1 - x0) * (y1 - y0)));
            }
        });
        return dst;
    }

    /// <summary>
    /// 去背景色残留：半透明的像素（头发、毛边）看到的颜色 I = a·F + (1 − a)·B。B 取附近「肯定是背景」（透明度 ≤ 0.1）的平均色，
    /// 解出 F = (I − (1 − a)·B) / a；越透明解得越不稳，所以再按 a 往附近「肯定是主体」（透明度 ≥ 0.9）的平均色靠：
    /// 结果 = a·F + (1 − a)·附近主体色。附近找不到背景时 F 就用原色。附近的范围是半径 4、16、64 依次找，找到为止。
    /// 返回 <paramref name="rect"/> 那一块的 BGRA（直通透明度，A = alpha）。
    /// </summary>
    public static byte[] Decontaminate(BgraImage full, PixelRect rect, byte[] alpha)
    {
        int w = rect.Width, h = rect.Height, n = w * h;
        var src = full.Pixels;
        var outp = new byte[n * 4];
        // 附近的平均色在粗一点的格子上算（长边约 1024 格）：大图上快很多，颜色是平均的、看不出差别
        int k = Math.Max(1, (int)Math.Ceiling(Math.Max(w, h) / 1024.0));
        int gw = (w + k - 1) / k, gh = (h + k - 1) / k, gn = gw * gh;
        var fw = new float[gn]; var bw = new float[gn];
        var fc = new[] { new float[gn], new float[gn], new float[gn] };
        var bc = new[] { new float[gn], new float[gn], new float[gn] };
        bool anySoft = false;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x, o = ((rect.Y + y) * full.Width + rect.X + x) * 4, g = y / k * gw + x / k;
                byte a = alpha[i];
                outp[i * 4] = src[o]; outp[i * 4 + 1] = src[o + 1]; outp[i * 4 + 2] = src[o + 2]; outp[i * 4 + 3] = a;
                if (a >= 230) { fw[g]++; for (int c = 0; c < 3; c++) fc[c][g] += src[o + c]; }
                else if (a <= 25) { bw[g]++; for (int c = 0; c < 3; c++) bc[c][g] += src[o + c]; }
                if (a is > 0 and < 230) anySoft = true;
            }
        if (!anySoft) return outp;
        var (F, hasF) = LocalMean(fw, fc, gw, gh, k);
        var (B, hasB) = LocalMean(bw, bc, gw, gh, k);
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x, g = y / k * gw + x / k;
                byte a8 = alpha[i];
                if (a8 == 0 || a8 >= 230 || !hasF[g]) continue;
                float a = a8 / 255f;
                for (int c = 0; c < 3; c++)
                {
                    float I = outp[i * 4 + c];
                    float f = hasB[g] ? Math.Clamp((I - (1 - a) * B[c][g]) / a, 0, 255) : I;
                    outp[i * 4 + c] = (byte)Math.Clamp(a * f + (1 - a) * F[c][g] + 0.5f, 0, 255);
                }
            }
        });
        return outp;
    }

    /// <summary>每格附近（原图上半径 4、16、64 依次找，换算到格子）有权重的像素的平均色。<paramref name="wgt"/>、<paramref name="col"/> 是每格的和。</summary>
    private static (float[][] Mean, bool[] Found) LocalMean(float[] wgt, float[][] col, int w, int h, int k)
    {
        int n = w * h;
        var mean = new[] { new float[n], new float[n], new float[n] };
        var found = new bool[n];
        foreach (int radius in (ReadOnlySpan<int>)[4, 16, 64])
        {
            int r = Math.Max(1, (int)Math.Round((double)radius / k));
            var mw = BoxMean(wgt, w, h, r);
            var m = col.Select(c => BoxMean(c, w, h, r)).ToArray();
            for (int i = 0; i < n; i++)
            {
                if (found[i] || mw[i] < 1e-4f) continue;
                found[i] = true;
                for (int c = 0; c < 3; c++) mean[c][i] = m[c][i] / mw[i];
            }
            if (Array.TrueForAll(found, f => f)) break;
        }
        return (mean, found);
    }
}
