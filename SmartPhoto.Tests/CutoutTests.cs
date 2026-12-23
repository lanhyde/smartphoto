using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;

namespace SmartPhoto.Tests;

/// <summary>抠出主体第 1 步（docs/design/subject-cutout.md 第 12 节）：不用真模型的部分。</summary>
public sealed class CutoutTests
{
    // ───── 模型包 ─────

    [Fact]
    public void Package_FilesAndManifest()
    {
        Assert.Equal(2, CutoutModelPackage.Files.Count);
        Assert.Equal(CutoutModelPackage.ManifestFile, CutoutModelPackage.Files[0].File);
        Assert.Contains(CutoutModelPackage.Files, f => f.Id == CutoutModelPackage.MattingId);
        Assert.All(CutoutModelPackage.Files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
        Assert.InRange(CutoutModelPackage.TotalBytes, 130_000_000, 140_000_000);
        var dir = Path.Combine(Path.GetTempPath(), "sp-cutout-" + Guid.NewGuid().ToString("N"));
        Assert.Null(CutoutModelPackage.TryReadVersion(dir));
        Assert.Throws<CutoutModelUnavailableException>(() => CutoutModels.Load(dir, dir));
    }

    // ───── 检测结果 ─────

    [Fact]
    public void DecodeYolox_OneCellBecomesABox()
    {
        var raw = new float[8400 * 85];
        // 步长 8 的格子 (gx 10, gy 20)：中心偏移 (0.5, 0.5)，宽高 exp(2)·8
        int b = (20 * 80 + 10) * 85;
        raw[b] = 0.5f; raw[b + 1] = 0.5f; raw[b + 2] = 2; raw[b + 3] = 2; raw[b + 4] = 0.9f;
        raw[b + 5 + CocoClasses.Dog] = 0.8f;
        raw[b + 5 + CocoClasses.Cat] = 0.5f;
        var boxes = CutoutModels.DecodeYolox(raw, 0.5f, 2000, 2000);
        var d = Assert.Single(boxes);
        Assert.Equal(CocoClasses.Dog, d.Class);
        Assert.Equal("dog", d.Label);
        Assert.Equal(0.72f, d.Score, 3);
        float w = MathF.Exp(2) * 8 / 0.5f;
        Assert.Equal(84 * 2 - w / 2, d.X, 2);
        Assert.Equal(w, d.W, 2);
    }

    [Fact]
    public void FilterBoxes_DropsBackgroundAndTinyAndCaps()
    {
        var dets = new List<ObjectBox>
        {
            new(CocoClasses.Couch, 0.9f, 0, 0, 500, 500),
            new(CocoClasses.Person, 0.8f, 0, 0, 5, 5),                 // 不到 1%
            new(CocoClasses.Person, 0.7f, 100, 100, 200, 300),
        };
        for (int i = 0; i < 40; i++) dets.Add(new(CocoClasses.Dog, 0.3f + i * 0.001f, i * 10, 0, 100, 100));
        var kept = SubjectFinder.FilterBoxes(dets, 1000, 1000);
        Assert.Equal(SubjectFinder.MaxBoxes, kept.Count);
        Assert.DoesNotContain(kept, k => k.Class == CocoClasses.Couch);
        Assert.Equal(0.7f, kept[0].Score);
    }

    [Fact]
    public void GrowBox_TenPercentClippedToImage()
    {
        var (x, y, w, h) = SubjectFinder.GrowBox(new ObjectBox(0, 1, 100, 10, 200, 100), 1000, 1000);
        Assert.Equal((80f, 0f, 240f, 120f), (x, y, w, h));
    }

    // ───── 找主体（假模型）─────

    /// <summary>假模型：「真的」透明度是一个函数；抠哪块就把那块按函数取样出来。</summary>
    private sealed class FakeModels(Func<float, float, float> truth, IReadOnlyList<ObjectBox> boxes) : ISubjectModels
    {
        public int MatteSize => 128;
        public List<(float X, float Y, float W, float H)> Calls { get; } = [];
        public IReadOnlyList<ObjectBox> Detect(BgraImage img) => boxes;

        public float[] Matte(BgraImage img, float x, float y, float w, float h)
        {
            Calls.Add((x, y, w, h));
            var m = new float[MatteSize * MatteSize];
            for (int v = 0; v < MatteSize; v++)
                for (int u = 0; u < MatteSize; u++)
                    m[v * MatteSize + u] = truth(x + (u + 0.5f) * w / MatteSize, y + (v + 0.5f) * h / MatteSize);
            return m;
        }
    }

    private static float Disk(float x, float y, float cx, float cy, float r) =>
        Math.Clamp(r - MathF.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) + 0.5f, 0, 1);

