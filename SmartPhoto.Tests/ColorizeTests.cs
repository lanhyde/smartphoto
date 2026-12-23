using SmartPhoto.Core.Colorizing;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>老照片自动上色第 1 步（docs/design/colorize.md）：Lab、模型输入、上色合成、样子和强度、黑白判断、颜色图、缓存、配方。</summary>
public sealed class ColorizeTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private static BgraImage Solid(int w, int h, byte b, byte g, byte r)
    {
        var p = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { p[i * 4] = b; p[i * 4 + 1] = g; p[i * 4 + 2] = r; p[i * 4 + 3] = 255; }
        return new BgraImage(p, w, h);
    }

    /// <summary>从左到右由暗到亮的灰（每个像素 B = G = R）。</summary>
    private static BgraImage GreyRamp(int w, int h)
    {
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                p[o] = p[o + 1] = p[o + 2] = (byte)(20 + x * 215 / Math.Max(1, w - 1)); p[o + 3] = 255;
            }
        return new BgraImage(p, w, h);
    }

    private static ColorMap ConstantMap(int size, sbyte a, sbyte b)
    {
        var ab = new sbyte[size * size * 2];
        for (int i = 0; i < size * size; i++) { ab[i * 2] = a; ab[i * 2 + 1] = b; }
        return new ColorMap(size, ab);
    }

    private static (float L, float A, float B) LabAt(BgraImage img, int x, int y)
    {
        int o = (y * img.Width + x) * 4;
        return LabColor.FromBgr(img.Pixels[o], img.Pixels[o + 1], img.Pixels[o + 2]);
    }

    // ---------------- Lab ----------------

    [Fact]
    public void Lab_KnownValuesAndGrey()
    {
        var (l, a, b) = LabColor.FromBgr(0, 0, 255);   // 纯红
        Assert.InRange(l, 53.0, 53.5); Assert.InRange(a, 79.5, 80.6); Assert.InRange(b, 66.7, 67.7);
        (l, a, b) = LabColor.FromBgr(255, 255, 255);
        Assert.InRange(l, 99.9, 100.1); Assert.InRange(Math.Abs(a), 0, 0.05); Assert.InRange(Math.Abs(b), 0, 0.05);
        foreach (byte v in new byte[] { 0, 1, 10, 50, 128, 200, 254 })
        {
            (l, a, b) = LabColor.FromBgr(v, v, v);
            Assert.InRange(Math.Abs(a), 0, 0.05); Assert.InRange(Math.Abs(b), 0, 0.05);
        }
    }

    [Fact]
    public void Lab_RoundTripWithinOneLevel()
    {
        var rnd = new Random(1);
        Span<byte> o = stackalloc byte[4];
        for (int i = 0; i < 5000; i++)
        {
            byte b = (byte)rnd.Next(256), g = (byte)rnd.Next(256), r = (byte)rnd.Next(256);
            var (l, a, bb) = LabColor.FromBgr(b, g, r);
            LabColor.ToBgr(l, a, bb, o, 0);
            Assert.InRange(o[0] - b, -1, 1); Assert.InRange(o[1] - g, -1, 1); Assert.InRange(o[2] - r, -1, 1);
        }
    }

    [Fact]
    public void Lab_LightnessAndLuminanceAreInverse()
    {
        for (float l = 0; l <= 100; l += 2.5f)
            Assert.InRange(LabColor.LightnessOf(LabColor.LuminanceOf(l)) - l, -0.01, 0.01);
    }

    // ---------------- 模型输入 ----------------

    [Fact]
    public void ModelInput_IsGreyOfTheSameLightness()
    {
        var img = Solid(300, 200, 40, 160, 220);   // 橙色
        var grey = ColorizeEngine.ModelInput(img, 16);
        Assert.Equal(256, grey.Length);
        var (l, _, _) = LabColor.FromBgr(40, 160, 220);
        byte v = (byte)Math.Round(grey[0] * 255);
        var (lg, ag, bg) = LabColor.FromBgr(v, v, v);
        Assert.InRange(lg - l, -0.5, 0.5);
        Assert.All(grey, x => Assert.InRange(x - grey[0], -1e-5, 1e-5));
    }

    [Fact]
    public void ModelInput_StretchesToSquareAndAveragesAreas()
    {
        // 左半黑、右半白，宽 1000 高 10：压成 4 × 4 后左两列黑、右两列白
        var p = new byte[1000 * 10 * 4];
        for (int y = 0; y < 10; y++)
            for (int x = 500; x < 1000; x++) { int o = (y * 1000 + x) * 4; p[o] = p[o + 1] = p[o + 2] = 255; }
        var grey = ColorizeEngine.ModelInput(new BgraImage(p, 1000, 10), 4);
        for (int v = 0; v < 4; v++)
        {
            Assert.InRange(grey[v * 4], 0, 0.001); Assert.InRange(grey[v * 4 + 1], 0, 0.001);
            Assert.InRange(grey[v * 4 + 2], 0.999, 1); Assert.InRange(grey[v * 4 + 3], 0.999, 1);
        }
        // 3 像素宽压成 2：中间的像素一半算左边一半算右边
        var q = Solid(3, 1, 0, 0, 0);
        q.Pixels[4] = q.Pixels[5] = q.Pixels[6] = 255;
        var g2 = ColorizeEngine.ModelInput(q, 2);
        Assert.Equal(g2[0], g2[1], 4);
        Assert.InRange(g2[0], 0.3, 0.9);
    }

    // ---------------- 上色合成 ----------------

    [Fact]
    public void Apply_KeepsLightnessAndUsesMapColour()
    {
        var img = GreyRamp(400, 50);
        var before = (byte[])img.Pixels.Clone();
        ColorizeEngine.Apply(img, ConstantMap(8, 20, -10), ColorizeLook.Natural, 1);
        var orig = new BgraImage(before, 400, 50);
        foreach (int x in new[] { 60, 150, 250, 350 })
        {
            var (l0, _, _) = LabAt(orig, x, 25);
            var (l, a, b) = LabAt(img, x, 25);
            Assert.InRange(l - l0, -1, 1);
            Assert.InRange(a, 18, 22); Assert.InRange(b, -12, -8);
        }
    }

    [Fact]
    public void Apply_StrengthZeroChangesNothing_HalfIsHalfway()
    {
        var img = Solid(64, 64, 60, 120, 180);
        var before = (byte[])img.Pixels.Clone();
        ColorizeEngine.Apply(img, ConstantMap(8, -30, 40), ColorizeLook.Natural, 0);
        Assert.Equal(before, img.Pixels);

        var (_, a0, b0) = LabColor.FromBgr(60, 120, 180);
        ColorizeEngine.Apply(img, ConstantMap(8, -30, 40), ColorizeLook.Natural, 0.5);
        var (_, a, b) = LabAt(img, 32, 32);
        Assert.InRange(a - (a0 + (-30 - a0) * 0.5f), -1.5, 1.5);
        Assert.InRange(b - (b0 + (40 - b0) * 0.5f), -1.5, 1.5);
    }

    [Fact]
    public void Looks_VividStrongerVintagePalerAndWarmer()
    {
        Assert.Equal((10f, -20f), ColorizeEngine.Look(10, -20, 50, ColorizeLook.Natural));
        var (va, vb) = ColorizeEngine.Look(10, -20, 50, ColorizeLook.Vivid);
        Assert.Equal(13, va, 3); Assert.Equal(-26, vb, 3);
        var (wa, wb) = ColorizeEngine.Look(10, -20, 50, ColorizeLook.Vintage);
        Assert.Equal(10 * 0.6 + 3, wa, 3); Assert.Equal(-20 * 0.6 + 12, wb, 3);
        // 最亮、最暗的地方不加暖
        var (ka, kb) = ColorizeEngine.Look(10, -20, 100, ColorizeLook.Vintage);
        Assert.Equal(6, ka, 2); Assert.Equal(-12, kb, 2);
    }

    [Fact]
    public void Apply_StretchesMapToTargetSize()
    {
        // 颜色图左半红（a +40）、右半绿（a -40）；照片 1000 × 100：左边的像素偏红、右边偏绿
        var ab = new sbyte[16 * 16 * 2];
        for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++) ab[(y * 16 + x) * 2] = (sbyte)(x < 8 ? 40 : -40);
        var img = Solid(1000, 100, 128, 128, 128);
        ColorizeEngine.Apply(img, new ColorMap(16, ab), ColorizeLook.Natural, 1);
        Assert.InRange(LabAt(img, 100, 50).A, 35, 45);
        Assert.InRange(LabAt(img, 900, 50).A, -45, -35);
        Assert.InRange(LabAt(img, 500, 50).A, -5, 5);   // 正中间是过渡
    }

    // ---------------- 颜色图 ----------------

    [Fact]
    public void ColorMap_FromPlanesRoundsAndClamps()
    {
        var planes = new float[2 * 4];
        planes[0] = 12.4f; planes[1] = -200; planes[2] = 300; planes[3] = float.NaN;
        planes[4] = -7.6f; planes[5] = 0.5f; planes[6] = 1; planes[7] = 2;
        var m = ColorMap.FromPlanes(planes, 2);
        Assert.Equal(new sbyte[] { 12, -8, -128, 0, 127, 1, 0, 2 }, m.Ab);
        Assert.Throws<ArgumentException>(() => ColorMap.FromPlanes(new float[7], 2));
    }

    [Fact]
    public void ColorMap_WriteReadAndCorrupt()
    {
        var rnd = new Random(3);
        var ab = new sbyte[32 * 32 * 2];
        for (int i = 0; i < ab.Length; i++) ab[i] = (sbyte)rnd.Next(-128, 128);
        var ms = new MemoryStream();
        new ColorMap(32, ab).Write(ms);
        ms.Position = 0;
        var back = ColorMap.Read(ms);
        Assert.NotNull(back);
        Assert.Equal(32, back!.Size);
        Assert.Equal(ab, back.Ab);
        Assert.Null(ColorMap.Read(new MemoryStream([1, 2, 3, 4, 5, 6, 7, 8])));
        var bytes = ms.ToArray();
        Assert.Null(ColorMap.Read(new MemoryStream(bytes[..20])));
    }

    [Fact]
    public void ColorMap_SampleIsBilinear()
    {
        var m = new ColorMap(2, [0, 0, 100, 50, 0, 0, 100, 50]);
        Assert.Equal((50f, 25f), m.Sample(0.5f, 0.5f));
        Assert.Equal((0f, 0f), m.Sample(-3, 0));
        Assert.Equal((100f, 50f), m.Sample(9, 9));
    }

    // ---------------- 黑白判断 ----------------

    [Fact]
    public void Detector_GreySepiaColour()
    {
        Assert.Equal(PhotoTint.Grayscale, GrayscaleDetector.Analyze(GreyRamp(400, 300)).Tint);

        // 泛黄：同一个黄褐色调，由暗到亮
        var sepia = GreyRamp(400, 300);
        for (int i = 0; i < 400 * 300; i++)
        {
            var (l, _, _) = LabColor.FromBgr(sepia.Pixels[i * 4], sepia.Pixels[i * 4], sepia.Pixels[i * 4]);
            LabColor.ToBgr(l, 4, 16, sepia.Pixels, i * 4);
        }
        var s = GrayscaleDetector.Analyze(sepia);
        Assert.Equal(PhotoTint.Sepia, s.Tint);

        // 彩色：左半红、右半蓝
        var col = Solid(400, 300, 40, 40, 200);
        for (int y = 0; y < 300; y++) for (int x = 200; x < 400; x++) { int o = (y * 400 + x) * 4; col.Pixels[o] = 200; col.Pixels[o + 2] = 40; }
        Assert.Equal(PhotoTint.Color, GrayscaleDetector.Analyze(col).Tint);

        // 几乎全黑：没几个能看的像素，当彩色（不提示）
        Assert.Equal(PhotoTint.Color, GrayscaleDetector.Analyze(Solid(400, 300, 3, 3, 3)).Tint);
    }

    [Fact]
    public void Detector_ShouldSuggest()
    {
        Assert.True(GrayscaleDetector.ShouldSuggest(PhotoTint.Grayscale, 0));
        Assert.True(GrayscaleDetector.ShouldSuggest(PhotoTint.Sepia, GrayscaleDetector.MaxTextLength));
        Assert.False(GrayscaleDetector.ShouldSuggest(PhotoTint.Grayscale, GrayscaleDetector.MaxTextLength + 1));
        Assert.False(GrayscaleDetector.ShouldSuggest(PhotoTint.Color, 0));
    }

    // ---------------- 缓存 ----------------

    private static readonly ColorizeSettings On = ColorizeModelIds.Default;

    [Fact]
    public void Cache_KeyChangesWithRetouchAndModelNotWithLook()
    {
        var src = RetouchCache.SourceKey(@"E:\a.jpg", 100, 200);
        var noRetouch = ColorizeCache.RetouchStateKey(src, 800, 600, RetouchSettings.None, true);
        Assert.Equal("-", noRetouch);
        var retouch = new RetouchSettings { Strokes = [new RetouchStroke { Radius = 0.02, How = "model", Points = [0.5, 0.5] }] };
        var withModel = ColorizeCache.RetouchStateKey(src, 800, 600, retouch, true);
        var withoutModel = ColorizeCache.RetouchStateKey(src, 800, 600, retouch, false);
        Assert.NotEqual(withModel, withoutModel);

        var k = ColorizeCache.MapKey(src, noRetouch, On);
        Assert.NotEqual(k, ColorizeCache.MapKey(src, withModel, On));
        Assert.NotEqual(k, ColorizeCache.MapKey(src, noRetouch, On with { V = 2 }));
        Assert.NotEqual(k, ColorizeCache.MapKey(RetouchCache.SourceKey(@"E:\a.jpg", 100, 201), noRetouch, On));
        Assert.Equal(k, ColorizeCache.MapKey(src, noRetouch, On with { Look = "vivid", Strength = 0.3 }));
    }

    [Fact]
    public void Cache_SaveLoadDeleteCleanup()
    {
        var cache = new ColorizeCache(_dir.File("colorize"));
        Assert.Null(cache.TryLoad("aaaa", "bbbb"));
        cache.Save("aaaa", "bbbb", ConstantMap(8, 5, 6));
        cache.Save("aaaa", "cccc", ConstantMap(8, 5, 6));
        cache.Save("dddd", "bbbb", ConstantMap(8, 5, 6));
        Assert.Equal(ConstantMap(8, 5, 6).Ab, cache.TryLoad("aaaa", "bbbb")!.Ab);

        File.WriteAllBytes(Path.Combine(cache.Directory, "dddd-eeee" + ColorizeCache.Extension), [1, 2, 3]);
        Assert.Null(cache.TryLoad("dddd", "eeee"));   // 坏的：删掉
        Assert.False(File.Exists(Path.Combine(cache.Directory, "dddd-eeee" + ColorizeCache.Extension)));

        Assert.Equal(2, cache.DeleteSource("aaaa"));
        Assert.Null(cache.TryLoad("aaaa", "cccc"));
        var old = Path.Combine(cache.Directory, "dddd-bbbb" + ColorizeCache.Extension);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-100));
        Assert.Equal(1, cache.Cleanup(TimeSpan.FromDays(90), DateTime.UtcNow));
        Assert.Equal(0, new ColorizeCache(_dir.File("none")).Cleanup(TimeSpan.FromDays(90), DateTime.UtcNow));
    }

    private sealed class FakeModel(sbyte a, sbyte b) : IColorizeModel
    {
        public int Calls;
        public int Size => 16;
        public ColorMap Predict(float[] grey)
        {
            Calls++;
            Assert.Equal(16 * 16, grey.Length);
            return ConstantMap(16, a, b);
        }
    }

    [Fact]
    public void Renderer_ComputesOnceThenUsesCache()
    {
        var renderer = new ColorizeRenderer(new ColorizeCache(_dir.File("c")));
        var model = new FakeModel(30, 30);
        var work = GreyRamp(200, 100);
        var r1 = renderer.Render(work, work, On, "src", "-", model);
        Assert.True(r1.Applied);
        Assert.Equal(1, model.Calls);
        Assert.InRange(LabAt(work, 100, 50).A, 27, 33);

        // 换样子、强度：不重跑模型
        var img2 = GreyRamp(200, 100);
        renderer.Render(img2, img2, On with { Look = "vivid", Strength = 0.5 }, "src", "-", model);
        Assert.Equal(1, model.Calls);

        // 只用缓存贴到另一个尺寸的图
        var small = GreyRamp(50, 25);
        Assert.True(renderer.ApplyCached(small, On, "src", "-").Applied);
        Assert.InRange(LabAt(small, 25, 12).A, 27, 33);

        // 修补变了：重算
        var img3 = GreyRamp(200, 100);
        renderer.Render(img3, img3, On, "src", "retouched", model);
        Assert.Equal(2, model.Calls);
    }

    [Fact]
    public void Renderer_NoModelNoCache_LeavesBlackAndWhite()
    {
        var renderer = new ColorizeRenderer(new ColorizeCache(_dir.File("c2")));
        var img = GreyRamp(100, 50);
        var before = (byte[])img.Pixels.Clone();
        var r = renderer.Render(img, img, On, "src", "-", model: null);
        Assert.False(r.Applied);
        Assert.True(r.ModelMissing);
        Assert.Equal(before, img.Pixels);
        Assert.False(renderer.ApplyCached(img, On, "src", "-").Applied);
        // 没上色的配方：什么都不做，也不算缺模型
        Assert.Equal(new ColorizeResult(false, false), renderer.Render(img, img, ColorizeSettings.None, "src", "-", null));
    }

    // ---------------- 配方 ----------------

    [Fact]
    public void Recipe_SerializeParseAndVersion()
    {
        var r = new EditRecipe { Colorize = On with { Look = "vintage", Strength = 0.75 } };
        Assert.False(r.IsIdentity);
        Assert.Equal(7, EditRecipeJson.VersionOf(r));
        var json = EditRecipeJson.Serialize(r);
        Assert.Contains("\"v\":7", json);
        Assert.Contains("\"colorize\":{\"model\":\"ddcolor-l\",\"v\":1,\"look\":\"vintage\",\"strength\":0.75}", json);
        var back = EditRecipeJson.Parse(json);
        Assert.Equal(r.Colorize, back.Colorize);
        Assert.Equal(ColorizeLook.Vintage, back.Colorize.LookKind);

        // 没上色的配方不写 colorize，版本照旧
        var plain = new EditRecipe { Adjust = new Adjustments { Exposure = 0.2 } };
        Assert.DoesNotContain("colorize", EditRecipeJson.Serialize(plain));
        Assert.Equal(1, EditRecipeJson.VersionOf(plain));
        Assert.Equal(ColorizeSettings.None, EditRecipeJson.Parse(EditRecipeJson.Serialize(plain)).Colorize);
    }

    [Fact]
    public void Recipe_NormalizesColorize()
    {
        var n = new EditRecipe { Colorize = new ColorizeSettings { Model = " ddcolor-l ", V = 0, Look = "weird", Strength = 1.7 } }.Normalized();
        Assert.Equal(new ColorizeSettings { Model = "ddcolor-l", V = 1, Look = "natural", Strength = 1 }, n.Colorize);
        Assert.Equal(0.1235, new ColorizeSettings { Model = "x", Strength = 0.12346 }.Normalized().Strength);
        Assert.Equal(ColorizeSettings.None, new ColorizeSettings { Model = "", Look = "vivid" }.Normalized());
        Assert.True(new EditRecipe { Colorize = new ColorizeSettings { Model = "" } }.Normalized().IsIdentity);
        // 强度 0 还是「上了色」（滑块拖到 0，按钮还在）
        Assert.False(new EditRecipe { Colorize = On with { Strength = 0 } }.Normalized().IsIdentity);
    }

    [Fact]
    public void Recipe_CopyPasteCarriesColorize_VideoDoesNot()
    {
        var source = new EditRecipe { Colorize = On };
        Assert.True(source.HasLook);
        Assert.False(source.HasVideoLook);
        var mine = new EditRecipe { Geometry = new GeometrySettings { QuarterTurns = 1 } };
        var pasted = mine.WithLookOf(source);
        Assert.Equal(On, pasted.Colorize);
        Assert.Equal(1, pasted.Geometry.QuarterTurns);
        Assert.Equal(ColorizeSettings.None, mine.WithLookAndTurnOf(source).Colorize);
        Assert.Equal(ColorizeSettings.None, source.ForVideo().Colorize);
        // 贴「不处理」：上色也去掉
        Assert.Equal(ColorizeSettings.None, source.WithLookOf(EditRecipe.Identity).Colorize);
    }

    // ---------------- 模型包 ----------------

    [Fact]
    public void ModelPackage_FilesAndManifest()
    {
        Assert.Equal(2, ColorizeModelPackage.Files.Count);
        Assert.Contains(ColorizeModelPackage.Files, f => f.Id == ColorizeModelPackage.ColorizeId && f.File == "ddcolor.onnx");
        Assert.InRange(ColorizeModelPackage.TotalBytes, 480_000_000, 500_000_000);
        Assert.True(ColorizeModelPackage.CanDownload);
        Assert.StartsWith("https://huggingface.co/promisecode81/smartphoto-scene-models/resolve/230522279f", ColorizeModelPackage.BaseUrl);
        Assert.Null(ColorizeModelPackage.TryReadVersion(_dir.File("none")));

        var dir = _dir.File("pkg");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "ddcolor.onnx"), new byte[5]);
        File.WriteAllText(Path.Combine(dir, ColorizeModelPackage.ManifestFile),
            """{"version":1,"files":[{"id":"colorize","file":"ddcolor.onnx","sha256":"00","size":5}]}""");
        Assert.Equal(1, ColorizeModelPackage.TryReadVersion(dir));
        Assert.Throws<ColorizeModelUnavailableException>(() => ColorizeModelPackage.ReadManifest(dir, verifyHashes: true));
        File.WriteAllText(Path.Combine(dir, ColorizeModelPackage.ManifestFile),
            """{"version":1,"files":[{"id":"other","file":"ddcolor.onnx","sha256":"00","size":5}]}""");
        Assert.Null(ColorizeModelPackage.TryReadVersion(dir));
    }
}

