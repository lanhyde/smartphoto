using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>去污点 / 去路人第 1 步（docs/design/retouch.md）：配方、遮罩、分块、自带补法、补一笔、补丁、缓存。</summary>
public sealed class RetouchTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private static RetouchStroke Stroke(double r, string how, params double[] pts) => new() { Radius = r, How = how, Points = pts };

    private static BgraImage Solid(int w, int h, byte b, byte g, byte r)
    {
        var p = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { p[i * 4] = b; p[i * 4 + 1] = g; p[i * 4 + 2] = r; p[i * 4 + 3] = 255; }
        return new BgraImage(p, w, h);
    }

    private static byte[] Px(BgraImage img, int x, int y) => img.Pixels.AsSpan((y * img.Width + x) * 4, 4).ToArray();

    // ---------------- 配方 ----------------

    [Fact]
    public void Recipe_WithoutRetouch_KeepsOldVersionAndJson()
    {
        var r = new EditRecipe { Adjust = new Adjustments { Exposure = 0.3 } }.Normalized();
        var json = EditRecipeJson.Serialize(r);
        Assert.Equal(1, EditRecipeJson.VersionOf(r));
        Assert.DoesNotContain("retouch", json);
        Assert.Equal("""{"v":1,"adjust":{"exposure":0.3}}""", json);
    }

    [Fact]
    public void Recipe_WithRetouch_WritesVersion3AndRoundTrips()
    {
        var r = new EditRecipe
        {
            Filter = new FilterSettings { Name = "lut:0123456789ab" },
            Retouch = new RetouchSettings { Strokes = [Stroke(0.03, "model", 0.1, 0.2, 0.15, 0.25), Stroke(0.01, "classic", 0.5, 0.5)] },
        }.Normalized();
        Assert.False(r.IsIdentity);
        Assert.Equal(3, EditRecipeJson.VersionOf(r));
        var json = EditRecipeJson.Serialize(r);
        Assert.Contains("\"v\":3", json);
        Assert.Contains("\"retouch\":[{\"r\":0.03,\"pts\":[0.1,0.2,0.15,0.25],\"how\":\"model\"}", json);
        var back = EditRecipeJson.Parse(json);
        Assert.Equal(r, back);
        Assert.Equal(EditRecipeJson.Hash(json), EditRecipeJson.Hash(EditRecipeJson.Serialize(back)));
    }

    [Fact]
    public void Recipe_NewerVersionStillRejected()
    {
        Assert.Throws<NotSupportedException>(() => EditRecipeJson.Parse("""{"v":9}"""));
        Assert.True(EditRecipeJson.Parse("""{"v":3,"retouch":[{"r":0.02,"pts":[0.5,0.5],"how":"model"}]}""").Retouch.Strokes.Single().IsModel);
    }

    [Fact]
    public void Recipe_EqualityComparesStrokeContents()
    {
        var a = new EditRecipe { Retouch = new RetouchSettings { Strokes = [Stroke(0.02, "model", 0.1, 0.1)] } };
        var b = new EditRecipe { Retouch = new RetouchSettings { Strokes = [Stroke(0.02, "model", 0.1, 0.1)] } };
        var c = new EditRecipe { Retouch = new RetouchSettings { Strokes = [Stroke(0.02, "model", 0.1, 0.2)] } };
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.Equal(a.Retouch.Add(Stroke(0.01, "classic", 0.3, 0.3)), b.Retouch.Add(Stroke(0.01, "classic", 0.3, 0.3)));
    }

    [Fact]
    public void Recipe_PasteKeepsOwnRetouch()
    {
        var own = new EditRecipe { Retouch = new RetouchSettings { Strokes = [Stroke(0.02, "classic", 0.1, 0.1)] } };
        var source = new EditRecipe
        {
            Adjust = new Adjustments { Contrast = 0.5 },
            Retouch = new RetouchSettings { Strokes = [Stroke(0.05, "model", 0.9, 0.9)] },
        };
        var pasted = own.WithLookOf(source);
        Assert.Equal(own.Retouch, pasted.Retouch);
        Assert.Equal(0.5, pasted.Adjust.Contrast);
    }

    [Fact]
    public void Stroke_Normalized()
    {
        var s = Stroke(0.5, "weird", -0.2, 0.123456, 0.3, 0.3, 0.3, 0.3, 1.7, 0.5)!.Normalized()!;
        Assert.Equal(RetouchStroke.MaxRadius, s.Radius);
        Assert.Equal("classic", s.How);
        Assert.Equal([0, 0.1235, 0.3, 0.3, 1, 0.5], s.Points);
        Assert.Null(Stroke(0.02, "model").Normalized());
        Assert.Equal(RetouchStroke.MinRadius, Stroke(0, "model", 0.5, 0.5).Normalized()!.Radius);

        var many = Enumerable.Range(0, 5000).SelectMany(i => new[] { i / 5000.0, 0.5 }).ToArray();
        var d = Stroke(0.02, "model", many).Normalized()!;
        Assert.Equal(RetouchStroke.MaxPoints, d.PointCount);
        Assert.Equal(0, d.Points[0]);
        Assert.Equal(Math.Round(4999 / 5000.0, 4), d.Points[^2]);

        var settings = new RetouchSettings { Strokes = [Stroke(0.02, "model"), Stroke(0.02, "model", 0.5, 0.5)] }.Normalized();
        Assert.Single(settings.Strokes);
        Assert.True(new RetouchSettings { Strokes = [Stroke(0.02, "model")] }.Normalized().IsIdentity);
    }

    // ---------------- 遮罩 ----------------

    [Fact]
    public void Mask_SinglePointIsADisc()
    {
        // 200×100，半径 0.05 × 200 = 10 像素
        var s = Stroke(0.05, "classic", 0.5, 0.5);
        var m = RetouchMask.Rasterize(s, 200, 100, 0, 0, 1, 200, 100, 0);
        int n = m.Count(v => v == 255);
        Assert.InRange(n, Math.PI * 100 * 0.9, Math.PI * 100 * 1.1);
        Assert.Equal(255, m[50 * 200 + 100]);
        Assert.Equal(0, m[50 * 200 + 112]);
        Assert.Equal(new PixelRect(90, 40, 20, 20), RetouchMask.Bounds(s, 200, 100));
    }

    [Fact]
    public void Mask_SegmentExtraFeatherAndClip()
    {
        var s = Stroke(0.01, "model", 0.1, 0.5, 0.9, 0.5);   // 100×100：(10,50) 到 (90,50)，半径 1 像素
        var m = RetouchMask.Rasterize(s, 100, 100, 0, 0, 1, 100, 100, 3);
        Assert.Equal(255, m[50 * 100 + 50]);
        Assert.Equal(255, m[53 * 100 + 50]);   // 半径 1 + 外扩 3
        Assert.Equal(0, m[55 * 100 + 50]);
        var f = RetouchMask.Rasterize(s, 100, 100, 0, 0, 1, 100, 100, 3, featherPx: 4);
        Assert.InRange(f[54 * 100 + 50], 1, 254);   // 边上渐变
        var c = RetouchMask.Rasterize(s, 100, 100, 0, 0, 1, 100, 100, 3, clip: new PixelRect(0, 0, 50, 100));
        Assert.Equal(255, c[50 * 100 + 40]);
        Assert.Equal(0, c[50 * 100 + 60]);
        // 缩放和原点：同一笔画到 50×50（scale 0.5）上，中心在 (25,25)
        var half = RetouchMask.Rasterize(s, 100, 100, 0, 0, 0.5, 50, 50, 0);
        Assert.Equal(255, half[25 * 50 + 25]);
        Assert.Equal(new PixelRect(0, 44, 100, 12), RetouchMask.Bounds(Stroke(0.05, "model", 0.0, 0.5, 1.0, 0.5), 100, 100, 1));
    }

    [Fact]
    public void Mask_IsLargeBoundary()
    {
        Assert.False(RetouchMask.IsLarge(Stroke(0.01, "classic", 0.5, 0.5), 4000, 3000));   // 80 像素
        Assert.True(RetouchMask.IsLarge(Stroke(0.03, "classic", 0.5, 0.5), 4000, 3000));    // 240 像素
        Assert.True(RetouchMask.IsLarge(Stroke(0.03, "classic", 0.5, 0.5), 1000, 800));     // 60 像素，但超过 4%
    }

    // ---------------- 分块 ----------------

    [Fact]
    public void Planner_SmallStrokeGetsOne512SquareMovedInside()
    {
        var blocks = RetouchPlanner.Plan(new PixelRect(10, 10, 40, 40), 4000, 3000);
        var b = Assert.Single(blocks);
        Assert.Equal(new PixelRect(0, 0, 512, 512), b.Square);
        Assert.Equal(new PixelRect(10, 10, 40, 40), b.Part);
        var mid = Assert.Single(RetouchPlanner.Plan(new PixelRect(1980, 1480, 40, 40), 4000, 3000)).Square;
        Assert.Equal(new PixelRect(1744, 1244, 512, 512), mid);
    }

    [Fact]
    public void Planner_LargeStrokeUses14Context()
    {
        var b = Assert.Single(RetouchPlanner.Plan(new PixelRect(1000, 1000, 1000, 600), 6000, 4000));
        Assert.Equal(1400, b.Square.Width);
        Assert.Equal(new PixelRect(800, 600, 1400, 1400), b.Square);
    }

    [Fact]
    public void Planner_LongStrokeIsSplit()
    {
        // 横穿整张：4032×3024，外接矩形 4032×200，每块 ≤ 3024 / 1.4
        var bounds = new PixelRect(0, 1400, 4032, 200);
        var blocks = RetouchPlanner.Plan(bounds, 4032, 3024);
        Assert.Equal(2, blocks.Count);
        foreach (var b in blocks)
        {
            Assert.True(b.Square.Width <= 3024);
            Assert.Equal(b.Square, b.Square.Intersect(new PixelRect(0, 0, 4032, 3024)));
            Assert.Equal(b.Part, b.Part.Intersect(b.Square));
        }
        Assert.Equal(0, blocks[0].Part.X);
        Assert.Equal(4032, blocks[^1].Part.Right);
        Assert.True(blocks[1].Part.X < blocks[0].Part.Right);   // 重叠
    }

    [Fact]
    public void Planner_SmallImageUsesShortSide()
    {
        var b = Assert.Single(RetouchPlanner.Plan(new PixelRect(100, 100, 50, 50), 400, 300));
        Assert.Equal(300, b.Square.Width);
        Assert.Empty(RetouchPlanner.Plan(default, 400, 300));
    }

    // ---------------- 自带补法 ----------------

    [Fact]
    public void Classic_FillsHoleInSolidColor()
    {
        var img = Solid(60, 60, 30, 120, 200);
        for (int y = 20; y < 40; y++)
            for (int x = 20; x < 40; x++) { int o = (y * 60 + x) * 4; img.Pixels[o] = 0; img.Pixels[o + 1] = 0; img.Pixels[o + 2] = 0; }
        var hole = new byte[60 * 60];
        for (int y = 20; y < 40; y++) for (int x = 20; x < 40; x++) hole[y * 60 + x] = 255;
        ClassicInpaint.Fill(img, new PixelRect(0, 0, 60, 60), hole, 1);
        Assert.Equal(new byte[] { 30, 120, 200, 255 }, Px(img, 30, 30));
        Assert.Equal(new byte[] { 30, 120, 200, 255 }, Px(img, 20, 39));
    }

    [Fact]
    public void Classic_GradientIsContinuedAndOutsideUntouched()
    {
        var p = new byte[80 * 40 * 4];
        for (int y = 0; y < 40; y++) for (int x = 0; x < 80; x++) { int o = (y * 80 + x) * 4; p[o] = p[o + 1] = p[o + 2] = (byte)(x * 3); p[o + 3] = 255; }
        var img = new BgraImage(p, 80, 40);
        var before = (byte[])p.Clone();
        var hole = new byte[80 * 40];
        for (int y = 15; y < 25; y++) for (int x = 35; x < 45; x++) hole[y * 80 + x] = 255;
        ClassicInpaint.Fill(img, new PixelRect(0, 0, 80, 40), hole, 7);
        for (int y = 15; y < 25; y++)
            for (int x = 35; x < 45; x++)
                Assert.InRange(img.Pixels[(y * 80 + x) * 4], x * 3 - 12, x * 3 + 12);
        for (int i = 0; i < 80 * 40; i++)
            if (hole[i] == 0) Assert.Equal(before[i * 4], img.Pixels[i * 4]);
        // 同样的输入和 seed，同样的结果
        var again = new BgraImage(before, 80, 40);
        ClassicInpaint.Fill(again, new PixelRect(0, 0, 80, 40), hole, 7);
        Assert.Equal(img.Pixels, again.Pixels);
    }

    [Fact]
    public void Engine_ClassicPatchCoversStroke()
    {
        var img = Solid(100, 100, 50, 60, 70);
        int o = (50 * 100 + 50) * 4;
        img.Pixels[o] = img.Pixels[o + 1] = img.Pixels[o + 2] = 255;   // 一个白点
        var patch = RetouchEngine.Classic(img, Stroke(0.02, "classic", 0.5, 0.5));
        Assert.True(patch.Rect.Width is > 4 and < 12);
        Assert.Equal(255, Px(img, 50, 50)[0]);   // 输入不动
        patch.ApplyTo(img);
        Assert.Equal(new byte[] { 50, 60, 70, 255 }, Px(img, 50, 50));
    }

    // ---------------- 模型那一边（假模型） ----------------

    private sealed class FakeModel(byte r, byte g, byte b) : IInpaintModel
    {
        public int Size => 512;
        public List<byte[]> Masks { get; } = [];
        public byte[] Inpaint(byte[] rgb, byte[] mask)
        {
            Masks.Add(mask);
            var o = (byte[])rgb.Clone();
            for (int i = 0; i < 512 * 512; i++)
                if (mask[i] != 0) { o[i * 3] = r; o[i * 3 + 1] = g; o[i * 3 + 2] = b; }
            return o;
        }
    }

    private sealed class ThrowingModel : IInpaintModel
    {
        public int Size => 512;
        public byte[] Inpaint(byte[] rgb, byte[] mask) => throw new InvalidOperationException("不该调用模型");
    }

    [Fact]
    public void Engine_ModelPatchReplacesOnlyStroke()
    {
        var img = Solid(2000, 1000, 10, 10, 10);
        var model = new FakeModel(200, 100, 50);
        var s = Stroke(0.01, "model", 0.5, 0.5);   // 半径 20 像素，在 (1000, 500)
        var patch = RetouchEngine.Model(img, s, model);
        var mask = Assert.Single(model.Masks);
        Assert.Equal(255, mask[256 * 512 + 256]);   // 512 块正好在中间
        Assert.Equal(0, mask[0]);
        patch.ApplyTo(img);
        Assert.Equal(new byte[] { 50, 100, 200, 255 }, Px(img, 1000, 500));
        Assert.Equal(new byte[] { 50, 100, 200, 255 }, Px(img, 1018, 500));
        Assert.Equal(new byte[] { 10, 10, 10, 255 }, Px(img, 1040, 500));
        Assert.Equal(new byte[] { 10, 10, 10, 255 }, Px(img, 100, 100));
    }

    [Fact]
    public void Engine_BigStrokeEdgeIsRoundNotClipped()
    {
        // 半径 400 像素：块边长 > 512，外扩 + 渐变超出外接矩形（多 8 像素）也不能被裁成直边
        var img = Solid(4000, 3000, 0, 0, 0);
        var patch = RetouchEngine.Model(img, Stroke(0.1, "model", 0.5, 0.5), new FakeModel(255, 255, 255));
        Assert.True(patch.Rect.Width > 2 * 408, $"宽 {patch.Rect.Width}");
        patch.ApplyTo(img);
        // 细化只换高频，边上几个像素会跟着软一点（假模型在纯黑上补纯白，边最硬），往里一点还是白的
        Assert.True(Px(img, 2000 + 390, 1500)[0] > 200, $"{Px(img, 2000 + 390, 1500)[0]}");
        Assert.True(Px(img, 2000 + 290, 1500 + 290)[0] < 10);   // 对角上在圆外：是圆不是方
    }

    [Fact]
    public void Engine_LongStrokeRunsSeveralBlocks()
    {
        var img = Solid(1200, 600, 0, 0, 0);
        var model = new FakeModel(255, 255, 255);
        var patch = RetouchEngine.Model(img, Stroke(0.01, "model", 0.0, 0.5, 1.0, 0.5), model);
        Assert.Equal(3, model.Masks.Count);
        patch.ApplyTo(img);
        foreach (int x in new[] { 5, 300, 600, 900, 1195 }) Assert.Equal(255, Px(img, x, 300)[0]);
        Assert.Equal(0, Px(img, 600, 100)[0]);
    }

    // ---------------- 补完再细化 ----------------

    /// <summary>到处是细的随机纹理（灰度 128 ± 40），中间一块洞填成平的 128（像模型放大后那样软）。</summary>
    private static (BgraImage Img, byte[] Hole) Textured(int w, int h, PixelRect holeRect)
    {
        var rng = new Random(7);
        var px = new byte[w * h * 4];
        var hole = new byte[w * h];
        for (int i = 0; i < w * h; i++)
        {
            byte v = (byte)(88 + rng.Next(81));
            px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = v; px[i * 4 + 3] = 255;
            int x = i % w, y = i / w;
            if (x >= holeRect.X && x < holeRect.Right && y >= holeRect.Y && y < holeRect.Bottom) { hole[i] = 255; px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = 128; }
        }
        return (new BgraImage(px, w, h), hole);
    }

    private static (double Mean, double Std) Stats(BgraImage img, byte[] hole)
    {
        double s = 0, s2 = 0; int n = 0;
        for (int i = 0; i < hole.Length; i++)
        {
            if (hole[i] == 0) continue;
            double v = img.Pixels[i * 4 + 1]; s += v; s2 += v * v; n++;
        }
        double m = s / n;
        return (m, Math.Sqrt(s2 / n - m * m));
    }

    [Fact]
    public void Refiner_AddsTextureKeepsColorAndOutside()
    {
        var (img, hole) = Textured(600, 600, new PixelRect(200, 200, 200, 200));
        var before = (byte[])img.Pixels.Clone();
        RetouchRefiner.Refine(img, hole, 3, 1);
        var (mean, std) = Stats(img, hole);
        Assert.True(std > 15, $"洞里还是平的：std {std:0.0}");     // 周围是 ±40 的均匀分布，std ≈ 23
        Assert.InRange(mean, 120, 136);                              // 低频还是模型的
        for (int i = 0; i < hole.Length; i++)
            if (hole[i] == 0) Assert.Equal(before[i * 4], img.Pixels[i * 4]);
    }

    [Fact]
    public void Refiner_SmallUpscaleDoesNothingAndRunsAreEqual()
    {
        var (img, hole) = Textured(300, 300, new PixelRect(100, 100, 100, 100));
        var before = (byte[])img.Pixels.Clone();
        RetouchRefiner.Refine(img, hole, RetouchRefiner.MinUpscale, 1);
        Assert.Equal(before, img.Pixels);

        var a = new BgraImage((byte[])before.Clone(), 300, 300);
        var b = new BgraImage((byte[])before.Clone(), 300, 300);
        RetouchRefiner.Refine(a, hole, 2.5, 5);
        RetouchRefiner.Refine(b, hole, 2.5, 5);
        Assert.Equal(a.Pixels, b.Pixels);
        Assert.NotEqual(before, a.Pixels);
    }

    [Fact]
    public void Refiner_Cancels()
    {
        var (img, hole) = Textured(300, 300, new PixelRect(100, 100, 100, 100));
        Assert.Throws<OperationCanceledException>(() => RetouchRefiner.Refine(img, hole, 2.5, 5, new CancellationToken(true)));
    }

    // ---------------- 补丁、缓存 ----------------

    [Fact]
    public void Patch_WriteReadAndScaledApply()
    {
        var bgra = new byte[10 * 10 * 4];
        for (int i = 0; i < 100; i++) { bgra[i * 4] = 9; bgra[i * 4 + 1] = 8; bgra[i * 4 + 2] = 7; bgra[i * 4 + 3] = 255; }
        var patch = new RetouchPatch(100, 100, new PixelRect(40, 40, 10, 10), bgra);
        var ms = new MemoryStream();
        patch.Write(ms);
        ms.Position = 0;
        var back = RetouchPatch.Read(ms)!;
        Assert.Equal(patch.Rect, back.Rect);
        Assert.Equal(patch.Bgra, back.Bgra);
        Assert.Null(RetouchPatch.Read(new MemoryStream([1, 2, 3])));

        var half = Solid(50, 50, 0, 0, 0);
        back.ApplyTo(half);
        Assert.Equal(new byte[] { 9, 8, 7, 255 }, Px(half, 22, 22));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Px(half, 10, 10));
    }

    [Fact]
    public void Renderer_CachesPatchesAndKeysFollowEarlierStrokes()
    {
        var cache = new RetouchCache(_dir.File("retouch"));
        var renderer = new RetouchRenderer(cache);
        var src = RetouchCache.SourceKey(@"E:\Photos\a.jpg", 1234, 5678);
        var rt = new RetouchSettings { Strokes = [Stroke(0.02, "model", 0.3, 0.3), Stroke(0.02, "model", 0.7, 0.7)] };

        var work = Solid(800, 600, 0, 0, 0);
        var r1 = renderer.Render(work, rt, src, new FakeModel(255, 0, 0));
        Assert.True(r1.Complete);
        Assert.False(r1.ModelStrokesWithoutModel);
        Assert.Equal(2, Directory.GetFiles(cache.Directory).Length);
        Assert.Equal(0, Px(work, 560, 420)[0]);
        Assert.Equal(255, Px(work, 560, 420)[2]);

        // 第二次全用缓存，不调模型
        var again = Solid(800, 600, 0, 0, 0);
        renderer.Render(again, rt, src, new ThrowingModel());
        Assert.Equal(work.Pixels, again.Pixels);

        // 缩略图：只用缓存，贴到 200×150 上
        var thumb = Solid(200, 150, 0, 0, 0);
        var c = renderer.ApplyCached(thumb, rt, src, 800, 600, modelAvailable: true);
        Assert.True(c.Complete);
        Assert.Equal(255, Px(thumb, 140, 105)[2]);

        // 第一笔变了：两笔都没缓存
        var changed = new RetouchSettings { Strokes = [Stroke(0.03, "model", 0.3, 0.3), rt.Strokes[1]] };
        Assert.Equal(0, renderer.ApplyCached(Solid(200, 150, 0, 0, 0), changed, src, 800, 600, true).Applied);
        // 没有模型时实际用自带的补，键也不一样
        var noModel = renderer.ApplyCached(Solid(200, 150, 0, 0, 0), rt, src, 800, 600, modelAvailable: false);
        Assert.Equal(0, noModel.Applied);
        Assert.True(noModel.ModelStrokesWithoutModel);

        Assert.Equal(2, cache.DeleteSource(src));
        Assert.Empty(Directory.GetFiles(cache.Directory));
    }

    [Fact]
    public void Renderer_ModelStrokeWithoutModelUsesClassic()
    {
        var renderer = new RetouchRenderer(null);
        var work = Solid(300, 300, 40, 40, 40);
        int o = (150 * 300 + 150) * 4;
        work.Pixels[o] = work.Pixels[o + 1] = work.Pixels[o + 2] = 250;
        var r = renderer.Render(work, new RetouchSettings { Strokes = [Stroke(0.02, "model", 0.5, 0.5)] }, "k", model: null);
        Assert.True(r.ModelStrokesWithoutModel);
        Assert.Equal(40, Px(work, 150, 150)[0]);
    }

    [Fact]
    public void Cache_CleanupRemovesOldFiles()
    {
        var cache = new RetouchCache(_dir.File("retouch"));
        var patch = new RetouchPatch(10, 10, new PixelRect(0, 0, 1, 1), [1, 2, 3, 255]);
        cache.Save("aaaa", "1111", patch);
        cache.Save("aaaa", "2222", patch);
        var old = Path.Combine(cache.Directory, "aaaa-1111.rtp");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-100));
        File.WriteAllText(Path.Combine(cache.Directory, "x.rtp.abc.tmp"), "");
        File.SetLastWriteTimeUtc(Path.Combine(cache.Directory, "x.rtp.abc.tmp"), DateTime.UtcNow.AddDays(-1));
        Assert.Equal(2, cache.Cleanup(TimeSpan.FromDays(90), DateTime.UtcNow));
        Assert.NotNull(cache.TryLoad("aaaa", "2222"));
        Assert.Null(cache.TryLoad("aaaa", "1111"));
        Assert.Equal((5000, 10000), RetouchRenderer.WorkSize(5000, 10000));
        var (w, h) = RetouchRenderer.WorkSize(20000, 10000);
        Assert.True((long)w * h <= RetouchRenderer.MaxWorkPixels * 1.001);
    }

    // ---------------- 模型包 ----------------

    [Fact]
    public void ModelPackage_FilesAndManifest()
    {
        Assert.Equal(2, RetouchModelPackage.Files.Count);
        Assert.Contains(RetouchModelPackage.Files, f => f.Id == RetouchModelPackage.InpaintId && f.File == "lama.onnx");
        Assert.InRange(RetouchModelPackage.TotalBytes, 200_000_000, 220_000_000);
        Assert.Null(RetouchModelPackage.TryReadVersion(_dir.File("none")));

        var dir = _dir.File("pkg");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "lama.onnx"), new byte[5]);
        File.WriteAllText(Path.Combine(dir, RetouchModelPackage.ManifestFile),
            """{"version":1,"files":[{"id":"inpaint","file":"lama.onnx","sha256":"00","size":5}]}""");
        Assert.Equal(1, RetouchModelPackage.TryReadVersion(dir));
        Assert.Throws<RetouchModelUnavailableException>(() => RetouchModelPackage.ReadManifest(dir, verifyHashes: true));
        File.WriteAllText(Path.Combine(dir, RetouchModelPackage.ManifestFile),
            """{"version":1,"files":[{"id":"other","file":"lama.onnx","sha256":"00","size":5}]}""");
        Assert.Null(RetouchModelPackage.TryReadVersion(dir));
    }
}

