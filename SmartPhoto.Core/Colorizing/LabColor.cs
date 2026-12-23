namespace SmartPhoto.Core.Colorizing;

/// <summary>
/// sRGB ↔ CIE Lab（D65），和 OpenCV 的浮点 Lab 一样（L 0..100，a、b 大约 ±127）：DDColor 就是在这个空间里训练的
///（docs/design/colorize.md 第 3 节）。sRGB 的伽马用查表，一张大图几千万个像素也不慢。
/// </summary>
public static class LabColor
{
    // OpenCV 的 sRGB → XYZ 矩阵和白点（D65）
    private const float Xn = 0.950456f, Zn = 1.088754f;
    private const float T0 = 0.008856f;   // (6/29)^3

    private static readonly float[] s_toLinear = BuildToLinear();
    private const int EncodeSteps = 8192;
    private static readonly float[] s_toSrgb = BuildToSrgb();

    private static float[] BuildToLinear()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++)
        {
            double v = i / 255.0;
            t[i] = (float)(v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4));
        }
        return t;
    }

    private static float[] BuildToSrgb()
    {
        var t = new float[EncodeSteps + 2];
        for (int i = 0; i <= EncodeSteps + 1; i++)
        {
            double v = Math.Min(1, i / (double)EncodeSteps);
            t[i] = (float)(v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055);
        }
        return t;
    }

    /// <summary>sRGB 的 0..255 → 线性 0..1。</summary>
    public static float ToLinear(byte v) => s_toLinear[v];

    /// <summary>线性 0..1 → sRGB 0..1（超出的夹住）。</summary>
    public static float ToSrgb(float linear)
    {
        if (!(linear > 0)) return 0;
        if (linear >= 1) return 1;
        float p = linear * EncodeSteps;
        int i = (int)p;
        return s_toSrgb[i] + (s_toSrgb[i + 1] - s_toSrgb[i]) * (p - i);
    }

    private static float F(float t) => t > T0 ? MathF.Cbrt(t) : 7.787f * t + 16f / 116f;
    private static float FInv(float f) => f > 0.206893f ? f * f * f : (f - 16f / 116f) / 7.787f;

    /// <summary>线性 RGB 的亮度 Y（0..1）。</summary>
    public static float Luminance(float r, float g, float b) => 0.212671f * r + 0.715160f * g + 0.072169f * b;

    /// <summary>亮度 Y → L（0..100）。</summary>
    public static float LightnessOf(float y) => y > T0 ? 116f * MathF.Cbrt(y) - 16f : 903.3f * y;

    /// <summary>L（0..100）→ 亮度 Y。</summary>
    public static float LuminanceOf(float l) => FInv((l + 16f) / 116f);

    /// <summary>线性 RGB → Lab。</summary>
    public static (float L, float A, float B) FromLinear(float r, float g, float b)
    {
        float x = (0.412453f * r + 0.357580f * g + 0.180423f * b) / Xn;
        float y = Luminance(r, g, b);
        float z = (0.019334f * r + 0.119193f * g + 0.950227f * b) / Zn;
        float fx = F(x), fy = F(y), fz = F(z);
        return (y > T0 ? 116f * fy - 16f : 903.3f * y, 500f * (fx - fy), 200f * (fy - fz));
    }

    /// <summary>B、G、R 字节 → Lab。</summary>
    public static (float L, float A, float B) FromBgr(byte b, byte g, byte r) => FromLinear(ToLinear(r), ToLinear(g), ToLinear(b));

    /// <summary>Lab → 线性 RGB（可能超出 0..1，调用方夹住）。</summary>
    public static (float R, float G, float B) ToLinear(float l, float a, float bb)
    {
        float fy = (l + 16f) / 116f;
        float fx = fy + a / 500f, fz = fy - bb / 200f;
        float x = FInv(fx) * Xn, y = l > 8f ? fy * fy * fy : l / 903.3f, z = FInv(fz) * Zn;
        return (3.240479f * x - 1.537150f * y - 0.498535f * z,
                -0.969256f * x + 1.875991f * y + 0.041556f * z,
                0.055648f * x - 0.204043f * y + 1.057311f * z);
    }

    /// <summary>Lab → B、G、R 字节，写到 dst[o..o+2]（alpha 不动）。</summary>
    public static void ToBgr(float l, float a, float b, Span<byte> dst, int o)
    {
        var (r, g, bl) = ToLinear(l, a, b);
        dst[o] = (byte)(ToSrgb(bl) * 255f + 0.5f);
        dst[o + 1] = (byte)(ToSrgb(g) * 255f + 0.5f);
        dst[o + 2] = (byte)(ToSrgb(r) * 255f + 0.5f);
    }
}