    private static BgraImage Gray(int w, int h)
    {
        var p = new byte[w * h * 4];
        for (int i = 0; i < p.Length; i += 4) { p[i] = p[i + 1] = p[i + 2] = 128; p[i + 3] = 255; }
        return new BgraImage(p, w, h);
    }

    [Fact]
    public void Finder_TieGoesToSmallerBox()
    {
        // 人抱着猫：人的框里猫也是亮的（透明度一样高），猫那块要归猫
        float Truth(float x, float y) => Math.Max(Disk(x, y, 160, 200, 100), Disk(x, y, 230, 150, 30));
        var boxes = new[] { new ObjectBox(CocoClasses.Person, 0.9f, 60, 100, 200, 200), new ObjectBox(CocoClasses.Cat, 0.8f, 200, 120, 60, 60) };
        var set = SubjectFinder.Run(new FakeModels(Truth, boxes), Gray(400, 400), perBox: true).Build();
        Assert.Equal(2, set.Subjects.Count);
        Assert.Equal(1, set.HitTest(230, 150));
        Assert.Equal(0, set.Subjects[0].AlphaAt(230, 150));
        Assert.Equal(0, set.HitTest(120, 220));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Finder_BoxesPlusSalientGapFill(bool perBox)
    {
        // 两个框住的圆（互相压一点）、一个没框住的大圆（显眼那遍补）、一个很小的圆（不到 1%，不要）
        float Truth(float x, float y) => Math.Max(Math.Max(Disk(x, y, 100, 100, 60), Disk(x, y, 200, 100, 60)),
            Math.Max(Disk(x, y, 300, 300, 50), Disk(x, y, 50, 350, 8)));
        var boxes = new[] { new ObjectBox(CocoClasses.Person, 0.9f, 40, 40, 120, 120), new ObjectBox(CocoClasses.Dog, 0.8f, 140, 40, 120, 120) };
        var models = new FakeModels(Truth, boxes);
        var f = SubjectFinder.Run(models, Gray(400, 400), perBox);
        Assert.Equal(perBox ? 3 : 1, models.Calls.Count);
        var set = f.Build();
        Assert.Equal(3, set.Subjects.Count);
        Assert.Equal(CocoClasses.Person, set.Subjects[0].Class);
        Assert.Equal(CocoClasses.Dog, set.Subjects[1].Class);
        Assert.Equal(-1, set.Subjects[2].Class);
        Assert.Equal(-1, f.BoxIndexOf(2));
        Assert.All(set.Subjects, s => Assert.Equal(perBox && s.Class >= 0, s.Refined));

        // 点到哪个是哪个；两圆重叠的地方只归一个（透明度一样时归在前面的），不会两个都有
        Assert.Equal(0, set.HitTest(100, 100));
        Assert.Equal(1, set.HitTest(200, 100));
        Assert.Equal(2, set.HitTest(300, 300));
        Assert.Equal(-1, set.HitTest(50, 350));
        Assert.Equal(-1, set.HitTest(10, 390));
        Assert.True(set.Subjects[0].AlphaAt(150, 100) == 0 || set.Subjects[1].AlphaAt(150, 100) == 0);

        // 面积接近圆的面积
        Assert.InRange(set.Subjects[2].Area, MathF.PI * 50 * 50 * 0.95, MathF.PI * 50 * 50 * 1.05);

        // 合起来
        var (r, a) = set.Combine([0, 1]);
        Assert.Equal(PixelRect.FromEdges(40, 40, 260, 160), r.Intersect(PixelRect.FromEdges(40, 40, 260, 160)));
        Assert.Equal(255, a[(100 - r.Y) * r.Width + 100 - r.X]);
        Assert.Equal(255, a[(100 - r.Y) * r.Width + 200 - r.X]);

        // CPU 上先没单独抠；点到再抠
        if (!perBox)
        {
            f.Refine(f.BoxIndexOf(0));
            Assert.Equal(2, models.Calls.Count);
            Assert.True(f.Build().Subjects[0].Refined);
            f.Refine(f.BoxIndexOf(0));
            Assert.Equal(2, models.Calls.Count);
        }
    }

    [Fact]
    public void Finder_SalientBlobMostlyCoveredIsNotNewSubject()
    {
        // 框只框住了人的头（第 0 步的情况），身体是整张那遍的：大部分没被盖住 → 补成另一个主体；
        // 而框住了整个圆时，整张那遍的同一块不重复算
        float Truth(float x, float y) => Disk(x, y, 200, 200, 80);
        var whole = SubjectFinder.Run(new FakeModels(Truth, [new ObjectBox(0, 0.9f, 110, 110, 180, 180)]), Gray(400, 400), true).Build();
        Assert.Single(whole.Subjects);
        var head = SubjectFinder.Run(new FakeModels(Truth, [new ObjectBox(0, 0.9f, 170, 110, 60, 40)]), Gray(400, 400), true).Build();
        Assert.Equal(2, head.Subjects.Count);
    }

    [Fact]
    public void Finder_NothingFound()
    {
        var set = SubjectFinder.Run(new FakeModels((_, _) => 0, []), Gray(300, 200), true).Build();
        Assert.Empty(set.Subjects);
        Assert.Equal(-1, set.HitTest(10, 10));
        Assert.True(set.Combine([0]).Bounds.IsEmpty);
    }

    [Fact]
    public void FillSmallHoles_OnlySmallEnclosedOnes()
    {
        int w = 100, h = 100;
        var a = new byte[w * h];
        for (int y = 10; y < 90; y++) for (int x = 10; x < 90; x++) a[y * w + x] = 255;
        for (int y = 30; y < 33; y++) for (int x = 30; x < 33; x++) a[y * w + x] = 0;       // 9 像素小洞：补
        for (int y = 50; y < 80; y++) for (int x = 50; x < 80; x++) a[y * w + x] = 0;       // 900 像素大洞：不补
        for (int y = 40; y < 43; y++) for (int x = 0; x < 15; x++) a[y * w + x] = 0;        // 通到外面的缺口：不补
        SubjectFinder.FillSmallHoles(a, w, h, 0.01f);
        Assert.Equal(255, a[31 * w + 31]);
        Assert.Equal(0, a[60 * w + 60]);
        Assert.Equal(0, a[41 * w + 12]);
    }

    [Fact]
    public void SubjectSet_SerializeRoundTrip()
    {
        var set = SubjectFinder.Run(new FakeModels((x, y) => Disk(x, y, 100, 80, 40), [new ObjectBox(16, 0.7f, 60, 40, 80, 80)]),
            Gray(240, 160), true).Build();
        var back = SubjectSet.Deserialize(set.Serialize())!;
        Assert.Equal((set.Width, set.Height, set.Subjects.Count), (back.Width, back.Height, back.Subjects.Count));
        var (s, b) = (set.Subjects[0], back.Subjects[0]);
        Assert.Equal((s.Class, s.Score, s.Bounds, s.Area, s.Refined), (b.Class, b.Score, b.Bounds, b.Area, b.Refined));
        Assert.Equal(s.Alpha, b.Alpha);
        Assert.Null(SubjectSet.Deserialize([1, 2, 3]));
        var bad = set.Serialize();
        bad[4] = 99;
        Assert.Null(SubjectSet.Deserialize(bad));
    }

    // ───── 修边 ─────

    [Fact]
    public void DistanceTransform_MatchesBruteForce()
    {
        int w = 37, h = 23;
        var rnd = new Random(3);
        var seed = new bool[w * h];
        for (int i = 0; i < 6; i++) seed[rnd.Next(seed.Length)] = true;
        var d = DistanceTransform.ToNearest(seed, w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float best = float.MaxValue;
                for (int i = 0; i < seed.Length; i++)
                    if (seed[i]) best = Math.Min(best, (i % w - x) * (i % w - x) + (i / w - y) * (i / w - y));
                Assert.Equal(best, d[y * w + x]);
            }
    }

    [Fact]
    public void GuidedFilter_SnapsBlurryMatteToGuideEdge()
    {
        // 导向图：左黑右白，边在 x = 50；透明度：糊的斜坡（x 40..60）。滤完应该在 50 附近陡变
        int w = 100, h = 20;
        var I = new float[w * h];
        var p = new float[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                I[y * w + x] = x >= 50 ? 1 : 0;
                p[y * w + x] = Math.Clamp((x - 46) / 8f, 0, 1);   // 放大 4 倍以后的糊边那么宽
            }
        var q = MatteRefiner.GuidedFilter(I, p, w, h, 4, 1e-4f);
        // 导向图的边上（49 → 50）跳一大步，比原来斜坡的一步（0.125）大得多
        Assert.True(q[10 * w + 50] - q[10 * w + 49] > 0.3f, $"{q[10 * w + 49]} {q[10 * w + 50]}");
        Assert.InRange(q[10 * w + 5], 0, 0.01f);
        Assert.InRange(q[10 * w + 95], 0.99f, 1);
    }

    [Fact]
    public void Upscale_MapsWorkRectToFullImage()
    {
        // 分析图 100 × 100 上 (20, 20, 40, 40) 全不透明；原图 400 × 400 → 原图 (80, 80, 160, 160) 附近
        var full = Gray(400, 400);
        var a = new byte[40 * 40];
        Array.Fill(a, (byte)255);
        var (rect, alpha) = MatteRefiner.Upscale(a, new PixelRect(20, 20, 40, 40), 100, 100, full);
        Assert.True(rect.X <= 80 && rect.Right >= 240);
        byte At(int x, int y) => alpha[(y - rect.Y) * rect.Width + x - rect.X];
        Assert.Equal(255, At(160, 160));
        Assert.Equal(255, At(85, 85));
        Assert.True(At(rect.X, rect.Y) <= 2);
        Assert.True(At(rect.X, 160) < 30);
        Assert.Equal(PixelRect.FromEdges(76, 76, 244, 244), rect);   // 半径 2，往外 4
    }

    [Fact]
    public void Decontaminate_PushesSoftEdgeTowardSubjectColor()
    {
        // 红色主体，绿色背景，边上一圈半透明像素是红绿混色：处理后应该更红
        int w = 60, h = 60;
        var p = new byte[w * h * 4];
        var alpha = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                float a = Math.Clamp((40 - x) / 10f, 0, 1);       // x < 30 全红，30..40 渐变
                alpha[y * w + x] = (byte)(a * 255);
                p[o + 2] = (byte)(255 * a); p[o + 1] = (byte)(255 * (1 - a)); p[o + 3] = 255;
            }
        var full = new BgraImage(p, w, h);
        var outp = MatteRefiner.Decontaminate(full, new PixelRect(0, 0, w, h), alpha);
        int i = (30 * w + 35) * 4;   // a = 0.5
        Assert.Equal(alpha[30 * w + 35], outp[i + 3]);
        Assert.True(outp[i + 2] > 230, $"R {outp[i + 2]}");
        Assert.True(outp[i + 1] < 80, $"G {outp[i + 1]}");
        Assert.Equal(p[(30 * w + 10) * 4 + 2], outp[(30 * w + 10) * 4 + 2]);   // 不透明的不动
    }

