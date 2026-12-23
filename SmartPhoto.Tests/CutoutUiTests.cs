using SmartPhoto.Core.Cards;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Retouching;

namespace SmartPhoto.Tests;

/// <summary>抠出主体第 3 步（docs/design/subject-cutout.md 第 2、9 节）：主体模式盖的那层、贺卡贴纸。</summary>
public sealed class CutoutUiTests
{
    // ───── 主体模式盖的那层 ─────

    /// <summary>100×80 的图，一个 20×20 的方块主体在 (40, 30)。</summary>
    private static SubjectSet Square() => new()
    {
        Width = 100, Height = 80,
        Subjects = [new Subject
        {
            Class = CocoClasses.Cat, Score = 0.9f, Bounds = new PixelRect(40, 30, 20, 20),
            Alpha = Enumerable.Repeat((byte)255, 400).ToArray(), Area = 400, Refined = true,
        }],
    };

    private static (byte B, byte A) Px(byte[] px, int w, int x, int y) => (px[(y * w + x) * 4], px[(y * w + x) * 4 + 3]);

    [Fact]
    public void Overlay_DimOutsideClearInsideGlowAtEdge()
    {
        var o = new SubjectOverlay(Square(), maxSide: 1024);
        Assert.Equal((100, 80, 1), (o.Width, o.Height, o.Count));
        var px = new byte[o.Width * o.Height * 4];
        o.Render([1f], [1f], px);
        // 主体里面：不盖
        Assert.Equal(0, Px(px, o.Width, 50, 40).A);
        // 远处：盖黑色、60%
        var far = Px(px, o.Width, 5, 5);
        Assert.Equal(0, far.B);
        Assert.InRange(far.A, 150, 156);
        // 贴着边外面一像素：白光（预乘：颜色 ≤ 透明度）
        var edge = Px(px, o.Width, 39, 40);
        Assert.True(edge.B > 150, $"边上的光 {edge.B}");
        Assert.True(edge.B <= edge.A);
        // 光越远越淡
        Assert.True(Px(px, o.Width, 37, 40).B < edge.B);
    }

    [Fact]
    public void Ribbon_OnlyOnTheGlowAndMovesAlongTheOutline()
    {
        var o = new SubjectOverlay(Square(), maxSide: 1024);
        var a = new byte[o.Width * o.Height * 4];
        var b = new byte[a.Length];
        o.RenderRibbon(0, [1f], a);
        o.RenderRibbon(1.0, [1f], b);
        // 主体里面、远处：什么都不画
        Assert.Equal(0, Px(a, o.Width, 50, 40).A);
        Assert.Equal(0, Px(a, o.Width, 5, 5).A);
        // 贴着边外面：有颜色（预乘：颜色 ≤ 透明度）
        int lit = 0;
        for (int x = 40; x < 60; x++)
        {
            var (c, al) = Px(a, o.Width, x, 29);
            Assert.True(c <= al);
            if (al > 60) lit++;
        }
        Assert.True(lit > 0, "上边有彩带");
        // 过了一秒，彩带走了（同一个像素颜色或亮度变了）
        int changed = 0;
        for (int i = 0; i < a.Length; i += 4) if (a[i + 3] != b[i + 3] || a[i] != b[i]) changed++;
        Assert.True(changed > 20, $"变了的像素 {changed}");
        // 强度 0：清成透明
        o.RenderRibbon(1.0, [0f], b);
        Assert.All(Enumerable.Range(0, b.Length / 4), i => Assert.Equal(0, b[i * 4 + 3]));
        // 选了别的时，没选的不画
        Assert.Equal([1f, 0f], SubjectOverlay.RibbonLevels(2, new HashSet<int> { 0 }, hover: -1));
    }

    [Fact]
    public void Overlay_LevelsAndScaledDown()
    {
        var (light, glow) = SubjectOverlay.Levels(3, new HashSet<int>(), hover: 1);
        Assert.True(light[1] > light[0] && glow[1] > glow[0]);
        (light, glow) = SubjectOverlay.Levels(3, new HashSet<int> { 2 }, hover: 0);
        Assert.Equal(1f, light[2]);
        Assert.True(light[0] > light[1], "鼠标下面的比没选的亮");
        Assert.True(light[1] < 0.5f, "选了以后别的更暗");

        // 长边超过 maxSide 时缩小，主体的位置跟着缩
        var o = new SubjectOverlay(Square(), maxSide: 50);
        Assert.Equal((50, 40), (o.Width, o.Height));
        var px = new byte[o.Width * o.Height * 4];
        o.Render([1f], [1f], px);
        Assert.Equal(0, Px(px, o.Width, 25, 20).A);
        Assert.True(Px(px, o.Width, 2, 2).A > 100);
    }

    [Fact]
    public void ChineseNames_OnePerClass()
    {
        Assert.Equal(CocoClasses.Names.Count, CocoClasses.ChineseNames.Count);
        Assert.Equal("人", CocoClasses.ChineseName(CocoClasses.Person));
        Assert.Equal("猫", CocoClasses.ChineseName(CocoClasses.Cat));
        Assert.Equal("物体", CocoClasses.ChineseName(-1));
    }

