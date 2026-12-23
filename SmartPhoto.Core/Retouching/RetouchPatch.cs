using System.IO.Compression;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Retouching;

/// <summary>
/// 一笔补出来的那一块（docs/design/retouch.md 第 4.2 节）：在 <see cref="ImageWidth"/> × <see cref="ImageHeight"/> 的源图上，
/// 矩形 <see cref="Rect"/> 里每个像素的新颜色（B、G、R）和不透明度（A，0 = 不动，255 = 完全换掉）。
/// 贴到别的尺寸的图（缩小解码的缩略图、大图）上时按比例缩放。
/// </summary>
public sealed class RetouchPatch
{
    private const uint Magic = 0x54525053; // "SPRT"
    private const int FormatVersion = 1;

    public int ImageWidth { get; }
    public int ImageHeight { get; }
    public PixelRect Rect { get; }
    /// <summary>Rect 大小的 BGRA（A 是不透明度，颜色不预乘）。</summary>
    public byte[] Bgra { get; }

    public RetouchPatch(int imageWidth, int imageHeight, PixelRect rect, byte[] bgra)
    {
        if (bgra.Length < rect.Width * rect.Height * 4) throw new ArgumentException(L("像素数据不足。"), nameof(bgra));
        (ImageWidth, ImageHeight, Rect, Bgra) = (imageWidth, imageHeight, rect, bgra);
    }

    /// <summary>贴到 <paramref name="img"/> 上：尺寸一样时逐像素混合，不一样时按比例双线性取样。</summary>
    public void ApplyTo(BgraImage img)
    {
        if (Rect.IsEmpty) return;
        if (img.Width == ImageWidth && img.Height == ImageHeight)
        {
            var r = Rect.Intersect(new PixelRect(0, 0, img.Width, img.Height));
            for (int y = r.Y; y < r.Bottom; y++)
                for (int x = r.X; x < r.Right; x++)
                {
                    int s = ((y - Rect.Y) * Rect.Width + x - Rect.X) * 4;
                    Blend(img.Pixels, (y * img.Width + x) * 4, Bgra[s], Bgra[s + 1], Bgra[s + 2], Bgra[s + 3]);
                }
            return;
        }
        double sx = (double)img.Width / ImageWidth, sy = (double)img.Height / ImageHeight;
        int l = Math.Max(0, (int)Math.Floor(Rect.X * sx)), t = Math.Max(0, (int)Math.Floor(Rect.Y * sy));
        int rr = Math.Min(img.Width, (int)Math.Ceiling(Rect.Right * sx)), b = Math.Min(img.Height, (int)Math.Ceiling(Rect.Bottom * sy));
        Span<double> v = stackalloc double[4];
        for (int y = t; y < b; y++)
            for (int x = l; x < rr; x++)
            {
                // 目标像素中心在源图（补丁）里的位置
                double px = (x + 0.5) / sx - Rect.X - 0.5, py = (y + 0.5) / sy - Rect.Y - 0.5;
                if (!Sample(px, py, v)) continue;
                Blend(img.Pixels, (y * img.Width + x) * 4, v[0], v[1], v[2], v[3]);
            }
    }

    /// <summary>补丁里 (px, py) 处的双线性取样（颜色按不透明度加权）。完全透明时返回 false。</summary>
    private bool Sample(double px, double py, Span<double> v)
    {
        int W = Rect.Width, H = Rect.Height;
        px = Math.Clamp(px, 0, W - 1); py = Math.Clamp(py, 0, H - 1);
        int x0 = (int)px, y0 = (int)py, x1 = Math.Min(x0 + 1, W - 1), y1 = Math.Min(y0 + 1, H - 1);
        double fx = px - x0, fy = py - y0;
        double a = 0, c0 = 0, c1 = 0, c2 = 0;
        Acc(x0, y0, (1 - fx) * (1 - fy)); Acc(x1, y0, fx * (1 - fy)); Acc(x0, y1, (1 - fx) * fy); Acc(x1, y1, fx * fy);
        if (a <= 0) return false;
        v[0] = c0 / a; v[1] = c1 / a; v[2] = c2 / a; v[3] = a;
        return true;

        void Acc(int x, int y, double w)
        {
            int o = (y * W + x) * 4;
            double aw = Bgra[o + 3] * w;
            a += aw; c0 += Bgra[o] * aw; c1 += Bgra[o + 1] * aw; c2 += Bgra[o + 2] * aw;
        }
    }

    private static void Blend(byte[] dst, int o, double b, double g, double r, double alpha)
    {
        if (alpha <= 0) return;
        double k = Math.Min(255, alpha) / 255;
        dst[o] = (byte)Math.Round(dst[o] + (b - dst[o]) * k);
        dst[o + 1] = (byte)Math.Round(dst[o + 1] + (g - dst[o + 1]) * k);
        dst[o + 2] = (byte)Math.Round(dst[o + 2] + (r - dst[o + 2]) * k);
    }

    /// <summary>缓存文件格式：魔数、版本、图尺寸、矩形，后面是 Deflate 压缩的 BGRA。</summary>
    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Magic); w.Write(FormatVersion);
        w.Write(ImageWidth); w.Write(ImageHeight);
        w.Write(Rect.X); w.Write(Rect.Y); w.Write(Rect.Width); w.Write(Rect.Height);
        w.Flush();
        using var z = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true);
        z.Write(Bgra, 0, Rect.Width * Rect.Height * 4);
    }

    /// <summary>读缓存文件；格式不对返回 null。</summary>
    public static RetouchPatch? Read(Stream stream)
    {
        try
        {
            using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (r.ReadUInt32() != Magic || r.ReadInt32() != FormatVersion) return null;
            int iw = r.ReadInt32(), ih = r.ReadInt32();
            var rect = new PixelRect(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            if (iw <= 0 || ih <= 0 || rect.Width < 0 || rect.Height < 0 || (long)rect.Width * rect.Height > 1L << 28) return null;
            var bgra = new byte[rect.Width * rect.Height * 4];
            using var z = new DeflateStream(stream, CompressionMode.Decompress, leaveOpen: true);
            z.ReadExactly(bgra);
            return new RetouchPatch(iw, ih, rect, bgra);
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or IOException)
        {
            return null;
        }
    }
}