    // ───── 出图 ─────

    private static (PixelRect, byte[]) Square(int w, int h, int x0, int y0, int x1, int y1)
    {
        var b = new byte[w * h * 4];
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int o = (y * w + x) * 4;
                b[o] = 10; b[o + 1] = 20; b[o + 2] = 200; b[o + 3] = 255;
            }
        return (new PixelRect(0, 0, w, h), b);
    }

    [Fact]
    public void Compose_CropsWithMargin()
    {
        var (r, b) = Square(300, 200, 100, 50, 200, 150);   // 100 × 100
        var c = CutoutImage.Compose(r, b)!;
        Assert.Equal((104, 104), (c.Width, c.Height));     // 四边各 2
        Assert.Equal(0, c.AlphaAt(0, 0));
        Assert.Equal(255, c.AlphaAt(2, 2));
        Assert.Equal(200, c.Bgra[(52 * 104 + 52) * 4 + 2]);
        Assert.Null(CutoutImage.Compose(r, new byte[b.Length]));
    }

    [Fact]
    public void Compose_CapsLongSide()
    {
        var (r, b) = Square(500, 300, 0, 0, 500, 250);
        var c = CutoutImage.Compose(r, b, maxSide: 256)!;
        Assert.Equal(256, Math.Max(c.Width, c.Height));
        Assert.Equal(200, c.Bgra[(c.Height / 2 * c.Width + c.Width / 2) * 4 + 2]);
        // 透明的边缘缩小时颜色不发黑
        var edge = c.Bgra.Chunk(4).Where(px => px[3] is > 0 and < 255).ToList();
        Assert.All(edge, px => Assert.InRange(px[2], 199, 201));
    }

    [Fact]
    public void Sticker_WhiteBorderAndShadow()
    {
        var (r, b) = Square(300, 300, 50, 50, 250, 250);    // 200 × 200 → 白边 6
        var c = CutoutImage.Compose(r, b)!;
        Assert.Equal(6, CutoutImage.StickerBorder(c));
        var s = CutoutImage.Sticker(c);
        Assert.True(s.Width > c.Width && s.Height > c.Height);
        int pad = (s.Width - c.Width) / 2;
        var solid = CutoutImage.SolidBounds(s);
        // 主体的左边往外 3 像素：白色不透明
        int sx = pad + 4 - 3, sy = s.Height / 2, o = (sy * s.Width + sx) * 4;
        Assert.Equal(255, s.Bgra[o + 3]);
        Assert.True(s.Bgra[o] > 250 && s.Bgra[o + 1] > 250 && s.Bgra[o + 2] > 250);
        // 主体颜色不变
        o = (sy * s.Width + s.Width / 2) * 4;
        Assert.Equal((10, 20, 200), (s.Bgra[o], s.Bgra[o + 1], s.Bgra[o + 2]));
        // 下面有阴影（白边外面），上面没有（往下错开）
        int below = (solid.Bottom + 1) * s.Width + s.Width / 2, above = (solid.Y - 2) * s.Width + s.Width / 2;
        Assert.InRange(s.Bgra[below * 4 + 3], 1, 120);
        Assert.True(s.Bgra[below * 4 + 2] < 40);
        Assert.True(s.Bgra[above * 4 + 3] < s.Bgra[below * 4 + 3]);
        Assert.Equal(0, s.AlphaAt(0, 0));
    }

    // ───── 多边形 ─────

    [Fact]
    public void Polygon_CircleAreaMatchesPixels()
    {
        int w = 200, h = 160;
        var a = new byte[w * h];
        int count = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (Disk(x + 0.5f, y + 0.5f, 100, 80, 60) >= 0.5f) { a[y * w + x] = 255; count++; }
        var rect = new PixelRect(50, 20, w, h);
        var polys = SubjectPolygon.FromAlpha(a, rect, 400, 300);
        var poly = Assert.Single(polys);
        Assert.InRange(poly.Length / 2, 8, SubjectPolygon.MaxPoints);
        Assert.InRange(SubjectPolygon.Area(poly, 400, 300), count * 0.97, count * 1.03);
        Assert.All(poly.Where((_, i) => i % 2 == 0), x => Assert.InRange(x, 50.0 / 400, 250.0 / 400));
    }

    [Fact]
    public void Polygon_HolesFilledPiecesSeparate()
    {
        int w = 100, h = 100;
        var a = new byte[w * h];
        for (int y = 10; y < 60; y++) for (int x = 10; x < 60; x++) a[y * w + x] = 255;
        for (int y = 20; y < 50; y++) for (int x = 20; x < 50; x++) a[y * w + x] = 0;     // 洞
        for (int y = 70; y < 90; y++) for (int x = 70; x < 90; x++) a[y * w + x] = 200;   // 另一块
        a[95 * w + 5] = 255;                                                                // 碎点：不要
        var polys = SubjectPolygon.FromAlpha(a, new PixelRect(0, 0, w, h), w, h);
        Assert.Equal(2, polys.Count);
        Assert.Equal(2500, SubjectPolygon.Area(polys[0], w, h), 3);   // 洞填上
        Assert.Equal(4, polys[0].Length / 2);                          // 正方形化简成 4 个角
        Assert.Equal(400, SubjectPolygon.Area(polys[1], w, h), 3);
    }

    [Fact]
    public void Polygon_DiagonalPixelsAndBoundedPointCount()
    {
        // 斜着相连的两个像素算一块；锯齿很多的大形状化简到 2000 点以内
        var a = new byte[4 * 4];
        a[0] = a[5] = 255;
        var p = Assert.Single(SubjectPolygon.FromAlpha(a, new PixelRect(0, 0, 4, 4), 4, 4, maxPoints: 100));
        Assert.Equal(2, SubjectPolygon.Area(p, 4, 4), 3);

        int w = 1500, h = 1500;
        var big = new byte[w * h];
        var rnd = new Random(1);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double ang = Math.Atan2(y - 750, x - 750), rr = 600 + 60 * Math.Sin(ang * 40) + rnd.Next(4);
                if ((x - 750) * (x - 750) + (y - 750) * (y - 750) < rr * rr) big[y * w + x] = 255;
            }
        var polys = SubjectPolygon.FromAlpha(big, new PixelRect(0, 0, w, h), w, h);
        Assert.InRange(polys.Sum(q => q.Length / 2), 100, SubjectPolygon.MaxPoints);
    }

    [Fact]
    public void PolygonStroke_RasterizesFilledAndDilated()
    {
        var s = new RetouchStroke { Fill = true, How = RetouchStroke.HowModel, Points = [0.2, 0.2, 0.6, 0.2, 0.6, 0.6, 0.2, 0.6] }.Normalized()!;
        Assert.Equal(RetouchStroke.MinRadius, s.Radius);
        var m = RetouchMask.Rasterize(s, 100, 100, 0, 0, 1, 100, 100, extraPx: 0);
        Assert.Equal(1600, m.Count(v => v == 255));
        Assert.Equal(255, m[40 * 100 + 40]);
        Assert.Equal(0, m[10 * 100 + 10]);
        var d = RetouchMask.Rasterize(s, 100, 100, 0, 0, 1, 100, 100, extraPx: 4);
        Assert.Equal(255, d[40 * 100 + 17]);
        Assert.Equal(0, d[40 * 100 + 14]);
        Assert.Equal(PixelRect.FromEdges(16, 16, 64, 64), RetouchMask.Bounds(s, 100, 100, 4));
        // 半个画面外的多边形不出界
        var clip = RetouchMask.Rasterize(s, 100, 100, 30, 30, 1, 20, 20, extraPx: 0);
        Assert.All(clip, v => Assert.Equal(255, v));
    }

    [Fact]
    public void PolygonStroke_RecipeVersion5AndRoundTrip()
    {
        var brush = new RetouchStroke { Radius = 0.02, Points = [0.5, 0.5] };
        var old = EditRecipe.Identity with { Retouch = new RetouchSettings { Strokes = [brush] } };
        Assert.DoesNotContain("fill", EditRecipeJson.Serialize(old));
        Assert.Equal(3, EditRecipeJson.VersionOf(old));

        var poly = new RetouchStroke { Fill = true, Points = [0.1, 0.1, 0.3, 0.1, 0.2, 0.3, 0.1, 0.1] }.Normalized()!;
        Assert.Equal(6, poly.Points.Length);   // 闭合点去掉
        var r = old with { Retouch = old.Retouch.Add(poly) };
        Assert.Equal(5, EditRecipeJson.VersionOf(r));
        var json = EditRecipeJson.Serialize(r);
        var back = EditRecipeJson.Parse(json);
        Assert.Equal(r.Retouch, back.Retouch);
        Assert.True(back.Retouch.Strokes[1].Fill);
        Assert.NotEqual(brush with { Fill = true }, brush);
        Assert.Null(new RetouchStroke { Fill = true, Points = [0.1, 0.1, 0.2, 0.2] }.Normalized());
    }
}