/// <summary>
/// 真的 LaMa（环境变量 SMARTPHOTO_RETOUCH_MODELS 指向修补模型包文件夹时才跑；没设时什么都不做）。
/// </summary>
public sealed class RetouchModelTests
{
    private static string? Dir =>
        Environment.GetEnvironmentVariable("SMARTPHOTO_RETOUCH_MODELS") is { Length: > 0 } d && Directory.Exists(d) ? d : null;

    /// <summary>灰底上一个黑方块，涂掉方块：补完应该接近灰色，没涂的地方不动。</summary>
    private static (BgraImage Img, RetouchStroke Stroke) Scene()
    {
        var p = new byte[800 * 600 * 4];
        for (int y = 0; y < 600; y++)
            for (int x = 0; x < 800; x++)
            {
                int o = (y * 800 + x) * 4;
                byte v = (byte)(x >= 380 && x < 420 && y >= 280 && y < 320 ? 0 : 128 + (x + y) % 7);
                p[o] = p[o + 1] = p[o + 2] = v; p[o + 3] = 255;
            }
        return (new BgraImage(p, 800, 600), new RetouchStroke { Radius = 0.035, How = "model", Points = [0.5, 0.5] });
    }

    [Fact]
    public void Package_HashesMatch()
    {
        if (Dir is not { } d) return;
        var (version, files) = RetouchModelPackage.ReadManifest(d, verifyHashes: true);
        Assert.Equal(RetouchModelPackage.Version, version);
        foreach (var f in RetouchModelPackage.Files.Where(f => f.Id != "manifest"))
            Assert.Contains(files, m => m.File == f.File && m.Sha256 == f.Sha256 && m.Size == f.Size);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lama_FillsTheBlackSquare(bool gpu)
    {
        if (Dir is not { } d) return;
        using var model = LamaInpaintModel.Load(d, preferGpu: gpu);
        var (img, s) = Scene();
        var before = (byte[])img.Pixels.Clone();
        var patch = RetouchEngine.Model(img, s, model);
        patch.ApplyTo(img);
        for (int y = 285; y < 315; y += 5)
            for (int x = 385; x < 415; x += 5)
                Assert.InRange(img.Pixels[(y * 800 + x) * 4], 110, 150);
        Assert.Equal(before[(100 * 800 + 100) * 4], img.Pixels[(100 * 800 + 100) * 4]);
    }

    [Fact]
    public void Lama_CpuAndDirectMLAgree()
    {
        if (Dir is not { } d) return;
        using var gpu = LamaInpaintModel.Load(d, preferGpu: true);
        using var cpu = LamaInpaintModel.Load(d, preferGpu: false);
        var (img, s) = Scene();
        var a = RetouchEngine.Model(img, s, gpu);
        var b = RetouchEngine.Model(img, s, cpu);
        Assert.Equal(a.Rect, b.Rect);
        int max = 0;
        for (int i = 0; i < a.Bgra.Length; i++) max = Math.Max(max, Math.Abs(a.Bgra[i] - b.Bgra[i]));
        Assert.True(max <= 3, $"最大差 {max}");
    }
}
