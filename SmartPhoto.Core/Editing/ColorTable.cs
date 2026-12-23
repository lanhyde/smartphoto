namespace SmartPhoto.Core.Editing;

/// <summary>
/// 分色调节、新的饱和度 / 自然饱和度、肤色保护合成的一张 3D 颜色表（docs/design/hsl.md 第 3 节）。
/// 只做计算，不碰 Win2D：应用把表交给 <c>TableTransfer3DEffect</c>，GPU 三线性插值。
///
/// 每个格子（sRGB 0..1）依次：
///   1. 新的饱和度（<see cref="Adjustments.NewSaturation"/>）：按亮度拉开 / 收拢颜色；自然饱和度按这个像素本来的饱和度加权（淡的多加）；
///      往艳了调时，肤色范围里的颜色只加 30%（<see cref="Adjustments.Skin"/> = true）。
///   2. 分色调节：按 HSV 色相算落在哪两段之间（余弦权重），越灰影响越小；色相、饱和度、明度在 LCh 里改（转色相亮度不变），
///      超出 sRGB 时只减色度（保持亮度和色相）收回来。
/// 第 0 步的原型和对照见 docs/design/hsl.md 第 11 节。
/// </summary>
public static class ColorTable
{
    /// <summary>拖滑块时的格数（算一张约 3 毫秒）。</summary>
    public const int FastSize = 33;
    /// <summary>平时的格数（约 15 毫秒，误差 p99 ≈ 1/255）。</summary>
    public const int FullSize = 65;

    /// <summary>
    /// 8 段的中心色相（HSV，度）：红 橙 黄 绿 青 蓝 紫 品红。
    /// 橙色放在 18°（不是 30°）：皮肤的色相是 10°–20°（图库人脸中位数 16°），放在 30° 时皮肤正好落在红、橙交界最陡的地方，
    /// 色相差几度权重就差一倍，调橙色明度时皮肤一块一块的（第 2 步实测）；放在 18° 皮肤在橙色正中间，权重都在 0.85 以上。
    /// </summary>
    private static readonly float[] Centers = [0, 18, 60, 120, 180, 240, 270, 300];

    // 肤色范围（第 0 步：图库 731 张人脸，色相中位数 16°）
    private const float SkinH0 = -16, SkinH1 = 0, SkinH2 = 30, SkinH3 = 42;
    private const float SkinS0 = 0.08f, SkinS1 = 0.16f, SkinS2 = 0.6f, SkinS3 = 0.9f;   // 上沿放宽：嘴唇、鼻孔、眼角（饱和度 0.55–0.7）也算，渐变更缓，不会一圈发红（第 2 步实测）
    private const float SkinV0 = 0.15f, SkinV1 = 0.3f;
    /// <summary>肤色正中心处往艳了调时保留多少效果。</summary>
    public const float SkinKeep = 0.3f;

    private const float HueRange = 30;       // 色相 ±1 = ±30°
    private const float LightRange = 0.3f;   // 明度 -1 = L −30%；+1 = 中间调 +15（L 50 → 65），越亮加得越少
    private const float GreyChroma = 0.12f;  // HSV 色度（max − min）低于这个，分色调节的作用渐渐减到 0

