namespace SmartPhoto.Core.Faces;

/// <summary>
/// 一张解码好的图（BGRA，每像素 4 字节，已经转正、sRGB）。Core 不碰解码：应用项目用 WIC 解到长边
/// <see cref="FaceDetection.AnalyzeLongSide"/> 再传进来（和清晰度、重复分析一样）。
/// </summary>
public sealed class BgraImage
{
    public byte[] Pixels { get; }
    public int Width { get; }
    public int Height { get; }

    public BgraImage(byte[] pixels, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), L("尺寸必须大于 0。"));
        if (pixels.Length < checked(width * height * 4)) throw new ArgumentException(L("像素数据长度小于宽 × 高 × 4。"), nameof(pixels));
        (Pixels, Width, Height) = (pixels, width, height);
    }

    /// <summary>双线性取样 B、G、R 写到 dst[o..o+2]，dst[o+3] = 255。出界的像素当黑色。</summary>
    public void Sample(float x, float y, Span<byte> dst, int o)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        for (int c = 0; c < 3; c++)
        {
            float v = P(x0, y0, c) * w00 + P(x0 + 1, y0, c) * w10 + P(x0, y0 + 1, c) * w01 + P(x0 + 1, y0 + 1, c) * w11;
            dst[o + c] = (byte)Math.Clamp(v + 0.5f, 0, 255);
        }
        dst[o + 3] = 255;
    }

    private float P(int x, int y, int c) => (uint)x >= (uint)Width || (uint)y >= (uint)Height ? 0 : Pixels[(y * Width + x) * 4 + c];

    /// <summary>缩小一半（每 2×2 取平均）：YuNet 第二遍用，补自拍、特写里的大脸。</summary>
    public BgraImage Half()
    {
        int w = Math.Max(1, Width / 2), h = Math.Max(1, Height / 2);
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Min(2 * y, Height - 1), y1 = Math.Min(2 * y + 1, Height - 1);
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Min(2 * x, Width - 1), x1 = Math.Min(2 * x + 1, Width - 1);
                int a = (y0 * Width + x0) * 4, b = (y0 * Width + x1) * 4, c = (y1 * Width + x0) * 4, d = (y1 * Width + x1) * 4, o = (y * w + x) * 4;
                for (int k = 0; k < 4; k++) p[o + k] = (byte)((Pixels[a + k] + Pixels[b + k] + Pixels[c + k] + Pixels[d + k] + 2) >> 2);
            }
        }
        return new BgraImage(p, w, h);
    }

    /// <summary>以 (cx, cy) 为中心、边长 side 的正方形，缩放到 size × size（出界部分是黑色）。</summary>
    public BgraImage CropSquare(float cx, float cy, float side, int size)
    {
        var p = new byte[size * size * 4];
        float step = side / size, x0 = cx - side / 2, y0 = cy - side / 2;
        for (int v = 0; v < size; v++)
            for (int u = 0; u < size; u++)
                Sample(x0 + (u + 0.5f) * step - 0.5f, y0 + (v + 0.5f) * step - 0.5f, p, (v * size + u) * 4);
        return new BgraImage(p, size, size);
    }
}
