namespace SmartPhoto.Core.Duplicates;

/// <summary>
/// 清晰度：灰度拉普拉斯（4 邻域）的方差，越大越清晰。式样书 docs/design/duplicates.md 3.3。
/// 应用项目把原图解码到长边 <see cref="SampleLongSide"/> 再传进来；分数只在同一组「相似」照片里比较，不做跨照片归一化。
/// </summary>
public static class Sharpness
{
    /// <summary>算清晰度时原图缩到的长边。第 0 步：JPEG 约 180 ms / 张，HEIC 约 600 ms / 张。</summary>
    public const int SampleLongSide = 1024;

    public static double LaplacianVariance(ReadOnlySpan<byte> gray, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), L("尺寸必须大于 0。"));
        if (gray.Length < width * height) throw new ArgumentException(L("像素数据长度小于宽 × 高。"), nameof(gray));
        if (width < 3 || height < 3) return 0;

        double sum = 0, sum2 = 0;
        long n = 0;
        for (int y = 1; y < height - 1; y++)
        {
            int row = y * width;
            for (int x = 1; x < width - 1; x++)
            {
                int k = row + x;
                double l = gray[k - 1] + gray[k + 1] + gray[k - width] + gray[k + width] - 4.0 * gray[k];
                sum += l;
                sum2 += l * l;
                n++;
            }
        }
        double mean = sum / n;
        return Math.Max(0, sum2 / n - mean * mean);
    }
}
