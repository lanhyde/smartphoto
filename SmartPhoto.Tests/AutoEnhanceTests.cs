using SmartPhoto.Core.Editing;

namespace SmartPhoto.Tests;

/// <summary>一键自动增强（docs/design/auto-enhance.md 第 11 节）：用合成的小图测统计和建议。</summary>
public sealed class AutoEnhanceTests
{
    private const int W = 64, H = 48;

    /// <summary>每个像素的颜色由 (x, y) 决定。</summary>
    private static byte[] Image(Func<int, int, (double R, double G, double B)> color)
    {
        var px = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                var (r, g, b) = color(x, y);
                int i = (y * W + x) * 4;
                px[i] = (byte)Math.Round(Math.Clamp(b, 0, 1) * 255);
                px[i + 1] = (byte)Math.Round(Math.Clamp(g, 0, 1) * 255);
                px[i + 2] = (byte)Math.Round(Math.Clamp(r, 0, 1) * 255);
                px[i + 3] = 255;
            }
        return px;
    }

    /// <summary>灰度渐变 lo..hi，带一点颜色（chroma：r 加、b 减）。</summary>
    private static byte[] Ramp(double lo, double hi, double chroma = 0.1) => Image((x, y) =>
    {
        double v = lo + (hi - lo) * (x + y * W) / (W * H - 1.0);
        return (v + chroma / 2, v, v - chroma / 2);
    });

    private static Adjustments Suggest(byte[] px, out AutoEnhanceNotes notes,
        IReadOnlyList<(double, double, double, double)>? faces = null) =>
        AutoEnhance.Suggest(AutoEnhance.Measure(px, W, H, faces), out notes);

    [Fact]
    public void Measure_Percentiles()
    {
        var s = AutoEnhance.Measure(Ramp(0, 1, 0), W, H);
        Assert.InRange(s.P50, 0.48, 0.52);
        Assert.InRange(s.P05, 0.03, 0.07);
        Assert.InRange(s.P99, 0.97, 1.0);
        Assert.InRange(s.Mean, 0.48, 0.52);
        Assert.True(s.IsMono);
        Assert.Null(s.FaceY);
    }

    [Fact]
    public void Measure_FaceUsesTheMiddleOfTheBox()
    {
        // 左半边暗（0.2），右半边亮（0.8）；脸框在右半边
        var px = Image((x, y) => x < W / 2 ? (0.2, 0.2, 0.2) : (0.8, 0.8, 0.8));
        var s = AutoEnhance.Measure(px, W, H, [(0.55, 0.2, 0.4, 0.6)]);
        Assert.NotNull(s.FaceY);
        Assert.InRange(s.FaceY!.Value, 0.78, 0.82);
        Assert.InRange(s.FaceArea, 0.23, 0.25);
    }

    [Fact]
    public void Measure_RejectsShortBuffer() =>
        Assert.Throws<ArgumentException>(() => AutoEnhance.Measure(new byte[10], W, H));

    [Fact]
    public void WellExposedPhoto_NoChange()
    {
        var a = Suggest(Ramp(0.05, 0.95, 0.15), out var notes);
        Assert.True(a.IsIdentity);
        Assert.True(notes.HasFlag(AutoEnhanceNotes.NoChange));
    }

    [Fact]
    public void UnderexposedPhoto_ExposureThenBrightness()
    {
        // 整张暗、亮部也没到顶：曝光 + 亮度
        var a = Suggest(Ramp(0.02, 0.45, 0.15), out var notes);
        Assert.InRange(a.Exposure, 0.1, 0.5 / 1.5 + 1e-4);
        Assert.InRange(a.Brightness, 0, 0.35);
        Assert.False(notes.HasFlag(AutoEnhanceNotes.LowKey));
    }

    [Fact]
    public void LowKeyWithLights_OnlyASmallLift()
    {
        // 大部分很暗，有一小块亮光源（夜景、灯）
        var px = Image((x, y) => x < 6 && y < 6 ? (1.0, 0.95, 0.8) : (0.1 + 0.002 * x, 0.08, 0.06));
        var a = Suggest(px, out var notes);
        Assert.True(notes.HasFlag(AutoEnhanceNotes.LowKey));
        Assert.Equal(0, a.Exposure);
        Assert.InRange(a.Brightness, 0, 0.12);
        Assert.Equal(0, a.Shadows);
        Assert.Equal(0, a.Contrast);
    }

    [Fact]
    public void BrightDocument_NotDarkened()
    {
        // 白纸：很亮、几乎没颜色、还有些过曝
        var a = Suggest(Ramp(0.75, 1.0, 0.01), out _);
        Assert.True(a.Brightness >= 0);
        Assert.Equal(0, a.Highlights);
        Assert.Equal(0, a.Contrast);
        Assert.Equal(0, a.Vibrance);
    }

    [Fact]
    public void PortraitOnWhiteBackdrop_NotDarkened()
    {
        // 白背景占一半（过曝），脸本身亮度正常（2026-12-13 在应用里试：以前会亮度 −15、高光 −40，脸变暗、背景发灰）
        var px = Image((x, y) => x >= 20 && x < 44 && y >= 10 && y < 40 ? (0.85, 0.74, 0.66) : y < H / 2 ? (1.0, 1.0, 1.0) : (0.6 + 0.004 * x, 0.55, 0.5));
        var a = Suggest(px, out var notes, [(20.0 / W, 10.0 / H, 24.0 / W, 30.0 / H)]);
        Assert.True(notes.HasFlag(AutoEnhanceNotes.Face));
        Assert.True(a.Brightness >= 0);
        Assert.Equal(0, a.Highlights);
    }

    [Fact]
    public void FlatPhoto_AddsContrastAndVibrance_NeverReduces()
    {
        var a = Suggest(Ramp(0.35, 0.65, 0.07), out _);
        Assert.InRange(a.Contrast, 0.05, 0.25);
        Assert.InRange(a.Vibrance, 0.05, 0.15);
        Assert.True(a.Skin);

        var punchy = Suggest(Ramp(0.0, 1.0, 0.2), out _);
        Assert.True(punchy.Contrast >= 0);
    }

    [Fact]
    public void BacklitPortrait_LiftsShadows()
    {
        // 背景亮（0.75），脸暗（0.25）
        var px = Image((x, y) => x >= 24 && x < 40 && y >= 12 && y < 36 ? (0.28, 0.25, 0.22) : (0.75 + 0.002 * x, 0.75, 0.72));
        var a = Suggest(px, out var notes, [(24.0 / W, 12.0 / H, 16.0 / W, 24.0 / H)]);
        Assert.True(notes.HasFlag(AutoEnhanceNotes.Face));
        Assert.True(notes.HasFlag(AutoEnhanceNotes.Backlit));
        Assert.InRange(a.Shadows, 0.1, 0.35);
        Assert.True(a.Brightness > 0);
    }

    [Fact]
    public void SlightBlueCast_HalfCorrected()
    {
        // 灰色的东西偏蓝 0.1（中间调），旁边有些颜色
        var px = Image((x, y) => x < W / 2 ? (0.25 + 0.01 * y, 0.5, 0.3) : (0.5, 0.52, 0.55 + 0.001 * y));
        var a = Suggest(px, out var notes);
        Assert.True(notes.HasFlag(AutoEnhanceNotes.Cool));
        Assert.InRange(a.Warmth, 0.02, 0.2);
    }

    [Fact]
    public void StrongColoredLight_NotCorrected()
    {
        // 很浓的紫色灯光：当作故意的
        var px = Image((x, y) => (0.45 + 0.003 * x, 0.15, 0.7));
        var a = Suggest(px, out _);
        Assert.Equal(0, a.Warmth);
        Assert.Equal(0, a.Tint);
    }

    [Fact]
    public void MonoPhoto_NoColorChanges()
    {
        var a = Suggest(Ramp(0.02, 0.4, 0), out var notes);
        Assert.True(notes.HasFlag(AutoEnhanceNotes.Mono));
        Assert.Equal(0, a.Vibrance);
        Assert.Equal(0, a.Warmth);
        Assert.Equal(0, a.Tint);
        Assert.True(a.Brightness > 0 || a.Exposure > 0);
    }

    [Fact]
    public void BlankPhoto_NotTouched()
    {
        var a = Suggest(Image((_, _) => (0.01, 0.01, 0.01)), out var notes);
        Assert.True(a.IsIdentity);
        Assert.True(notes.HasFlag(AutoEnhanceNotes.Blank));
    }

    [Fact]
    public void Suggestions_StayWithinCaps()
    {
        var rng = new Random(5);
        for (int t = 0; t < 200; t++)
        {
            double lo = rng.NextDouble() * 0.6, hi = lo + rng.NextDouble() * (1 - lo), c = rng.NextDouble() * 0.3;
            var a = Suggest(Ramp(lo, hi, c), out _);
            Assert.InRange(a.Exposure, 0, 0.3334);
            Assert.InRange(a.Brightness, -0.15, 0.35);
            Assert.InRange(a.Highlights, -0.4, 0);
            Assert.InRange(a.Shadows, 0, 0.35);
            Assert.InRange(a.Contrast, 0, 0.25);
            Assert.InRange(a.Vibrance, 0, 0.15);
            Assert.InRange(a.Warmth, 0, 0.2);
            Assert.InRange(a.Tint, -0.15, 0.15);
            Assert.Equal(0, a.Saturation);
            Assert.Equal(0, a.Sharpness);
            Assert.Equal(0, a.Vignette);
        }
    }

    [Fact]
    public void Apply_OverwritesTheEightAndKeepsTheRest()
    {
        var current = new Adjustments
        {
            Exposure = 0.5, Contrast = -0.3, Warmth = -0.4, Sharpness = 0.6, Vignette = 0.2, Saturation = 0.3, Skin = false,
            Hsl = new HslSettings(),
        };
        var suggestion = new Adjustments { Brightness = 0.2, Vibrance = 0.1, Skin = true };
        var a = AutoEnhance.Apply(current, suggestion);
        Assert.Equal(0, a.Exposure);
        Assert.Equal(0.2, a.Brightness);
        Assert.Equal(0, a.Contrast);
        Assert.Equal(0, a.Warmth);
        Assert.Equal(0.1, a.Vibrance);
        Assert.Equal(0.6, a.Sharpness);
        Assert.Equal(0.2, a.Vignette);
        Assert.Equal(0.3, a.Saturation);
        Assert.False(a.Skin);   // 用户选的「不保护肤色」不变
    }

    [Fact]
    public void Apply_KeepsTheOldSaturationAlgorithm()
    {
        // 旧配方：饱和度用颜色矩阵（Skin = null）。加了自然饱和度也不能换算法，不然饱和度的样子会变
        var a = AutoEnhance.Apply(new Adjustments { Saturation = 0.3 }, new Adjustments { Vibrance = 0.1, Skin = true });
        Assert.Null(a.Skin);
        var b = AutoEnhance.Apply(new Adjustments(), new Adjustments { Vibrance = 0.1, Skin = true });
        Assert.True(b.Skin);
        var c = AutoEnhance.Apply(new Adjustments { Vibrance = 0.4, Skin = true }, new Adjustments());
        Assert.Null(c.Skin);   // 饱和度、自然饱和度都是 0：去掉
    }
}
