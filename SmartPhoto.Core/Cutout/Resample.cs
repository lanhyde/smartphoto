using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Cutout;

/// <summary>缩放小工具：缩小按面积平均（不会有摩尔纹），放大双线性。</summary>
public static class Resample
{
    /// <summary>
    /// 把 img 上的矩形 (x, y, w, h)（小数，可以超出图，超出的部分取最近的边）缩放到 outW × outH，返回 BGRA。
    /// </summary>
    public static byte[] Region(BgraImage img, float x, float y, float w, float h, int outW, int outH)
    {
        var dst = new byte[outW * outH * 4];
        var xs = Spans(x, w, outW, img.Width);
        var ys = Spans(y, h, outH, img.Height);
        var src = img.Pixels;
        int W = img.Width;
        Parallel.For(0, outH, v =>
        {
            var (yi, yw) = ys[v];
            for (int u = 0; u < outW; u++)
            {
                var (xi, xw) = xs[u];
                float b = 0, g = 0, r = 0;
                for (int j = 0; j < yi.Length; j++)
                {
                    int row = yi[j] * W;
                    for (int i = 0; i < xi.Length; i++)
                    {
                        float k = yw[j] * xw[i];
                        int o = (row + xi[i]) * 4;
                        b += src[o] * k; g += src[o + 1] * k; r += src[o + 2] * k;
                    }
                }
                int q = (v * outW + u) * 4;
                dst[q] = (byte)Math.Clamp(b + 0.5f, 0, 255);
                dst[q + 1] = (byte)Math.Clamp(g + 0.5f, 0, 255);
                dst[q + 2] = (byte)Math.Clamp(r + 0.5f, 0, 255);
                dst[q + 3] = 255;
            }
        });
        return dst;
    }

    /// <summary>
    /// 把 mw × mh 的单通道图（0..1）当成铺在目标图矩形 (rx, ry, rw, rh) 上，取样到 dst（dstW 宽）的 [x0, x1) × [y0, y1) 里，
    /// 用 <paramref name="combine"/> 合进去。双线性。
    /// </summary>
    public static void MapInto(float[] map, int mw, int mh, float rx, float ry, float rw, float rh,
        float[] dst, int dstW, int x0, int y0, int x1, int y1, Func<float, float, float> combine)
    {
        float sx = mw / rw, sy = mh / rh;
        Parallel.For(y0, y1, yy =>
        {
            float v = (yy + 0.5f - ry) * sy - 0.5f;
            int v0 = Math.Clamp((int)MathF.Floor(v), 0, mh - 1), v1 = Math.Min(v0 + 1, mh - 1);
            float fv = Math.Clamp(v - v0, 0, 1);
            for (int xx = x0; xx < x1; xx++)
            {
                float u = (xx + 0.5f - rx) * sx - 0.5f;
                int u0 = Math.Clamp((int)MathF.Floor(u), 0, mw - 1), u1 = Math.Min(u0 + 1, mw - 1);
                float fu = Math.Clamp(u - u0, 0, 1);
                float a = (map[v0 * mw + u0] * (1 - fu) + map[v0 * mw + u1] * fu) * (1 - fv)
                        + (map[v1 * mw + u0] * (1 - fu) + map[v1 * mw + u1] * fu) * fv;
                ref float d = ref dst[yy * dstW + xx];
                d = combine(d, a);
            }
        });
    }

    /// <summary>单通道 byte 图双线性缩放（w × h → outW × outH）。</summary>
    public static byte[] Gray(byte[] src, int w, int h, int outW, int outH)
    {
        var dst = new byte[outW * outH];
        float sx = (float)w / outW, sy = (float)h / outH;
        bool down = sx > 1.5f || sy > 1.5f;
        for (int v = 0; v < outH; v++)
            for (int u = 0; u < outW; u++)
            {
                float val;
                if (down)
                {
                    int xa = (int)(u * sx), xb = Math.Max(xa + 1, (int)((u + 1) * sx)), ya = (int)(v * sy), yb = Math.Max(ya + 1, (int)((v + 1) * sy));
                    int sum = 0, n = 0;
                    for (int y = ya; y < Math.Min(yb, h); y++)
                        for (int x = xa; x < Math.Min(xb, w); x++) { sum += src[y * w + x]; n++; }
                    val = n > 0 ? (float)sum / n : 0;
                }
                else
                {
                    float x = (u + 0.5f) * sx - 0.5f, y = (v + 0.5f) * sy - 0.5f;
                    int x0 = Math.Clamp((int)MathF.Floor(x), 0, w - 1), y0 = Math.Clamp((int)MathF.Floor(y), 0, h - 1);
                    int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
                    float fx = Math.Clamp(x - x0, 0, 1), fy = Math.Clamp(y - y0, 0, 1);
                    val = (src[y0 * w + x0] * (1 - fx) + src[y0 * w + x1] * fx) * (1 - fy) + (src[y1 * w + x0] * (1 - fx) + src[y1 * w + x1] * fx) * fy;
                }
                dst[v * outW + u] = (byte)Math.Clamp(val + 0.5f, 0, 255);
            }
        return dst;
    }

    /// <summary>
    /// 一个方向上每个输出像素取哪些源像素、各占多少（权重加起来 = 1）。缩小：输出像素盖住的源像素按覆盖的长度平均；
    /// 放大：相邻两个源像素双线性。源坐标夹在 [0, srcLen - 1]。
    /// </summary>
    private static (int[] Idx, float[] W)[] Spans(float start, float len, int outLen, int srcLen)
    {
        var res = new (int[], float[])[outLen];
        float scale = len / outLen;
        for (int u = 0; u < outLen; u++)
        {
            if (scale > 1)
            {
                float a = start + u * scale, b = a + scale;
                int ia = (int)MathF.Floor(a), ib = (int)MathF.Ceiling(b);
                var idx = new List<int>(); var w = new List<float>();
                for (int i = ia; i < ib; i++)
                {
                    float cover = Math.Min(b, i + 1) - Math.Max(a, i);
                    if (cover <= 0) continue;
                    idx.Add(Math.Clamp(i, 0, srcLen - 1)); w.Add(cover / scale);
                }
                res[u] = ([.. idx], [.. w]);
            }
            else
            {
                float c = start + (u + 0.5f) * scale - 0.5f;
                int i0 = (int)MathF.Floor(c);
                float f = c - i0;
                res[u] = ([Math.Clamp(i0, 0, srcLen - 1), Math.Clamp(i0 + 1, 0, srcLen - 1)], [1 - f, f]);
            }
        }
        return res;
    }
}
