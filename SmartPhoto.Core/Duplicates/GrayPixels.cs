namespace SmartPhoto.Core.Duplicates;

/// <summary>
/// 灰度像素的小工具。Core 不碰解码：应用项目用 WIC 解出 BGRA，
/// 在这里转成灰度、缩小，再交给 <see cref="PerceptualHash"/> 和 <see cref="Sharpness"/>。
/// </summary>
public static class GrayPixels
{
    /// <summary>BGRA（每像素 4 字节）转灰度（BT.601 亮度）。</summary>
    public static byte[] FromBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        int n = checked(width * height);
        if (bgra.Length < n * 4) throw new ArgumentException(L("像素数据长度小于宽 × 高。"), nameof(bgra));
        var gray = new byte[n];
        for (int i = 0; i < n; i++)
        {
            int k = i * 4;
            // 0.114 B + 0.587 G + 0.299 R，用整数算（权重 × 1024）
            gray[i] = (byte)((117 * bgra[k] + 601 * bgra[k + 1] + 306 * bgra[k + 2] + 512) >> 10);
        }
        return gray;
    }

    /// <summary>
    /// 按面积平均缩小（每个目标像素 = 源图里它覆盖的那块区域的平均值，边上的像素按覆盖比例算）。
    /// 结果和解码器用什么插值无关，所以同一张缩略图在哪台电脑上算出来的哈希都一样。
    /// </summary>
    public static double[] AreaResize(ReadOnlySpan<byte> gray, int width, int height, int targetWidth, int targetHeight)
    {
        if (width <= 0 || height <= 0 || targetWidth <= 0 || targetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), L("尺寸必须大于 0。"));
        if (gray.Length < width * height) throw new ArgumentException(L("像素数据长度小于宽 × 高。"), nameof(gray));

        // 先横向再纵向：每一步都是一维的面积平均
        var xs = Weights(width, targetWidth);
        var ys = Weights(height, targetHeight);

        var rows = new double[height * targetWidth];
        for (int y = 0; y < height; y++)
        {
            var src = gray.Slice(y * width, width);
            for (int tx = 0; tx < targetWidth; tx++)
            {
                double s = 0;
                foreach (var (i, w) in xs[tx]) s += src[i] * w;
                rows[y * targetWidth + tx] = s;
            }
        }

        var result = new double[targetWidth * targetHeight];
        for (int ty = 0; ty < targetHeight; ty++)
            for (int tx = 0; tx < targetWidth; tx++)
            {
                double s = 0;
                foreach (var (i, w) in ys[ty]) s += rows[i * targetWidth + tx] * w;
                result[ty * targetWidth + tx] = s;
            }
        return result;
    }

    /// <summary>一维面积平均的权重：目标第 t 个像素覆盖源 [t·n/m, (t+1)·n/m)，权重之和为 1。</summary>
    private static (int Index, double Weight)[][] Weights(int n, int m)
    {
        var result = new (int, double)[m][];
        double scale = (double)n / m;
        for (int t = 0; t < m; t++)
        {
            double lo = t * scale, hi = (t + 1) * scale;
            var list = new List<(int, double)>();
            for (int i = (int)Math.Floor(lo); i < n && i < hi; i++)
            {
                double w = Math.Min(hi, i + 1) - Math.Max(lo, i);
                if (w > 1e-12) list.Add((i, w / scale));
            }
            result[t] = list.ToArray();
        }
        return result;
    }
}