/// <summary>
/// 真的 DDColor（环境变量 SMARTPHOTO_COLORIZE_MODELS 指向上色模型包文件夹时才跑；没设时什么都不做）。
/// </summary>
public sealed class ColorizeModelTests
{
    private static string? Dir =>
        Environment.GetEnvironmentVariable("SMARTPHOTO_COLORIZE_MODELS") is { Length: > 0 } d && Directory.Exists(d) ? d : null;

    /// <summary>上半是亮的「天」、下半是暗一些的带纹理的「草地」（灰度）。</summary>
    private static BgraImage Scene()
    {
        const int W = 640, H = 480;
        var p = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int o = (y * W + x) * 4;
                byte v = y < H / 2 ? (byte)(190 - y / 8) : (byte)(90 + ((x * 7 + y * 13) % 23) + ((x / 5 + y / 3) % 2) * 10);
                p[o] = p[o + 1] = p[o + 2] = v; p[o + 3] = 255;
            }
        return new BgraImage(p, W, H);
    }

    [Fact]
    public void Package_HashesMatch()
    {
        if (Dir is not { } d) return;
        var (version, files) = ColorizeModelPackage.ReadManifest(d, verifyHashes: true);
        Assert.Equal(ColorizeModelPackage.Version, version);
        foreach (var f in ColorizeModelPackage.Files.Where(f => f.Id != "manifest"))
            Assert.Contains(files, m => m.File == f.File && m.Sha256 == f.Sha256 && m.Size == f.Size);
    }

    [Fact]
    public void DDColor_GivesColour_GpuAndCpuAgree()
    {
        if (Dir is not { } d) return;
        var img = Scene();
        ColorMap gpu, cpu;
        using (var m = DDColorModel.Load(d, preferGpu: true)) gpu = ColorizeEngine.Predict(img, m);
        using (var m = DDColorModel.Load(d, preferGpu: false)) cpu = ColorizeEngine.Predict(img, m);
        Assert.Equal(512, gpu.Size);
        int maxDiff = 0, coloured = 0;
        for (int i = 0; i < gpu.Ab.Length; i++)
        {
            maxDiff = Math.Max(maxDiff, Math.Abs(gpu.Ab[i] - cpu.Ab[i]));
            if (Math.Abs(cpu.Ab[i]) >= 5) coloured++;
        }
        Assert.InRange(maxDiff, 0, 2);
        Assert.True(coloured > gpu.Ab.Length / 10, $"上出来的颜色太少：{coloured}");

        // 合成后明暗不变
        var before = (byte[])img.Pixels.Clone();
        ColorizeEngine.Apply(img, cpu, ColorizeLook.Natural, 1);
        var orig = new BgraImage(before, img.Width, img.Height);
        for (int y = 10; y < img.Height; y += 97)
            for (int x = 10; x < img.Width; x += 101)
            {
                int o = (y * img.Width + x) * 4;
                var l0 = LabColor.FromBgr(orig.Pixels[o], orig.Pixels[o + 1], orig.Pixels[o + 2]).L;
                var l1 = LabColor.FromBgr(img.Pixels[o], img.Pixels[o + 1], img.Pixels[o + 2]).L;
                Assert.InRange(l1 - l0, -3, 3);   // 颜色超出 sRGB 时夹住，明暗会差一点
            }
    }
}