    /// <summary>
    /// 算表：<paramref name="n"/>³ 个格子，每个 R、G、B 三个 float（0..1）。
    /// 下标 = ((r × n + g) × n + b) × 3，也就是 R 最慢、B 最快（和 D2D 的 3D 表一样）。
    /// </summary>
    public static float[] Build(Adjustments a, int n)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(n, 2);
        var p = Params.From(a);
        var table = new float[n * n * n * 3];
        float step = 1f / (n - 1);
        Parallel.For(0, n, ri =>
        {
            Span<float> c = stackalloc float[3];
            for (int gi = 0; gi < n; gi++)
                for (int bi = 0; bi < n; bi++)
                {
                    c[0] = ri * step; c[1] = gi * step; c[2] = bi * step;
                    Map(p, c);
                    int o = ((ri * n + gi) * n + bi) * 3;
                    table[o] = c[0]; table[o + 1] = c[1]; table[o + 2] = c[2];
                }
        });
        return table;
    }

    /// <summary>一个颜色（sRGB 0..1）按配方变成什么（测试、不走表的地方用）。</summary>
    public static (float R, float G, float B) Map(Adjustments a, float r, float g, float b)
    {
        Span<float> c = [r, g, b];
        Map(Params.From(a), c);
        return (c[0], c[1], c[2]);
    }

    /// <summary>肤色权重 0..1（第 3.3 节）：1 = 肤色正中心，0 = 不是肤色。</summary>
    public static float SkinWeight(float r, float g, float b)
    {
        Hsv(r, g, b, out float h, out float s, out float v, out _);
        if (h > 180) h -= 360;
        return Smooth(h, SkinH0, SkinH1) * (1 - Smooth(h, SkinH2, SkinH3))
             * Smooth(s, SkinS0, SkinS1) * (1 - Smooth(s, SkinS2, SkinS3))
             * Smooth(v, SkinV0, SkinV1);
    }

    private sealed class Params
    {
        public bool NewSat, Skin, Bands, AnyLight;
        public float Sat, Vib;
        public readonly float[] H = new float[8], S = new float[8], L = new float[8];

        public static Params From(Adjustments a)
        {
            var p = new Params
            {
                NewSat = a.NewSaturation,
                Skin = a.Skin == true,
                Sat = (float)a.Saturation,
                Vib = (float)a.Vibrance,
            };
            if (a.Hsl is { IsIdentity: false } hsl)
            {
                p.Bands = true;
                for (int i = 0; i < 8; i++)
                {
                    var band = hsl.Get((HslColor)i);
                    p.H[i] = (float)band.H; p.S[i] = (float)band.S; p.L[i] = (float)band.L;
                    if (band.L != 0) p.AnyLight = true;
                }
            }
            return p;
        }
    }

    private static void Map(Params p, Span<float> c)
    {
        if (p.NewSat) Saturate(p, c);
        if (p.Bands) Bands(p, c);
    }

    // ---------------- 饱和度 + 自然饱和度 + 肤色保护 ----------------

    private static void Saturate(Params p, Span<float> c)
    {
        float r = c[0], g = c[1], b = c[2];
        Hsv(r, g, b, out _, out float s, out _, out _);
        float f = 1 + p.Sat;
        f *= p.Vib > 0 ? 1 + p.Vib * (1 - s) * (1 - s) : 1 + p.Vib;
        if (f > 1 && p.Skin) f = 1 + (f - 1) * (1 - (1 - SkinKeep) * SkinWeight(r, g, b));
        float y = Luma(r, g, b);
        c[0] = Math.Clamp(y + (r - y) * f, 0, 1);
        c[1] = Math.Clamp(y + (g - y) * f, 0, 1);
        c[2] = Math.Clamp(y + (b - y) * f, 0, 1);
    }

    private static float Luma(float r, float g, float b) => 0.2126f * r + 0.7152f * g + 0.0722f * b;

    // ---------------- 分色调节 ----------------

    private static void Bands(Params p, Span<float> c)
    {
        Hsv(c[0], c[1], c[2], out float h, out _, out _, out float chroma);
        float gate = Smooth(chroma, 0, GreyChroma);
        if (gate <= 0) return;
        // 落在哪两段之间
        int i = 7;
        for (int j = 0; j < 7; j++)
            if (h >= Centers[j] && h < Centers[j + 1]) { i = j; break; }
        float a0 = Centers[i], a1 = i == 7 ? 360 : Centers[i + 1];
        float t = (h - a0) / (a1 - a0);
        float w1 = 0.5f - 0.5f * MathF.Cos(MathF.PI * t), w0 = 1 - w1;
        int k = (i + 1) % 8;
        float dh = (w0 * p.H[i] + w1 * p.H[k]) * gate;
        float ds = (w0 * p.S[i] + w1 * p.S[k]) * gate;
        float dl = p.AnyLight ? (w0 * p.L[i] + w1 * p.L[k]) * gate : 0;
        if (dh == 0 && ds == 0 && dl == 0) return;

        ToLab(c[0], c[1], c[2], out float L, out float A, out float B);
        float chromaLab = MathF.Sqrt(A * A + B * B);
        float hue = MathF.Atan2(B, A) + dh * HueRange * MathF.PI / 180;
        chromaLab *= Math.Max(0, 1 + ds);
        // 调暗：L × (1 − 0.3)；调亮：越接近白加得越少，不会顶到白（第 2 步实测：浅色皮肤 × 1.3 一片死白、带噪点）
        L = dl < 0 ? L * (1 + LightRange * dl) : L + 2 * LightRange * dl * L * (1 - L / 100);
        L = Math.Clamp(L, 0, 100);
        float ca = MathF.Cos(hue), sa = MathF.Sin(hue);
        // 超出 sRGB：保持亮度和色相，只把色度往回收（二分）
        if (!FromLab(L, chromaLab * ca, chromaLab * sa, c))
        {
            float lo = 0, hi = 1;
            for (int it = 0; it < 14; it++)
            {
                float mid = (lo + hi) / 2;
                if (FromLab(L, chromaLab * mid * ca, chromaLab * mid * sa, c)) lo = mid; else hi = mid;
            }
            FromLab(L, chromaLab * lo * ca, chromaLab * lo * sa, c);
        }
        for (int j = 0; j < 3; j++) c[j] = Math.Clamp(c[j], 0, 1);
    }

    // ---------------- 颜色空间 ----------------

    private static void Hsv(float r, float g, float b, out float h, out float s, out float v, out float chroma)
    {
        float mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
        chroma = mx - mn;
        v = mx;
        s = mx > 1e-6f ? chroma / mx : 0;
        if (chroma <= 1e-6f) { h = 0; return; }
        if (mx == r) h = (g - b) / chroma;
        else if (mx == g) h = (b - r) / chroma + 2;
        else h = (r - g) / chroma + 4;
        h *= 60;
        if (h < 0) h += 360;
        if (h >= 360) h -= 360;
    }

    private static float Smooth(float x, float a, float b)
    {
        float t = Math.Clamp((x - a) / (b - a), 0, 1);
        return t * t * (3 - 2 * t);
    }

    // sRGB（D65）↔ Lab
    private const float Xn = 0.95047f, Zn = 1.08883f;

    private static float ToLinear(float x) => x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
    private static float ToSrgb(float x) => x <= 0.0031308f ? x * 12.92f : 1.055f * MathF.Pow(x, 1 / 2.4f) - 0.055f;
    private static float F(float t) => t > 216f / 24389f ? MathF.Cbrt(t) : (24389f / 27f * t + 16) / 116;
    private static float Fi(float t) => t * t * t > 216f / 24389f ? t * t * t : (116 * t - 16) / (24389f / 27f);

    private static void ToLab(float r, float g, float b, out float L, out float A, out float B)
    {
        float lr = ToLinear(r), lg = ToLinear(g), lb = ToLinear(b);
        float fx = F((0.4124f * lr + 0.3576f * lg + 0.1805f * lb) / Xn);
        float fy = F(0.2126f * lr + 0.7152f * lg + 0.0722f * lb);
        float fz = F((0.0193f * lr + 0.1192f * lg + 0.9505f * lb) / Zn);
        L = 116 * fy - 16; A = 500 * (fx - fy); B = 200 * (fy - fz);
    }

    /// <summary>Lab → sRGB 写进 c；在 sRGB 里（留一点余量）返回 true。</summary>
    private static bool FromLab(float L, float A, float B, Span<float> c)
    {
        float fy = (L + 16) / 116, fx = fy + A / 500, fz = fy - B / 200;
        float x = Fi(fx) * Xn, y = Fi(fy), z = Fi(fz) * Zn;
        float lr = 3.2406f * x - 1.5372f * y - 0.4986f * z;
        float lg = -0.9689f * x + 1.8758f * y + 0.0415f * z;
        float lb = 0.0557f * x - 0.2040f * y + 1.0570f * z;
        const float eps = 1e-4f;
        bool inside = lr >= -eps && lr <= 1 + eps && lg >= -eps && lg <= 1 + eps && lb >= -eps && lb <= 1 + eps;
        c[0] = ToSrgb(Math.Clamp(lr, 0, 1)); c[1] = ToSrgb(Math.Clamp(lg, 0, 1)); c[2] = ToSrgb(Math.Clamp(lb, 0, 1));
        return inside;
    }
}
