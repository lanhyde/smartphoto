using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Colorizing;

/// <summary>照片的颜色是什么样：彩色、黑白（几乎没颜色）、泛黄（整张一个色调）。</summary>
public enum PhotoTint { Color, Grayscale, Sepia }

/// <summary>看的结果：<see cref="ChromaP95"/> = 95% 的像素颜色浓度在这以下；<see cref="SpreadP95"/> = 离整张平均色调多远。</summary>
public readonly record struct TintAnalysis(PhotoTint Tint, float ChromaP95, float SpreadP95);

/// <summary>
/// 认出黑白 / 泛黄的照片（docs/design/colorize.md 第 3 节、第 11 节第 0 步）：只在编辑器里看预览图，不进数据库。
/// 分界是第 0 步在图库的缩略图上定的：颜色浓度的 95 分位 &lt; 4 是黑白；&lt; 30 而且颜色都挤在一个色调（离平均 &lt; 6）是泛黄。
/// 太亮（L ≥ 95）、太暗（L ≤ 8）的像素不算（压暗的角、过曝的白纸带不了颜色）。
/// </summary>
public static class GrayscaleDetector
{
    public const float GrayChroma = 4, SepiaChroma = 30, SepiaSpread = 6;
    /// <summary>认出来的文字超过这么多字的不提示（多半是文件、书页，第 11 节第 0 步）。</summary>
    public const int MaxTextLength = 40;
    private const int MaxSamples = 40_000, MinSamples = 100;

    public static TintAnalysis Analyze(BgraImage img)
    {
        int W = img.Width, H = img.Height;
        int step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((double)W * H / MaxSamples)));
        var aa = new List<float>(MaxSamples + W); var bb = new List<float>(MaxSamples + W);
        var px = img.Pixels;
        for (int y = step / 2; y < H; y += step)
            for (int x = step / 2; x < W; x += step)
            {
                int o = (y * W + x) * 4;
                var (l, a, b) = LabColor.FromBgr(px[o], px[o + 1], px[o + 2]);
                if (l <= 8 || l >= 95) continue;
                aa.Add(a); bb.Add(b);
            }
        int n = aa.Count;
        if (n < MinSamples) return new TintAnalysis(PhotoTint.Color, 0, 0);
        float ma = 0, mb = 0;
        for (int i = 0; i < n; i++) { ma += aa[i]; mb += bb[i]; }
        ma /= n; mb /= n;
        var chroma = new float[n]; var spread = new float[n];
        for (int i = 0; i < n; i++)
        {
            chroma[i] = MathF.Sqrt(aa[i] * aa[i] + bb[i] * bb[i]);
            float da = aa[i] - ma, db = bb[i] - mb;
            spread[i] = MathF.Sqrt(da * da + db * db);
        }
        float c95 = P95(chroma), s95 = P95(spread);
        var tint = c95 < GrayChroma ? PhotoTint.Grayscale : c95 < SepiaChroma && s95 < SepiaSpread ? PhotoTint.Sepia : PhotoTint.Color;
        return new TintAnalysis(tint, c95, s95);
    }

    private static float P95(float[] v)
    {
        Array.Sort(v);
        return v[Math.Min(v.Length - 1, (int)(0.95 * (v.Length - 1) + 0.5))];
    }

    /// <summary>编辑器要不要提示「这张像是黑白照片」：黑白或泛黄，而且不是满是文字的（<paramref name="textLength"/> = 认出来的文字长度）。</summary>
    public static bool ShouldSuggest(PhotoTint tint, int textLength) =>
        tint != PhotoTint.Color && textLength <= MaxTextLength;
}
