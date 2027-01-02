namespace SmartPhoto.Core.Cartoon;

/// <summary>卡通化的风格。默认是第一个。</summary>
public enum CartoonStyle { Anime, ThreeD, Sketch }

/// <summary>卡通化的尺寸和文件名（docs/design/cartoon-generative.md 第 6 节）。纯计算。</summary>
public static class CartoonPlanner
{
    /// <summary>生成的图宽高都要是它的倍数。</summary>
    public const int Multiple = 16;
    /// <summary>按这么大的短边生成。</summary>
    public const int WorkShortSide = 768;
    /// <summary>小照片至少按这么大的短边生成：再小模型画不好。</summary>
    public const int MinWorkShortSide = 512;
    /// <summary>生成的图最多这么多像素（实测过的最大尺寸 1152 × 768 再多一点）。</summary>
    public const int MaxWorkPixels = 900_000;
    /// <summary>长宽比超过它的不提供，先裁剪。</summary>
    public const double MaxAspect = 2.5;
    /// <summary>结果的短边最大这么多。</summary>
    public const int ResultShortSide = 1440;
    /// <summary>保存动漫、3D 时用放大模型放大的倍数。</summary>
    public const int SaveScale = 2;

    public static IReadOnlyList<CartoonStyle> Styles { get; } = [CartoonStyle.Anime, CartoonStyle.ThreeD, CartoonStyle.Sketch];

    /// <summary>太长的图（全景、长截图）不能卡通化。</summary>
    public static bool CanDraw(int width, int height)
    {
        ThrowIfEmpty(width, height);
        return Math.Max(width, height) <= MaxAspect * Math.Min(width, height);
    }

    /// <summary>
    /// 生成多大的图。取整到 16 的倍数会让比例差一点（不到 2%）：照片直接缩放成这个尺寸，
    /// 结果再缩放到 <see cref="ResultSize"/>，比例就还原了，不用补边和裁边。
    /// </summary>
    public static (int Width, int Height) WorkSize(int width, int height)
    {
        if (!CanDraw(width, height)) throw new ArgumentOutOfRangeException(nameof(width));
        int side = Math.Min(width, height);
        double k = Math.Min((double)Math.Clamp(side, MinWorkShortSide, WorkShortSide) / side, Math.Sqrt((double)MaxWorkPixels / ((double)width * height)));
        int w = Snap(width * k, Math.Round), h = Snap(height * k, Math.Round);
        return w * h <= MaxWorkPixels ? (w, h) : (Snap(width * k, Math.Floor), Snap(height * k, Math.Floor));
    }

    private static int Snap(double side, Func<double, double> round) => (int)round(side / Multiple) * Multiple;

    /// <summary>存下来的尺寸，比例和原图一样：不比原图大，短边最大 1440，也不比生成的图大过 <see cref="SaveScale"/> 倍。</summary>
    public static (int Width, int Height) ResultSize(int width, int height)
    {
        var (w, h) = WorkSize(width, height);
        double k = Math.Min(Math.Min(1, (double)ResultShortSide / Math.Min(width, height)),
            Math.Min((double)w * SaveScale / width, (double)h * SaveScale / height));
        return (Math.Max(1, (int)Math.Round(width * k)), Math.Max(1, (int)Math.Round(height * k)));
    }

    /// <summary>预览的尺寸：和生成的图差不多大，比例和原图一样。</summary>
    public static (int Width, int Height) PreviewSize(int width, int height)
    {
        var (w, h) = WorkSize(width, height);
        double k = Math.Min((double)w / width, (double)h / height);
        return (Math.Max(1, (int)Math.Round(width * k)), Math.Max(1, (int)Math.Round(height * k)));
    }

    /// <summary>保存时要不要先用放大模型。素描不用：会变得又黑又硬，普通缩放更好。</summary>
    public static bool UsesUpscaler(CartoonStyle style, int width, int height) =>
        style != CartoonStyle.Sketch && ResultSize(width, height).Width > WorkSize(width, height).Width;

    /// <summary>「原名_toon_anime.jpg」，见 <see cref="DerivedNaming"/>。</summary>
    public static string UniquePath(string sourcePath, CartoonStyle style, Func<string, bool>? exists = null) =>
        DerivedNaming.UniquePath(sourcePath, style switch
        {
            CartoonStyle.Anime => "_toon_anime",
            CartoonStyle.ThreeD => "_toon_3d",
            CartoonStyle.Sketch => "_toon_sketch",
            _ => throw new ArgumentOutOfRangeException(nameof(style)),
        }, exists);

    private static void ThrowIfEmpty(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
    }
}
