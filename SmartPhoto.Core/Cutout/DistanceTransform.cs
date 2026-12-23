namespace SmartPhoto.Core.Cutout;

/// <summary>精确的欧氏距离变换（Felzenszwalb &amp; Huttenlocher，先按列再按行，O(像素数)）。</summary>
public static class DistanceTransform
{
    private const float Inf = 1e20f;

    /// <summary>每个像素到最近的 <paramref name="seed"/> 像素的距离的平方（像素中心之间）；一个种子都没有时是很大的数。</summary>
    public static float[] ToNearest(bool[] seed, int w, int h)
    {
        var d = new float[w * h];
        for (int i = 0; i < d.Length; i++) d[i] = seed[i] ? 0 : Inf;
        Parallel.For(0, w, () => (new float[h], new float[h], new int[h], new float[h + 1]), (x, _, buf) =>
        {
            var (f, outp, v, z) = buf;
            for (int y = 0; y < h; y++) f[y] = d[y * w + x];
            OneD(f, h, outp, v, z);
            for (int y = 0; y < h; y++) d[y * w + x] = outp[y];
            return buf;
        }, _ => { });
        Parallel.For(0, h, () => (new float[w], new float[w], new int[w], new float[w + 1]), (y, _, buf) =>
        {
            var (f, outp, v, z) = buf;
            Array.Copy(d, y * w, f, 0, w);
            OneD(f, w, outp, v, z);
            Array.Copy(outp, 0, d, y * w, w);
            return buf;
        }, _ => { });
        return d;
    }

    // 两条抛物线（顶点在 q、p）的交点；用 double 算，f 是「无穷大」时也不会丢掉 q²
    private static float Intersect(float[] f, int q, int p) =>
        (float)(((double)f[q] + (double)q * q - ((double)f[p] + (double)p * p)) / (2.0 * q - 2.0 * p));

    private static void OneD(float[] f, int n, float[] d, int[] v, float[] z)
    {
        int k = 0;
        v[0] = 0; z[0] = -Inf; z[1] = Inf;
        for (int q = 1; q < n; q++)
        {
            float s = Intersect(f, q, v[k]);
            while (s <= z[k])
            {
                k--;
                s = Intersect(f, q, v[k]);
            }
            k++;
            v[k] = q; z[k] = s; z[k + 1] = Inf;
        }
        k = 0;
        for (int q = 0; q < n; q++)
        {
            while (z[k + 1] < q) k++;
            int p = v[k];
            d[q] = (q - p) * (q - p) + f[p];
        }
    }
}