/// <summary>抠出主体第 2 步：缓存、PNG、剪贴板格式。</summary>
public sealed class CutoutFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sp-cutout-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static SubjectSet Set(int n) => new()
    {
        Width = 50, Height = 40,
        Subjects = [.. Enumerable.Range(0, n).Select(i => new Subject
        {
            Class = i, Score = 0.5f, Bounds = new PixelRect(i, i, 10, 10), Alpha = Enumerable.Repeat((byte)200, 100).ToArray(), Area = 100,
        })],
    };

    [Fact]
    public void Cache_KeysReadWriteForget()
    {
        var cache = new CutoutCache(_dir);
        string pk = CutoutCache.PathKey(@"C:\Photos\a.jpg");
        Assert.Equal(pk, CutoutCache.PathKey(@"c:\photos\A.JPG"));
        Assert.NotEqual(pk, CutoutCache.PathKey(@"C:\Photos\b.jpg"));
        string k1 = CutoutCache.ContentKey(100, 5, "", 1, 2048), k2 = CutoutCache.ContentKey(100, 5, "{\"v\":1}", 1, 2048);
        Assert.NotEqual(k1, k2);
        Assert.NotEqual(k1, CutoutCache.ContentKey(100, 5, "", 2, 2048));
        Assert.NotEqual(k1, CutoutCache.ContentKey(100, 6, "", 1, 2048));

        Assert.Null(cache.TryRead(pk, k1));
        cache.Write(pk, k1, Set(2));
        Assert.Equal(2, cache.TryRead(pk, k1)!.Subjects.Count);
        // 编辑改了：换文件，旧的删掉
        cache.Write(pk, k2, Set(3));
        Assert.Null(cache.TryRead(pk, k1));
        Assert.Equal(3, cache.TryRead(pk, k2)!.Subjects.Count);
        var other = CutoutCache.PathKey(@"C:\Photos\b.jpg");
        cache.Write(other, k1, Set(1));
        Assert.Equal(1, cache.Forget(@"C:\PHOTOS\a.jpg"));
        Assert.Null(cache.TryRead(pk, k2));
        Assert.NotNull(cache.TryRead(other, k1));
        // 坏文件当没有，顺手删掉
        File.WriteAllBytes(cache.PathOf(pk, k1), [1, 2, 3]);
        Assert.Null(cache.TryRead(pk, k1));
        Assert.False(File.Exists(cache.PathOf(pk, k1)));
        cache.Clear();
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Cache_TrimDropsLeastRecentlyUsed()
    {
        var cache = new CutoutCache(_dir);
        var keys = Enumerable.Range(0, 5).Select(i => CutoutCache.PathKey($"p{i}")).ToList();
        for (int i = 0; i < 5; i++)
        {
            cache.Write(keys[i], "c", Set(1));
            File.SetLastWriteTimeUtc(cache.PathOf(keys[i], "c"), DateTime.UtcNow.AddHours(-10 + i));
        }
        cache.TryRead(keys[0], "c");   // 刚用过
        File.WriteAllBytes(Path.Combine(_dir, "x.bin.tmp"), [1]);
        long one = new FileInfo(cache.PathOf(keys[0], "c")).Length;
        Assert.Equal(0 + 1, cache.Trim(one * 10));   // 没超：只删临时文件
        int n = cache.Trim(one * 3);
        Assert.Equal(3, n);   // 剩 2 个（≤ 上限的 80%）
        Assert.NotNull(cache.TryRead(keys[0], "c"));
        Assert.NotNull(cache.TryRead(keys[4], "c"));
        Assert.Null(cache.TryRead(keys[1], "c"));
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }

    private static CutoutBitmap Sample()
    {
        int w = 7, h = 5;
        var b = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                b[o] = (byte)(x * 30); b[o + 1] = (byte)(y * 50); b[o + 2] = (byte)(x * y * 7); b[o + 3] = (byte)(x * 40 + y);
            }
        return new CutoutBitmap(b, w, h);
    }

    [Fact]
    public void Png_RoundTripsWithAlphaAndNoMetadata()
    {
        var c = Sample();
        var png = CutoutEncoding.Png(c);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        // 读回来：块的类型、CRC、解压、反过滤
        int pos = 8;
        var types = new List<string>();
        using var idat = new MemoryStream();
        int w = 0, h = 0;
        while (pos < png.Length)
        {
            int len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            types.Add(type);
            var data = png.AsSpan(pos + 8, len);
            uint crc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + len));
            Assert.Equal(Crc(png.AsSpan(pos + 4, len + 4)), crc);
            if (type == "IHDR")
            {
                w = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data);
                h = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                Assert.Equal(6, data[9]);
            }
            if (type == "IDAT") idat.Write(data);
            pos += 12 + len;
        }
        Assert.Equal(["IHDR", "sRGB", "IDAT", "IEND"], types);
        Assert.Equal((7, 5), (w, h));
        idat.Position = 0;
        using var z = new System.IO.Compression.ZLibStream(idat, System.IO.Compression.CompressionMode.Decompress);
        var raw = new byte[h * (w * 4 + 1)];
        z.ReadExactly(raw);
        for (int y = 0; y < h; y++)
        {
            int r0 = y * (w * 4 + 1);
            Assert.Equal(1, raw[r0]);
            for (int i = 4; i < w * 4; i++) raw[r0 + 1 + i] += raw[r0 + 1 + i - 4];
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 4, d = r0 + 1 + x * 4;
                Assert.Equal((c.Bgra[s + 2], c.Bgra[s + 1], c.Bgra[s], c.Bgra[s + 3]), (raw[d], raw[d + 1], raw[d + 2], raw[d + 3]));
            }
        }
    }

    [Fact]
    public void DibV5_HeaderAndBottomUpRows()
    {
        var c = Sample();
        var d = CutoutEncoding.DibV5(c);
        Assert.Equal(124 + 7 * 5 * 4, d.Length);
        Assert.Equal(124, BitConverter.ToInt32(d, 0));
        Assert.Equal((7, 5), (BitConverter.ToInt32(d, 4), BitConverter.ToInt32(d, 8)));
        Assert.Equal(32, BitConverter.ToInt16(d, 14));
        Assert.Equal(3, BitConverter.ToInt32(d, 16));
        Assert.Equal(0xFF000000u, BitConverter.ToUInt32(d, 52));
        // 最下面一行在最前面
        Assert.Equal(c.Bgra.AsSpan(4 * 7 * 4, 7 * 4).ToArray(), d.AsSpan(124, 7 * 4).ToArray());
        Assert.Equal(c.Bgra.AsSpan(0, 7 * 4).ToArray(), d.AsSpan(124 + 4 * 7 * 4, 7 * 4).ToArray());
    }

    [Fact]
    public void DropFiles_WideDoubleNullTerminated()
    {
        var d = CutoutEncoding.DropFiles([@"C:\t\猫.png", @"C:\t\b.png"]);
        Assert.Equal(20, BitConverter.ToInt32(d, 0));
        Assert.Equal(1, BitConverter.ToInt32(d, 16));
        Assert.Equal("C:\\t\\猫.png\0C:\\t\\b.png\0\0", System.Text.Encoding.Unicode.GetString(d, 20, d.Length - 20));
    }
}

