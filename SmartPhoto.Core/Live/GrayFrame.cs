namespace SmartPhoto.Core.Live;

/// <summary>
/// 缩小的灰度帧（0–255 的浮点数，一行接一行）：对齐、找循环点用（docs/design/live-effects.md 第 4、5 节）。
/// 应用读帧以后缩成 <see cref="LiveAlign.Size"/> × <see cref="LiveAlign.Size"/>（不保持比例：平移照样是平移）。
/// </summary>
public sealed class GrayFrame
{
    public GrayFrame(int width, int height, float[] pixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length != width * height) throw new ArgumentException(L("大小与像素数不匹配"));
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public int Width { get; }
    public int Height { get; }
    public float[] Pixels { get; }

    public float this[int x, int y] => Pixels[y * Width + x];

    /// <summary>从 BGRA 像素缩成 <paramref name="size"/> × <paramref name="size"/> 的灰度（按块平均）。</summary>
    public static GrayFrame FromBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride, int size = LiveAlign.Size)
    {
        var sum = new double[size * size];
        var count = new int[size * size];
        for (int y = 0; y < height; y++)
        {
            int gy = (int)((long)y * size / height);
            var row = bgra.Slice(y * stride, width * 4);
            for (int x = 0; x < width; x++)
            {
                int gx = (int)((long)x * size / width);
                int i = gy * size + gx;
                sum[i] += 0.114 * row[x * 4] + 0.587 * row[x * 4 + 1] + 0.299 * row[x * 4 + 2];
                count[i]++;
            }
        }
        var px = new float[size * size];
        for (int i = 0; i < px.Length; i++) px[i] = count[i] > 0 ? (float)(sum[i] / count[i]) : 0;
        return new GrayFrame(size, size, px);
    }

    /// <summary>
    /// 挪回来以后的样子：输出的 (x, y) 取这一帧的 (x + dx, y + dy)（双线性，出了边取边上的）。<paramref name="dx"/>、<paramref name="dy"/> 是这张小图上的像素。
    /// </summary>
    public GrayFrame Shifted(double dx, double dy)
    {
        var px = new float[Pixels.Length];
        for (int y = 0; y < Height; y++)
        {
            double sy = Math.Clamp(y + dy, 0, Height - 1);
            int y0 = (int)sy, y1 = Math.Min(y0 + 1, Height - 1);
            double fy = sy - y0;
            for (int x = 0; x < Width; x++)
            {
                double sx = Math.Clamp(x + dx, 0, Width - 1);
                int x0 = (int)sx, x1 = Math.Min(x0 + 1, Width - 1);
                double fx = sx - x0;
                double top = this[x0, y0] * (1 - fx) + this[x1, y0] * fx;
                double bottom = this[x0, y1] * (1 - fx) + this[x1, y1] * fx;
                px[y * Width + x] = (float)(top * (1 - fy) + bottom * fy);
            }
        }
        return new GrayFrame(Width, Height, px);
    }

    /// <summary>两帧中间那块（四边各去掉 <paramref name="margin"/>，0–0.5）平均差多少。</summary>
    public static double MeanAbsDiff(GrayFrame a, GrayFrame b, double margin = 0)
    {
        if (a.Width != b.Width || a.Height != b.Height) throw new ArgumentException(L("两帧大小不一致"));
        int mx = (int)Math.Ceiling(a.Width * margin), my = (int)Math.Ceiling(a.Height * margin);
        double sum = 0;
        int n = 0;
        for (int y = my; y < a.Height - my; y++)
            for (int x = mx; x < a.Width - mx; x++, n++)
                sum += Math.Abs(a[x, y] - b[x, y]);
        return n > 0 ? sum / n : 0;
    }
}
