using SmartPhoto.Core.Editing;

namespace SmartPhoto.Tests;

/// <summary>分色调节、新的饱和度、肤色保护（docs/design/hsl.md 第 8 节）。</summary>
public sealed class HslTests
{
    private static Adjustments Band(HslColor c, double h = 0, double s = 0, double l = 0) =>
        new() { Hsl = HslSettings.None.With(c, new HslBand { H = h, S = s, L = l }) };

    private static (float R, float G, float B) Map(Adjustments a, float r, float g, float b) => ColorTable.Map(a, r, g, b);

    private static float Chroma((float R, float G, float B) c) =>
        Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));

    private static float Chroma(float r, float g, float b) => Chroma((r, g, b));

    // ---- Lab 亮度（只为测试，和 ColorTable 一样的公式）
    private static double Lightness((float R, float G, float B) c)
    {
        static double Lin(double x) => x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        double y = 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
        return y > 216.0 / 24389 ? 116 * Math.Cbrt(y) - 16 : 24389.0 / 27 * y;
    }

    private static void AssertSame((float R, float G, float B) a, (float R, float G, float B) b, float tol = 1e-4f)
    {
        Assert.InRange(Math.Abs(a.R - b.R), 0, tol);
        Assert.InRange(Math.Abs(a.G - b.G), 0, tol);
        Assert.InRange(Math.Abs(a.B - b.B), 0, tol);
    }

    // ---------------- 什么时候要表 ----------------

    [Fact]
    public void NeedsColorTable_OnlyWhenNewSaturationOrBands()
    {
        Assert.False(new Adjustments().NeedsColorTable);
        Assert.False(new Adjustments { Saturation = 0.3 }.NeedsColorTable);              // 旧配方：颜色矩阵
        Assert.False(new Adjustments { Skin = true }.NeedsColorTable);                     // 没动饱和度
        Assert.True(new Adjustments { Saturation = 0.3, Skin = false }.NeedsColorTable);
        Assert.True(new Adjustments { Vibrance = -0.2, Skin = true }.NeedsColorTable);
        Assert.True(Band(HslColor.Blue, s: 0.2).NeedsColorTable);
        Assert.False(new Adjustments { Hsl = HslSettings.None }.NeedsColorTable);
    }

    [Fact]
    public void Build_WithoutChanges_IsIdentity()
    {
        var t = ColorTable.Build(new Adjustments { Hsl = HslSettings.None }, 5);
        for (int r = 0; r < 5; r++)
            for (int g = 0; g < 5; g++)
                for (int b = 0; b < 5; b++)
                {
                    int o = ((r * 5 + g) * 5 + b) * 3;
                    Assert.Equal(r / 4f, t[o], 5);
                    Assert.Equal(g / 4f, t[o + 1], 5);
                    Assert.Equal(b / 4f, t[o + 2], 5);
                }
    }

    [Fact]
    public void Build_OrderIsRSlowestBFastest_AndMatchesMap()
    {
        var a = new Adjustments { Saturation = 0.4, Skin = true, Hsl = HslSettings.None.With(HslColor.Green, new HslBand { H = 0.5, S = -0.3 }) };
        const int n = 9;
        var t = ColorTable.Build(a, n);
        Assert.Equal(n * n * n * 3, t.Length);
        foreach (var (r, g, b) in new[] { (1, 7, 2), (8, 0, 3), (4, 4, 4), (0, 6, 8) })
        {
            var m = Map(a, r / 8f, g / 8f, b / 8f);
            int o = ((r * n + g) * n + b) * 3;
            AssertSame(m, (t[o], t[o + 1], t[o + 2]));
        }
        Assert.All(t, v => Assert.InRange(v, 0f, 1f));
    }

    // ---------------- 分色调节 ----------------

    [Fact]
    public void Band_OnlyTouchesItsColors()
    {
        var a = Band(HslColor.Blue, h: 0.6, s: 0.8, l: -0.5);
        AssertSame(Map(a, 0.2f, 0.7f, 0.25f), (0.2f, 0.7f, 0.25f));   // 绿
        AssertSame(Map(a, 0.85f, 0.2f, 0.15f), (0.85f, 0.2f, 0.15f)); // 红
        var blue = Map(a, 0.25f, 0.35f, 0.85f);
        Assert.NotEqual(0.85f, blue.B, 3);
    }

    [Fact]
    public void Band_LeavesGreyAlone()
    {
        var a = Band(HslColor.Red, h: 1, s: 1, l: 1);
        foreach (float v in new[] { 0f, 0.2f, 0.5f, 0.9f, 1f })
            AssertSame(Map(a, v, v, v), (v, v, v));
        // 几乎灰（色度 0.02）：只受一点点影响（约 7%），颜色几乎不变
        var near = Map(a, 0.52f, 0.5f, 0.5f);
        Assert.InRange(Math.Abs(Lightness(near) - Lightness((0.52f, 0.5f, 0.5f))), 0, 2.5);
        Assert.InRange(Chroma(near), 0, 0.03f);
    }

    [Fact]
    public void Band_Saturation_MinusOneTurnsGrey_PlusOneIsStronger()
    {
        var red = (R: 0.8f, G: 0.2f, B: 0.2f);
        Assert.InRange(Chroma(Map(Band(HslColor.Red, s: -1), red.R, red.G, red.B)), 0, 0.01f);
        var muted = (R: 0.6f, G: 0.4f, B: 0.4f);
        Assert.True(Chroma(Map(Band(HslColor.Red, s: 1), muted.R, muted.G, muted.B)) > Chroma(muted.R, muted.G, muted.B) * 1.5f);
    }

    [Fact]
    public void Band_HueTurn_KeepsLightness()
    {
        var sky = (R: 0.45f, G: 0.65f, B: 0.95f);
        var turned = Map(Band(HslColor.Blue, h: -0.5), sky.R, sky.G, sky.B);
        Assert.InRange(Math.Abs(Lightness(turned) - Lightness(sky)), 0, 0.5);
        Assert.True(turned.G > sky.G);   // 往青色转
    }

    [Fact]
    public void Band_Lightness_ScalesL()
    {
        var sky = (R: 0.45f, G: 0.65f, B: 0.95f);   // 色相约 218°：蓝 0.63、青 0.37
        var darker = Map(Band(HslColor.Blue, l: -1), sky.R, sky.G, sky.B);
        double l0 = Lightness(sky), l1 = Lightness(darker);
        Assert.True(l1 < l0 - 5);
        Assert.True(l1 > l0 * 0.7 - 1);   // 最多 −30%
    }

    [Fact]
    public void Band_Brighten_NeverClipsToWhite()
    {
        var a = Band(HslColor.Orange, l: 1);
        var pale = (R: 0.93f, G: 0.85f, B: 0.80f);     // 浅色皮肤，L ≈ 88
        var r = Map(a, pale.R, pale.G, pale.B);
        double l0 = Lightness(pale), l1 = Lightness(r);
        Assert.InRange(l1 - l0, 1, 8);
        Assert.True(Chroma(r) > Chroma(pale) * 0.6f);   // 还是有颜色，不是死白
        var mid = (R: 0.7f, G: 0.45f, B: 0.25f);        // L ≈ 54：加十几
        Assert.InRange(Lightness(Map(a, mid.R, mid.G, mid.B)) - Lightness(mid), 10, 16);
    }

    [Fact]
    public void Band_NeighboursBlendSmoothly()
    {
        // 橙色中心 18°（皮肤），红色 0°：9° 两段各一半
        var a = Band(HslColor.Orange, s: -1);
        Hsv(0.8f, 0.38f, 0.2f, out float h);   // 18°：全在橙
        Assert.Equal(18, h, 0);
        Assert.InRange(Chroma(Map(a, 0.8f, 0.38f, 0.2f)), 0, 0.01f);
        var mid = (R: 0.8f, G: 0.29f, B: 0.2f);   // 9°：一半
        Hsv(mid.R, mid.G, mid.B, out h);
        Assert.Equal(9, h, 0);
        float c = Chroma(Map(a, mid.R, mid.G, mid.B)) / Chroma(mid.R, mid.G, mid.B);
        Assert.InRange(c, 0.4f, 0.6f);
        // 再往红一点：作用更小
        float c2 = Chroma(Map(a, 0.8f, 0.245f, 0.2f)) / Chroma(0.8f, 0.245f, 0.2f);
        Assert.True(c2 > c);
    }

    [Fact]
    public void Band_SkinHuesSitInOrange()
    {
        // 常见皮肤色相 13°–19°（这张脸的 p25–p75 是 13°–16°）：调橙色时权重都在 0.8 以上，不会一块一块的
        var a = Band(HslColor.Orange, s: -1);
        foreach (var g in new[] { 0.42f, 0.44f, 0.46f, 0.47f })   // 色相约 13°–19°
        {
            var skin = (R: 0.85f, G: g, B: 0.3f);
            float k = Chroma(Map(a, skin.R, skin.G, skin.B)) / Chroma(skin.R, skin.G, skin.B);
            Assert.InRange(k, 0, 0.2f);
        }
    }

    [Fact]
    public void Band_OutOfGamut_KeepsHueAndLightness()
    {
        var blue = (R: 0.1f, G: 0.2f, B: 0.95f);
        var r = Map(Band(HslColor.Blue, s: 1), blue.R, blue.G, blue.B);
        Assert.InRange(Math.Abs(Lightness(r) - Lightness(blue)), 0, 1.0);
        Assert.True(r.B > r.R && r.B > r.G);
    }

    private static void Hsv(float r, float g, float b, out float h)
    {
        float mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b)), c = mx - mn;
        h = mx == r ? (g - b) / c * 60 : mx == g ? ((b - r) / c + 2) * 60 : ((r - g) / c + 4) * 60;
        if (h < 0) h += 360;
    }

    // ---------------- 饱和度、自然饱和度、肤色保护 ----------------

    private static readonly (float R, float G, float B) SkinTone = (0.85f, 0.66f, 0.56f);   // 约 20°，饱和度 0.34
    private static readonly (float R, float G, float B) SkyTone = (0.35f, 0.55f, 0.85f);

    [Fact]
    public void SkinWeight_HighOnSkin_LowElsewhere()
    {
        Assert.True(ColorTable.SkinWeight(SkinTone.R, SkinTone.G, SkinTone.B) > 0.9f);
        Assert.Equal(0, ColorTable.SkinWeight(SkyTone.R, SkyTone.G, SkyTone.B));
        Assert.Equal(0, ColorTable.SkinWeight(0.2f, 0.7f, 0.25f));   // 绿
        Assert.Equal(0, ColorTable.SkinWeight(0.6f, 0.6f, 0.6f));    // 灰
        Assert.Equal(0, ColorTable.SkinWeight(0.95f, 0.5f, 0.05f));  // 很艳的橙（不是皮肤）
        Assert.Equal(0, ColorTable.SkinWeight(0.08f, 0.05f, 0.04f)); // 太暗
    }

    [Fact]
    public void Skin_ProtectsSkinOnly_WhenSaturating()
    {
        var on = new Adjustments { Saturation = 0.5, Skin = true };
        var off = new Adjustments { Saturation = 0.5, Skin = false };
        float c0 = Chroma(SkinTone.R, SkinTone.G, SkinTone.B);
        float cOn = Chroma(Map(on, SkinTone.R, SkinTone.G, SkinTone.B)), cOff = Chroma(Map(off, SkinTone.R, SkinTone.G, SkinTone.B));
        Assert.Equal(c0 * 1.5f, cOff, 3);
        Assert.InRange(cOn, c0 * 1.1f, c0 * 1.2f);   // 只加 30%
        AssertSame(Map(on, SkyTone.R, SkyTone.G, SkyTone.B), Map(off, SkyTone.R, SkyTone.G, SkyTone.B));
        // 往淡了调不保护
        var down = new Adjustments { Saturation = -0.5, Skin = true };
        Assert.Equal(c0 * 0.5f, Chroma(Map(down, SkinTone.R, SkinTone.G, SkinTone.B)), 3);
    }

    [Fact]
    public void NewSaturation_KeepsLuma()
    {
        var a = new Adjustments { Saturation = 0.4, Skin = false };
        var r = Map(a, SkyTone.R, SkyTone.G, SkyTone.B);
        float y0 = 0.2126f * SkyTone.R + 0.7152f * SkyTone.G + 0.0722f * SkyTone.B;
        Assert.Equal(y0, 0.2126f * r.R + 0.7152f * r.G + 0.0722f * r.B, 3);
    }

    [Fact]
    public void Vibrance_BoostsPaleMoreThanVivid()
    {
        var a = new Adjustments { Vibrance = 0.8, Skin = false };
        var pale = (R: 0.5f, G: 0.55f, B: 0.65f);
        var vivid = (R: 0.1f, G: 0.3f, B: 0.9f);
        float pk = Chroma(Map(a, pale.R, pale.G, pale.B)) / Chroma(pale.R, pale.G, pale.B);
        float vk = Chroma(Map(a, vivid.R, vivid.G, vivid.B)) / Chroma(vivid.R, vivid.G, vivid.B);
        Assert.True(pk > 1.4f);
        Assert.True(vk < 1.05f);
        // 往淡了调：均匀
        var down = new Adjustments { Vibrance = -0.5, Skin = false };
        Assert.Equal(0.5f, Chroma(Map(down, vivid.R, vivid.G, vivid.B)) / Chroma(vivid.R, vivid.G, vivid.B), 2);
    }

    // ---------------- 配方 ----------------

    [Fact]
    public void Recipe_WritesOnlyChangedBands_AndVersion8()
    {
        var r = new EditRecipe
        {
            Adjust = new Adjustments
            {
                Saturation = 0.2, Skin = true,
                Hsl = HslSettings.None.With(HslColor.Orange, new HslBand { S = -0.2, L = 0.1 }).With(HslColor.Blue, new HslBand { H = -0.1 }),
            },
        }.Normalized();
        var json = EditRecipeJson.Serialize(r);
        Assert.Equal("""{"v":8,"adjust":{"saturation":0.2,"hsl":{"orange":{"s":-0.2,"l":0.1},"blue":{"h":-0.1}},"skin":true}}""", json);
        Assert.Equal(r, EditRecipeJson.Parse(json));
        Assert.Equal(8, EditRecipe.CurrentVersion);
    }

    [Fact]
    public void Recipe_OldSaturation_Unchanged()
    {
        // 旧配方（没有 skin）：版本、JSON、哈希都不变
        const string old = """{"v":1,"adjust":{"saturation":0.3,"vibrance":0.2}}""";
        var r = EditRecipeJson.Parse(old);
        Assert.Null(r.Adjust.Skin);
        Assert.False(r.Adjust.NeedsColorTable);
        Assert.Equal(old, EditRecipeJson.Serialize(r));
    }

    [Fact]
    public void Normalized_DropsSkinWithoutSaturation_AndEmptyBands()
    {
        var a = new Adjustments
        {
            Exposure = 0.1, Skin = true,
            Hsl = HslSettings.None.With(HslColor.Red, new HslBand { H = 0.00001 }).With(HslColor.Green, new HslBand { S = 2 }),
        }.Normalized();
        Assert.Null(a.Skin);
        Assert.NotNull(a.Hsl);
        Assert.True(a.Hsl!.Get(HslColor.Red).IsIdentity);
        Assert.Null(a.Hsl.Red);
        Assert.Equal(1, a.Hsl.Get(HslColor.Green).S);
        Assert.Null(new Adjustments { Hsl = HslSettings.None.With(HslColor.Red, new HslBand { H = 0.00001 }) }.Normalized().Hsl);
        Assert.True(new Adjustments { Skin = true, Hsl = HslSettings.None }.Normalized().IsIdentity);
        Assert.Equal(1, EditRecipeJson.VersionOf(new EditRecipe { Adjust = new Adjustments { Skin = true } }.Normalized()));
    }

    [Fact]
    public void CopyPaste_AndVideo_CarryBands()
    {
        var look = new EditRecipe { Adjust = Band(HslColor.Green, s: 0.5) with { Saturation = 0.3, Skin = false } }.Normalized();
        var pasted = new EditRecipe { Geometry = new GeometrySettings { QuarterTurns = 1 } }.WithLookOf(look);
        Assert.Equal(look.Adjust, pasted.Adjust);
        Assert.True(look.HasVideoLook);
        Assert.Equal(look.Adjust, look.ForVideo().Adjust);
    }
}
