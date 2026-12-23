using System.IO.Compression;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Colorizing;

/// <summary>
/// 模型猜出来的颜色（docs/design/colorize.md 第 3 节、第 5.2 节）：<see cref="Size"/> × <see cref="Size"/> 的 Lab a、b（四舍五入到整数）。
/// 和照片尺寸无关（模型看的是压成正方形的整张），用的时候拉伸到照片的尺寸。
/// </summary>
public sealed class ColorMap
{
    private const uint Magic = 0x41435053; // "SPCA"
    private const int FormatVersion = 1;

    public int Size { get; }
    /// <summary>每个像素两个：a、b（交错）。</summary>
    public sbyte[] Ab { get; }

    public ColorMap(int size, sbyte[] ab)
    {
        if (size <= 0 || ab.Length < size * size * 2) throw new ArgumentException(L("颜色数据不足。"), nameof(ab));
        (Size, Ab) = (size, ab);
    }

    /// <summary>从模型的输出（[2, size, size]：先 a 平面再 b 平面）做。</summary>
    public static ColorMap FromPlanes(ReadOnlySpan<float> planes, int size)
    {
        int n = size * size;
        if (planes.Length < 2 * n) throw new ArgumentException(L("模型输出不足。"), nameof(planes));
        var ab = new sbyte[n * 2];
        for (int i = 0; i < n; i++)
        {
            ab[i * 2] = Q(planes[i]);
            ab[i * 2 + 1] = Q(planes[n + i]);
        }
        return new ColorMap(size, ab);
    }

    private static sbyte Q(float v) => float.IsFinite(v) ? (sbyte)Math.Clamp(MathF.Round(v), -128, 127) : (sbyte)0;

    /// <summary>(px, py) 处（以本图的像素为单位，像素中心在 .0）的双线性取样。</summary>
    public (float A, float B) Sample(float px, float py)
    {
        int S = Size;
        px = Math.Clamp(px, 0, S - 1); py = Math.Clamp(py, 0, S - 1);
        int x0 = (int)px, y0 = (int)py, x1 = Math.Min(x0 + 1, S - 1), y1 = Math.Min(y0 + 1, S - 1);
        float fx = px - x0, fy = py - y0;
        float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        int i00 = (y0 * S + x0) * 2, i10 = (y0 * S + x1) * 2, i01 = (y1 * S + x0) * 2, i11 = (y1 * S + x1) * 2;
        return (Ab[i00] * w00 + Ab[i10] * w10 + Ab[i01] * w01 + Ab[i11] * w11,
                Ab[i00 + 1] * w00 + Ab[i10 + 1] * w10 + Ab[i01 + 1] * w01 + Ab[i11 + 1] * w11);
    }

    /// <summary>缓存文件格式：魔数、版本、尺寸，后面是 Deflate 压缩的 a、b。</summary>
    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(Magic); w.Write(FormatVersion); w.Write(Size);
        w.Flush();
        using var z = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true);
        z.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Ab.AsSpan(0, Size * Size * 2)));
    }

    /// <summary>读缓存文件；格式不对返回 null。</summary>
    public static ColorMap? Read(Stream stream)
    {
        try
        {
            using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (r.ReadUInt32() != Magic || r.ReadInt32() != FormatVersion) return null;
            int size = r.ReadInt32();
            if (size <= 0 || size > 4096) return null;
            var ab = new sbyte[size * size * 2];
            using var z = new DeflateStream(stream, CompressionMode.Decompress, leaveOpen: true);
            z.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(ab.AsSpan()));
            return new ColorMap(size, ab);
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or IOException)
        {
            return null;
        }
    }
}