    // ───── 贺卡贴纸 ─────

    private static CardTemplate Template() => CardTemplates.Parse("""
        { "id": "t", "orientation": "portrait",
          "photos": [ { "id": "p0", "rect": [5, 5, 25, 25] } ],
          "texts": [ { "id": "msg", "rect": [5, 40, 50, 10], "font": "Yu Gothic", "minPt": 8, "maxPt": 12, "default": { "ja": "a", "zh": "b" } } ] }
        """);

    [Fact]
    public void Sticker_DefaultIsCenteredAndProportional()
    {
        var t = Template();
        var s = CardStickers.Default(t, "s1", "img", 800, 400);
        Assert.Equal(t.WidthMm / 2, s.CenterX, 6);
        Assert.Equal(t.HeightMm / 2, s.CenterY, 6);
        Assert.Equal(Math.Min(t.WidthMm, t.HeightMm) * 0.45, s.WidthMm, 6);
        Assert.Equal(s.WidthMm / 2, s.HeightMm, 6);
        // 竖的图：长边（高）是短边的 45%
        var tall = CardStickers.Default(t, "s2", "img", 400, 800);
        Assert.Equal(Math.Min(t.WidthMm, t.HeightMm) * 0.45, tall.HeightMm, 6);
        Assert.Equal(800 / (s.WidthMm / 25.4), s.Dpi, 6);
    }

    [Fact]
    public void Sticker_ClampAndContains()
    {
        var t = Template();
        var s = CardStickers.Clamp(new CardSticker("s", "k", 100, 100, -50, 1e9, 1, 540), t);
        Assert.Equal((0.0, t.HeightMm), (s.CenterX, s.CenterY));
        Assert.Equal(CardStickers.MinWidthMm, s.WidthMm);
        Assert.Equal(180, s.RotationDeg, 6);

        // 转 90° 的 40×20 贴纸：纸上竖着 20 宽、40 高
        var r = new CardSticker("r", "k", 200, 100, 50, 70, 40, 90);
        Assert.True(CardStickers.Contains(r, 50, 70 + 19));
        Assert.False(CardStickers.Contains(r, 50 + 19, 70));
        Assert.True(CardStickers.Contains(r, 50 + 9, 70));
        var (hx, hy) = CardStickers.Handle(r);   // 右下角转 90° 以后在左下
        Assert.Equal(50 - 10, hx, 6);
        Assert.Equal(70 + 20, hy, 6);
    }

    [Fact]
    public void Sticker_DragHandleScalesAndRotates()
    {
        var t = Template();
        var s = new CardSticker("s", "k", 100, 100, 50, 70, 20, 0);
        var h = CardStickers.Handle(s);   // (60, 80)
        // 拖到离中心两倍远、转 90°：(50 - 20, 70 + 20)
        var next = CardStickers.DragHandle(s, h, (30, 90), t);
        Assert.Equal(40, next.WidthMm, 6);
        Assert.Equal(90, next.RotationDeg, 6);
        Assert.Equal((50.0, 70.0), (next.CenterX, next.CenterY));
        // 拖到中心上：不变
        Assert.Equal(s, CardStickers.DragHandle(s, h, (50, 70), t));
        Assert.Equal(30, CardStickers.Zoom(s, 1.5, t).WidthMm, 6);
    }

    [Fact]
    public void Document_StickersUndoAndTemplateChange()
    {
        var t = Template();
        var doc = new CardDocument(t, [1]);
        var s = CardStickers.Default(t, "s1", "img", 100, 100);
        doc.AddSticker(s);
        Assert.Single(doc.State.Stickers);
        Assert.True(doc.IsDirty);

        // 连着挪几下合成一步撤销
        doc.SetSticker(s with { CenterX = 10 });
        doc.SetSticker(s with { CenterX = 12 });
        doc.EndCoalescing();
        Assert.Equal(12, doc.Sticker("s1")!.CenterX);
        doc.Undo();
        Assert.Equal(s.CenterX, doc.Sticker("s1")!.CenterX);

        doc.AddSticker(CardStickers.Default(t, "s2", "img2", 100, 100));
        doc.BringToFront("s1");
        Assert.Equal("s1", doc.State.Stickers[^1].Id);
        doc.RemoveSticker("s1");
        Assert.Null(doc.Sticker("s1"));
        doc.Undo();
        Assert.NotNull(doc.Sticker("s1"));

        // 换成横的模板：贴纸留着，中心限在新的纸上
        doc.SetSticker(doc.Sticker("s1")! with { CenterY = t.HeightMm });
        var wide = CardTemplates.Parse("""
            { "id": "w", "orientation": "landscape", "photos": [ { "id": "p0", "rect": [5, 5, 25, 25] } ], "texts": [] }
            """);
        doc.SetTemplate(wide);
        Assert.Equal(2, doc.State.Stickers.Count);
        Assert.All(doc.State.Stickers, x => Assert.InRange(x.CenterY, 0, wide.HeightMm));
    }
}
