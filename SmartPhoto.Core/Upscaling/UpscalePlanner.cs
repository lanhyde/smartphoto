namespace SmartPhoto.Core.Upscaling;

/// <summary>一块：在区域里的左上角和大小（原图像素）。边上的块比 <see cref="UpscalePlanner.TileSize"/> 小。</summary>
public readonly record struct UpscaleTile(int X, int Y, int Width, int Height);

/// <summary>放大照片的尺寸和切块（docs/design/upscale.md 第 2、4 节）。纯计算。</summary>
public static class UpscalePlanner
{
    /// <summary>每块取多少像素；四周再多取 <see cref="Padding"/>，只用中间的部分。</summary>
    public const int TileSize = 256;
    /// <summary>第 0 步：多取 32 像素时和整张一次算的没有差别，16 像素最多差 8 / 255。</summary>
    public const int Padding = 32;
    /// <summary>模型输入的边长。</summary>
    public const int InputSize = TileSize + 2 * Padding;

    /// <summary>结果最多多少像素（光像素就占约 400 MB 内存）。</summary>
    public const long MaxOutputPixels = 100_000_000;
    /// <summary>JPEG 一边最多 65,535 像素（很长的全景图会先碰到这一条）。</summary>
    public const int MaxOutputSide = 65_535;
    /// <summary>短边已经有这么多像素：放大后的改善可能不明显，对话框里提示一句。</summary>
    public const int AlreadySharpShortSide = 1500;

    /// <summary>能选的倍数；第一个是默认的（2 倍比 4 倍自然）。</summary>
    public static IReadOnlyList<int> Scales { get; } = [2, 4];

    public static bool IsSupportedScale(int scale) => scale is 2 or 4;

    /// <summary>放大后的尺寸。</summary>
    public static (long Width, long Height) OutputSize(int width, int height, int scale) => ((long)width * scale, (long)height * scale);

    /// <summary>这个倍数能不能用：结果不超过上限。</summary>
    public static bool CanUpscale(int width, int height, int scale)
    {
        if (width <= 0 || height <= 0 || !IsSupportedScale(scale)) return false;
        var (w, h) = OutputSize(width, height, scale);
        return w <= MaxOutputSide && h <= MaxOutputSide && w * h <= MaxOutputPixels;
    }

    public static bool IsAlreadySharp(int width, int height) => Math.Min(width, height) >= AlreadySharpShortSide;

    /// <summary>把 width × height 切成块，一行一行排，正好盖满、不重叠。</summary>
    public static IReadOnlyList<UpscaleTile> Tiles(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var tiles = new List<UpscaleTile>();
        for (int y = 0; y < height; y += TileSize)
            for (int x = 0; x < width; x += TileSize)
                tiles.Add(new UpscaleTile(x, y, Math.Min(TileSize, width - x), Math.Min(TileSize, height - y)));
        return tiles;
    }
}