/// <summary>
/// 上色（docs/design/colorize.md 第 3 节）：
///   · <see cref="ModelInput"/>：整张图压成 size × size，只留亮度（灰色的 RGB），给模型；
///   · 模型出 <see cref="ColorMap"/>；
///   · <see cref="Apply"/>：每个像素用自己的亮度 L，颜色 a、b 从颜色图上拉伸取样，按样子和强度混合，转回 RGB。
/// </summary>
public static class ColorizeEngine
{
    /// <summary>
    /// 模型的输入：<paramref name="img"/> 按面积平均缩到 size × size（不保持长宽比，和 DDColor 一样），
    /// 每个像素换成同样亮度的灰（sRGB 0..1）。
    /// </summary>
    public static float[] ModelInput(BgraImage img, int size)
    {
        int W = img.Width, H = img.Height;
        // 先横向：W → size，每行 size 个格子（B、G、R 的和，权重是覆盖的比例）
        var rows = new double[H * size * 3];
        double sx = (double)W / size;
        Parallel.For(0, H, y =>
        {
            var px = img.Pixels;
            int ro = y * size * 3;
            for (int u = 0; u < size; u++)
            {
                double x0 = u * sx, x1 = (u + 1) * sx, sb = 0, sg = 0, sr = 0;
                for (int x = (int)x0; x < Math.Min(W, (int)Math.Ceiling(x1)); x++)
                {
                    double w = Math.Min(x + 1, x1) - Math.Max(x, x0);
                    if (w <= 0) continue;
                    int o = (y * W + x) * 4;
                    sb += px[o] * w; sg += px[o + 1] * w; sr += px[o + 2] * w;
                }
                rows[ro + u * 3] = sb / sx; rows[ro + u * 3 + 1] = sg / sx; rows[ro + u * 3 + 2] = sr / sx;
            }
        });
        // 再纵向：H → size，然后取亮度
        var grey = new float[size * size];
        double sy = (double)H / size;
        Parallel.For(0, size, v =>
        {
            double y0 = v * sy, y1 = (v + 1) * sy;
            for (int u = 0; u < size; u++)
            {
                double sb = 0, sg = 0, sr = 0;
                for (int y = (int)y0; y < Math.Min(H, (int)Math.Ceiling(y1)); y++)
                {
                    double w = Math.Min(y + 1, y1) - Math.Max(y, y0);
                    if (w <= 0) continue;
                    int o = (y * size + u) * 3;
                    sb += rows[o] * w; sg += rows[o + 1] * w; sr += rows[o + 2] * w;
                }
                // 平均出来的 sRGB 值（0..255，带小数）→ 线性 → 亮度 → 灰的 sRGB
                float r = Linear(sr / sy), g = Linear(sg / sy), b = Linear(sb / sy);
                grey[v * size + u] = LabColor.ToSrgb(LabColor.Luminance(r, g, b));
            }
        });
        return grey;
    }

    private static float Linear(double srgb255)
    {
        double v = Math.Clamp(srgb255 / 255, 0, 1);
        return (float)(v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4));
    }

    /// <summary>算一张的颜色图（<paramref name="img"/> 是修补之后的工作图）。</summary>
    public static ColorMap Predict(BgraImage img, IColorizeModel model) => model.Predict(ModelInput(img, model.Size));

    /// <summary>
    /// 把颜色上到 <paramref name="target"/>（任意尺寸，直接改它）：明暗用它自己的，颜色是原来的 a、b 和上色的 a、b
    /// 按 <paramref name="strength"/> 混合（0 = 不动）。
    /// </summary>
    public static void Apply(BgraImage target, ColorMap map, ColorizeLook look, double strength)
    {
        float s = (float)Math.Clamp(strength, 0, 1);
        if (s <= 0) return;
        int W = target.Width, H = target.Height, S = map.Size;
        float kx = (float)S / W, ky = (float)S / H;
        Parallel.For(0, H, y =>
        {
            var px = target.Pixels.AsSpan();
            float my = (y + 0.5f) * ky - 0.5f;
            for (int x = 0; x < W; x++)
            {
                int o = (y * W + x) * 4;
                var (l, a0, b0) = LabColor.FromBgr(px[o], px[o + 1], px[o + 2]);
                var (ma, mb) = map.Sample((x + 0.5f) * kx - 0.5f, my);
                var (la, lb) = Look(ma, mb, l, look);
                LabColor.ToBgr(l, a0 + (la - a0) * s, b0 + (lb - b0) * s, px, o);
            }
        });
    }

    /// <summary>怀旧：颜色 × 0.6；中间调加一点暖（a +3、b +12，最亮和最暗的地方不加）。</summary>
    public const float VintageScale = 0.6f, VintageWarmA = 3f, VintageWarmB = 12f;
    /// <summary>鲜艳：颜色 × 1.3。</summary>
    public const float VividScale = 1.3f;

    /// <summary>样子（第 11 节第 0 步定的参数）。</summary>
    public static (float A, float B) Look(float a, float b, float l, ColorizeLook look)
    {
        switch (look)
        {
            case ColorizeLook.Vintage:
                float w = Math.Clamp(MathF.Sin(MathF.PI * l / 100f), 0, 1);
                return (a * VintageScale + w * VintageWarmA, b * VintageScale + w * VintageWarmB);
            case ColorizeLook.Vivid:
                return (a * VividScale, b * VividScale);
            default:
                return (a, b);
        }
    }

    /// <summary>按配方上色（<see cref="ColorizeSettings.IsIdentity"/> 时什么都不做）。</summary>
    public static void Apply(BgraImage target, ColorMap map, ColorizeSettings settings)
    {
        if (settings.IsIdentity) return;
        Apply(target, map, settings.LookKind, settings.Strength);
    }
}