/// <summary>
/// 真的模型（环境变量 SMARTPHOTO_CUTOUT_MODELS 指向抠图模型包文件夹时才跑；YOLOX 用仓库里的 Assets/models）。
/// </summary>
public sealed class CutoutModelTests
{
    private static string? Dir =>
        Environment.GetEnvironmentVariable("SMARTPHOTO_CUTOUT_MODELS") is { Length: > 0 } d && Directory.Exists(d) ? d : null;

    private static string FaceDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Assets", "models");
            if (File.Exists(Path.Combine(candidate, "models.json"))) return candidate;
        }
        throw new DirectoryNotFoundException("Assets/models");
    }

    /// <summary>浅色渐变背景上一个深色的圆（没有可认的东西，整张那遍应该把圆抠出来）。</summary>
    private static BgraImage Scene()
    {
        int w = 800, h = 600;
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bool inside = (x - 400) * (x - 400) + (y - 300) * (y - 300) < 150 * 150;
                p[o] = (byte)(inside ? 40 : 220 - y / 10); p[o + 1] = (byte)(inside ? 60 : 225 - x / 20); p[o + 2] = (byte)(inside ? 160 : 230);
                p[o + 3] = 255;
            }
        return new BgraImage(p, w, h);
    }

    [Fact]
    public void Package_HashesMatch()
    {
        if (Dir is not { } d) return;
        var (version, files) = CutoutModelPackage.ReadManifest(d, verifyHashes: true);
        Assert.Equal(CutoutModelPackage.Version, version);
        foreach (var f in CutoutModelPackage.Files.Where(f => f.Id != "manifest"))
            Assert.Contains(files, m => m.File == f.File && m.Sha256 == f.Sha256 && m.Size == f.Size);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Finder_CutsOutTheDisk(bool gpu)
    {
        if (Dir is not { } d) return;
        using var models = CutoutModels.Load(d, FaceDir(), preferGpu: gpu);
        var img = Scene();
        var set = SubjectFinder.Run(models, img, perBox: true).Build();
        int hit = set.HitTest(400, 300);
        Assert.True(hit >= 0);
        var s = set.Subjects[hit];
        Assert.InRange(s.Area, Math.PI * 150 * 150 * 0.85, Math.PI * 150 * 150 * 1.15);
        Assert.Equal(-1, set.HitTest(20, 20));

        var (rect, alpha) = MatteRefiner.Upscale(s.Alpha, s.Bounds, set.Width, set.Height, img);
        var c = CutoutImage.Compose(rect, MatteRefiner.Decontaminate(img, rect, alpha))!;
        Assert.InRange(c.Width, 290, 330);
        Assert.InRange(c.Height, 290, 330);
    }

    [Fact]
    public void CpuAndDirectMLAgree()
    {
        if (Dir is not { } d) return;
        using var gpu = CutoutModels.Load(d, FaceDir(), preferGpu: true);
        using var cpu = CutoutModels.Load(d, FaceDir(), preferGpu: false);
        var img = Scene();
        var a = gpu.Matte(img, 0, 0, img.Width, img.Height);
        var b = cpu.Matte(img, 0, 0, img.Width, img.Height);
        double sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        Assert.True(sum / a.Length < 0.01, $"平均差 {sum / a.Length}");
    }
}
