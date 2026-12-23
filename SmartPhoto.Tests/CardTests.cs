using SmartPhoto.Core.Cards;

namespace SmartPhoto.Tests;

/// <summary>贺卡（docs/design/greeting-cards.md）：模板 JSON、排版换算、照片裁切、文字缩字号、贺卡状态和撤销。</summary>
public sealed class CardTests
{
    private const string Sample = """
    {
      // 注释和最后多一个逗号都可以
      "id": "newyear-wa",
      "name": { "ja": "年賀状・和風", "zh": "贺年卡 · 和风" },
      "category": "newyear",
      "orientation": "portrait",
      "background": { "color": "#FCF9F2" },
      "decorations": [
        { "kind": "pattern", "rect": [0, 110, 100, 38], "pattern": "seigaiha", "color": "#DEE8F0", "scaleMm": 6 },
        { "kind": "line", "rect": [8, 106, 84, 0], "color": "#C81E28", "strokeMm": 0.6 },
        { "kind": "seal", "rect": [80, 8, 12, 12], "color": "#C81E28", "text": "未", "font": "Yu Mincho" },
      ],
      "photos": [ { "id": "main", "rect": [8, 8, 84, 62], "cornerMm": 1.5, "borderMm": 1 } ],
      "texts": [
        { "id": "greeting", "label": { "ja": "賀詞", "zh": "贺词" }, "rect": [70, 72, 22, 32], "font": "Yu Mincho",
          "minPt": 18, "maxPt": 30, "vertical": true, "color": "#1E1E1E", "default": { "ja": "謹賀新年", "zh": "恭贺新禧" } },
        { "id": "signature", "label": { "ja": "差出人", "zh": "署名" }, "rect": [8, 96, 60, 8], "font": "Yu Gothic",
          "minPt": 8, "maxPt": 11, "align": "end", "default": { "ja": "山田 太郎", "zh": "" } },
      ],
    }
    """;

    private static CardTemplate Template(string id = "t", int frames = 1, bool landscape = false, params string[] textIds)
    {
        var photos = Enumerable.Range(0, frames).Select(i => $"{{ \"id\": \"p{i}\", \"rect\": [{5 + i * 30}, 5, 25, 25] }}");
        var texts = (textIds.Length == 0 ? ["msg"] : textIds).Select(t =>
            $"{{ \"id\": \"{t}\", \"rect\": [5, 40, 50, 10], \"font\": \"Yu Gothic\", \"minPt\": 8, \"maxPt\": 12, \"default\": {{ \"ja\": \"{t}-ja\", \"zh\": \"{t}-zh\" }} }}");
        return CardTemplates.Parse($$"""
            { "id": "{{id}}", "orientation": "{{(landscape ? "landscape" : "portrait")}}",
              "photos": [ {{string.Join(",", photos)}} ], "texts": [ {{string.Join(",", texts)}} ] }
            """);
    }

    // ---------------- 模板 ----------------

    [Fact]
    public void Parse_Sample()
    {
        var t = CardTemplates.Parse(Sample);
        Assert.Equal("newyear-wa", t.Id);
        Assert.Equal("贺年卡 · 和风", t.Name.Pick(CardLanguage.Zh));
        Assert.False(t.Landscape);
        Assert.Equal((100.0, 148.0), (t.WidthMm, t.HeightMm));
        Assert.Equal(0xFFFCF9F2u, t.Background.Color);
        Assert.Null(t.Background.Color2);
        Assert.Equal([CardDecorationKind.Pattern, CardDecorationKind.Line, CardDecorationKind.Seal], t.Decorations.Select(d => d.Kind));
        Assert.Equal(CardPatternKind.Seigaiha, t.Decorations[0].Pattern);
        var main = Assert.Single(t.Photos);
        Assert.Equal(new CardRect(8, 8, 84, 62), main.Rect);
        Assert.Equal(0xFFFFFFFFu, main.BorderColor);   // 白边默认白色
        var greeting = t.Texts[0];
        Assert.True(greeting.Vertical);
        Assert.Equal((18.0, 30.0), (greeting.MinPt, greeting.MaxPt));
        Assert.Equal("謹賀新年", greeting.Default.Pick(CardLanguage.Ja));
        var sig = t.Texts[1];
        Assert.Equal(CardTextAlign.End, sig.Align);
        Assert.Equal(0xFF000000u, sig.Color);   // 文字默认黑色
        Assert.Equal("山田 太郎", sig.Default.Pick(CardLanguage.Zh));   // 没有中文时用日文
        Assert.Equal((148.0, 100.0), (Template(landscape: true).WidthMm, Template(landscape: true).HeightMm));
    }

    [Theory]
    [InlineData("""{ "photos": [ { "id": "a", "rect": [0, 0, 10, 10] } ] }""", "缺少 id")]
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [60, 0, 50, 10] } ] }""", "超出纸张范围")]
    [InlineData("""{ "id": "x", "orientation": "landscape", "photos": [ { "id": "a", "rect": [60, 0, 50, 10] } ] }""", null)]   // 横的放得下
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [-2, -2, 104, 152] } ] }""", null)]   // 出血 3 mm 以内可以
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [0, 0, 10] } ] }""", "rect 须写为")]
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [0, 0, 0, 10] } ] }""", "宽和高须大于 0")]
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [0, 0, 10, 10] }, { "id": "a", "rect": [0, 0, 10, 10] } ] }""", "」重复")]
    [InlineData("""{ "id": "x", "texts": [ { "id": "t", "rect": [0, 0, 10, 10], "font": "F", "minPt": 12, "maxPt": 10 } ] }""", "大于 maxPt")]
    [InlineData("""{ "id": "x", "texts": [ { "id": "t", "rect": [0, 0, 10, 10], "maxPt": 10 } ] }""", "缺少 font")]
    [InlineData("""{ "id": "x", "texts": [ { "id": "t", "rect": [0, 0, 10, 10], "font": "F", "maxPt": 10, "color": "red" } ] }""", "#RRGGBB")]
    [InlineData("""{ "id": "x", "texts": [ { "id": "t", "rect": [0, 0, 10, 10], "font": "F", "maxPt": 10, "align": "left" } ] }""", "align")]
    [InlineData("""{ "id": "x", "orientation": "square", "texts": [ { "id": "t", "rect": [0, 0, 10, 10], "font": "F", "maxPt": 10 } ] }""", "orientation")]
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [0, 0, 10, 10] } ], "decorations": [ { "kind": "star", "rect": [0, 0, 1, 1] } ] }""", "无法识别的 kind")]
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [0, 0, 10, 10] } ], "decorations": [ { "kind": "pattern", "rect": [0, 0, 1, 1], "pattern": "plaid", "scaleMm": 2 } ] }""", "无法识别的 pattern")]
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [0, 0, 10, 10] } ], "decorations": [ { "kind": "seal", "rect": [0, 0, 1, 1] } ] }""", "印章须指定 text")]
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [0, 0, 10, 10] } ], "decorations": [ { "kind": "line", "rect": [0, 0, 10, 0] } ] }""", "strokeMm")]
    [InlineData("""{ "id": "x", "photos": [ { "id": "a", "rect": [0, 0, 10, 10] } ], "decorations": [ { "kind": "line", "rect": [-20, 0, 200, 0], "strokeMm": 1 } ] }""", null)]   // 装饰可以超出纸
    [InlineData("""{ "id": "x" }""", "既无照片框也无文字")]
    [InlineData("""{ "id": "x", """, "无法读取 JSON")]
    public void Parse_Problems(string json, string? expected)
    {
        if (expected is null) { CardTemplates.Parse(json); return; }
        var ex = Assert.Throws<CardTemplateException>(() => CardTemplates.Parse(json, "test.json"));
        Assert.Contains(ex.Problems, p => p.Contains(expected));
    }

    [Fact]
    public void Colors_AndLanguage()
    {
        Assert.True(CardTemplates.TryParseColor("#C81E28", out var c));
        Assert.Equal(0xFFC81E28u, c);
        Assert.True(CardTemplates.TryParseColor("#80FFFFFF", out c));
        Assert.Equal(0x80FFFFFFu, c);
        Assert.False(CardTemplates.TryParseColor("C81E28", out _));
        Assert.False(CardTemplates.TryParseColor("#C81E2", out _));
        Assert.False(CardTemplates.TryParseColor("#GGGGGG", out _));
        Assert.Equal(CardLanguage.Zh, CardLanguages.FromCulture("zh-CN"));
        Assert.Equal(CardLanguage.Zh, CardLanguages.FromCulture("zh-Hant-TW"));
        Assert.Equal(CardLanguage.Ja, CardLanguages.FromCulture("ja-JP"));
        Assert.Equal(CardLanguage.Ja, CardLanguages.FromCulture("en-US"));
    }

    // ---------------- 排版换算 ----------------

    [Fact]
    public void PixelSize_Postcard300Dpi()
    {
        Assert.Equal((1181, 1748), CardLayout.PixelSize(Template(), 300));
        Assert.Equal((1748, 1181), CardLayout.PixelSize(Template(landscape: true), 300));
        Assert.Equal(1181.1, CardLayout.MmToPx(100, 300), 1);
        Assert.Equal(125, CardLayout.PtToPx(30, 300), 9);   // 30 pt = 30/72 英寸
        Assert.Equal(25.4, CardLayout.PtToMm(72), 9);
    }

    [Fact]
    public void Default_FillsAndCentersOnFocus()
    {
        // 4000×3000 的横照片放进 50×50 的方框：铺满按高，看得到中间 3000×3000
        var p = CardLayout.Default(4000, 3000, 50, 50);
        Assert.Equal(CardPlacement.Centered, p);
        var crop = CardLayout.Crop(p, 4000, 3000, 50, 50);
        Assert.Equal(new CardCrop(500, 0, 3000, 3000), crop);
        // 人脸在左边 0.3：中心挪到 0.3 → 看得到 x = 1200 - 1500 < 0，贴左边
        var left = CardLayout.Default(4000, 3000, 50, 50, (0.3, 0.5));
        Assert.Equal(0.375, left.CenterX, 9);   // 3000/4000 的一半
        Assert.Equal(0, CardLayout.Crop(left, 4000, 3000, 50, 50).X, 6);
        // 人脸在 0.45：放得下，正对着
        var near = CardLayout.Default(4000, 3000, 50, 50, (0.45, 0.2));
        Assert.Equal(0.45, near.CenterX, 9);
        Assert.Equal(0.5, near.CenterY, 9);   // 竖直方向整张都看得到，没得挪
    }

    [Fact]
    public void Crop_Zoom_Pan_Clamp()
    {
        // 放大 2 倍：看得到 1500×1500
        var z2 = new CardPlacement(2, 0.5, 0.5);
        Assert.Equal(new CardCrop(1250, 750, 1500, 1500), CardLayout.Crop(z2, 4000, 3000, 50, 50));
        // 往右拖 10（框是 50，照片缩放 50/1500 每像素）：照片跟着手往右走，看到的往左挪 300 像素
        var panned = CardLayout.Pan(z2, 10, 0, 4000, 3000, 50, 50);
        Assert.Equal(1250 - 300, CardLayout.Crop(panned, 4000, 3000, 50, 50).X, 6);
        // 拖很远：贴边
        var far = CardLayout.Pan(z2, 1000, 1000, 4000, 3000, 50, 50);
        var farCrop = CardLayout.Crop(far, 4000, 3000, 50, 50);
        Assert.Equal((0.0, 0.0), (farCrop.X, farCrop.Y));
        // 放大倍数限在 1–8，不是数字的回到默认
        Assert.Equal(1, CardLayout.Clamp(new CardPlacement(0.3, 0.5, 0.5), 4000, 3000, 50, 50).Zoom);
        Assert.Equal(CardLayout.MaxZoom, CardLayout.Clamp(new CardPlacement(100, 0.5, 0.5), 4000, 3000, 50, 50).Zoom);
        Assert.Equal(CardPlacement.Centered, CardLayout.Clamp(new CardPlacement(double.NaN, double.NaN, double.PositiveInfinity), 4000, 3000, 50, 50));
    }

    [Fact]
    public void ZoomAt_KeepsPointUnderMouse()
    {
        const double W = 4000, H = 3000, FW = 60, FH = 40;
        var p = new CardPlacement(1.5, 0.45, 0.55);
        // 鼠标在框的 (0.7, 0.3)：照片上的哪一点
        static (double X, double Y) Under(CardPlacement q, double ax, double ay)
        {
            var c = CardLayout.Crop(q, W, H, FW, FH);
            return (c.X + ax * c.Width, c.Y + ay * c.Height);
        }
        var before = Under(p, 0.7, 0.3);
        var zoomed = CardLayout.ZoomAt(p, 1.6, 0.7, 0.3, W, H, FW, FH);
        Assert.Equal(1.5 * 1.6, zoomed.Zoom, 9);
        var after = Under(zoomed, 0.7, 0.3);
        Assert.Equal(before.X, after.X, 6);
        Assert.Equal(before.Y, after.Y, 6);
        // 缩小回铺满：不管鼠标在哪都回到能看全的位置（贴边）
        var back = CardLayout.ZoomAt(zoomed, 0.01, 0.1, 0.9, W, H, FW, FH);
        Assert.Equal(1, back.Zoom);
        var crop = CardLayout.Crop(back, W, H, FW, FH);
        Assert.True(crop.X >= -1e-6 && crop.Right() <= W + 1e-6 && crop.Y >= -1e-6 && crop.Y + crop.Height <= H + 1e-6);
    }

    [Fact]
    public void FaceFocus_UnionCenterSlightlyUp()
    {
        Assert.Null(CardLayout.FaceFocus([]));
        Assert.Null(CardLayout.FaceFocus([(0.1, 0.1, 0, 0.2)]));   // 大小是 0 的不算
        var one = CardLayout.FaceFocus([(0.4, 0.2, 0.2, 0.2)])!.Value;
        Assert.Equal(0.5, one.X, 9);
        Assert.Equal(0.32, one.Y, 9);   // 中心 0.3 + 高 0.2 × 0.1：往下一点，头上少留空
        var two = CardLayout.FaceFocus([(0.1, 0.2, 0.1, 0.1), (0.7, 0.4, 0.1, 0.1)])!.Value;
        Assert.Equal(0.45, two.X, 9);
        Assert.Equal(0.35 + 0.03, two.Y, 9);
    }

    [Fact]
    public void FitFontSize_LargestThatFits()
    {
        int calls = 0;
        bool Fits(double pt, double limit) { calls++; return pt <= limit; }
        Assert.Equal((30.0, true), CardLayout.FitFontSize(18, 30, pt => Fits(pt, 40)));   // 最大的就放得下
        Assert.Equal((23.5, true), CardLayout.FitFontSize(18, 30, pt => Fits(pt, 23.7)));   // 0.5 一档
        Assert.Equal((18.0, true), CardLayout.FitFontSize(18, 30, pt => Fits(pt, 18.2)));
        Assert.Equal((18.0, false), CardLayout.FitFontSize(18, 30, pt => Fits(pt, 17)));   // 缩到最小也放不下
        Assert.Equal((12.0, false), CardLayout.FitFontSize(12, 12, pt => Fits(pt, 11)));   // 不能缩
        Assert.Equal((24.0, true), CardLayout.FitFontSize(10, 24.3, pt => Fits(pt, 24.2)));   // 最大值不在格子上：24.0 也要试到
        Assert.Equal((24.0, true), CardLayout.FitFontSize(24.3, 10, pt => Fits(pt, 24.2)));   // 反过来写也行
        calls = 0;
        CardLayout.FitFontSize(8, 72, pt => Fits(pt, 33.3));
        Assert.True(calls <= 10, $"二分查找，不是一档一档试（{calls} 次）");
    }

    // ---------------- 贺卡状态和撤销 ----------------

    [Fact]
    public void Document_AssignsPhotosInOrder_AndSwitchesTemplate()
    {
        var one = Template("one", frames: 1, textIds: ["greeting", "msg"]);
        var three = Template("three", frames: 3, textIds: ["greeting", "sig"]);
        var doc = new CardDocument(three, [10, 20, 20, 30, 40]);   // 重复的只算一次
        Assert.Equal([10L, 20, 30, 40], doc.State.Photos);
        Assert.Equal([10L, 20, 30], three.Photos.Select(f => doc.PhotoIn(f.Id)!.PhotoId));

        doc.SetText("greeting", "あけおめ", CardLanguage.Ja);
        doc.SetPlacement("p0", new CardPlacement(2, 0.4, 0.5));
        doc.SetTemplate(one);
        // 第 1 个框的照片接着用，位置回到默认；改过的贺词接着用；新模板没有的文字框用默认
        Assert.Equal(new CardFramePhoto(10, null), doc.PhotoIn("p0"));
        Assert.Equal("あけおめ", doc.TextFor("greeting", CardLanguage.Ja));
        Assert.Equal("msg-zh", doc.TextFor("msg", CardLanguage.Zh));
        // 换回三个框的：p0 还是 10，空着的框用还没放的照片按顺序补上
        doc.SetTemplate(three);
        Assert.Equal([10L, 20, 30], three.Photos.Select(f => doc.PhotoIn(f.Id)!.PhotoId));

        // 照片比框少：多的框空着
        var few = new CardDocument(three, [7]);
        Assert.Equal(7, few.PhotoIn("p0")!.PhotoId);
        Assert.Null(few.PhotoIn("p1"));
    }

    [Fact]
    public void Document_UndoRedo_Coalescing()
    {
        var doc = new CardDocument(Template("t", frames: 2), [1, 2]);
        int changed = 0;
        doc.Changed += (_, _) => changed++;
        Assert.False(doc.CanUndo);
        Assert.False(doc.IsDirty);

        // 一次拖动里的很多下合成一步
        doc.SetPlacement("p0", new CardPlacement(1, 0.4, 0.5));
        doc.SetPlacement("p0", new CardPlacement(1, 0.3, 0.5));
        doc.SetPlacement("p0", new CardPlacement(1, 0.2, 0.5));
        doc.EndCoalescing();
        // 第二次拖动是新的一步
        doc.SetPlacement("p0", new CardPlacement(1, 0.1, 0.5));
        Assert.Equal(4, changed);
        Assert.True(doc.IsDirty);

        Assert.True(doc.Undo());
        Assert.Equal(0.2, doc.PhotoIn("p0")!.Placement!.Value.CenterX);
        Assert.True(doc.Undo());
        Assert.Null(doc.PhotoIn("p0")!.Placement);
        Assert.False(doc.Undo());
        Assert.False(doc.IsDirty);   // 回到一开始的样子
        Assert.True(doc.Redo());
        Assert.Equal(0.2, doc.PhotoIn("p0")!.Placement!.Value.CenterX);

        // 新改动清掉重做
        doc.SetText("msg", "hello", CardLanguage.Ja);
        Assert.False(doc.CanRedo);
        // 打字也合成一步；另一个框的拖动不和打字合在一起
        doc.SetText("msg", "hello!", CardLanguage.Ja);
        doc.SetPlacement("p1", new CardPlacement(2, 0.5, 0.5));
        doc.Undo();
        Assert.Equal("hello!", doc.TextFor("msg", CardLanguage.Ja));
        doc.Undo();
        Assert.Equal("msg-ja", doc.TextFor("msg", CardLanguage.Ja));

        doc.MarkSaved();
        Assert.False(doc.IsDirty);
        doc.ResetPlacement("p0");
        Assert.True(doc.IsDirty);
        Assert.Null(doc.PhotoIn("p0")!.Placement);
    }

    [Fact]
    public void Document_TextSameAsDefault_IsNotAnOverride()
    {
        var doc = new CardDocument(Template(), [1]);
        doc.SetText("msg", "msg-ja", CardLanguage.Ja);   // 和默认一样：不算改动
        Assert.False(doc.CanUndo);
        doc.SetText("msg", "x", CardLanguage.Ja, coalesce: false);
        doc.SetText("msg", "msg-ja", CardLanguage.Ja, coalesce: false);   // 改回默认：不再存着
        Assert.Empty(doc.State.Texts);
        Assert.Equal("msg-zh", doc.TextFor("msg", CardLanguage.Zh));   // 所以换语言时跟着换
        doc.SetText("nope", "x", CardLanguage.Ja);   // 没有的文字框
        Assert.Equal(2, CountUndo(doc));
    }

    [Fact]
    public void Document_ReplacePhoto_SwapsAndForgets()
    {
        var doc = new CardDocument(Template("t", frames: 2), [1, 2]);
        doc.SetPlacement("p0", new CardPlacement(3, 0.5, 0.5));
        doc.EndCoalescing();
        doc.ReplacePhoto("p0", 9);   // 新照片：加进选进来的照片
        Assert.Equal(new CardFramePhoto(9, null), doc.PhotoIn("p0"));
        Assert.Equal([1L, 2, 9], doc.State.Photos);
        doc.ReplacePhoto("p0", 2);   // 已经在 p1 里：对调
        Assert.Equal(2, doc.PhotoIn("p0")!.PhotoId);
        Assert.Equal(9, doc.PhotoIn("p1")!.PhotoId);
        doc.ReplacePhoto("nope", 5);   // 没有的框
        doc.ReplacePhoto("p0", 2);   // 已经是这张
        Assert.Equal(3, CountUndo(doc));

        int undoBefore = CountUndo(doc);
        doc.ForgetPhoto(9);
        Assert.Null(doc.PhotoIn("p1"));
        Assert.Equal([1L, 2], doc.State.Photos);
        Assert.Equal(undoBefore, CountUndo(doc));   // 不算一步
    }

    // ---------------- 生肖和年份 ----------------

    [Fact]
    public void Zodiac_YearAndTokens()
    {
        Assert.Equal("rat", CardZodiac.NameOf(2020));
        Assert.Equal("goat", CardZodiac.NameOf(2027));
        Assert.Equal("dragon", CardZodiac.NameOf(2024));
        Assert.Equal("pig", CardZodiac.NameOf(2019));
        Assert.Equal("ox", CardZodiac.NameOf(1997));   // 2020 以前也对
        // 10–12 月做的是下一年的年賀状
        Assert.Equal(2027, CardZodiac.CardYear(new DateTime(2026, 12, 7)));
        Assert.Equal(2027, CardZodiac.CardYear(new DateTime(2026, 10, 1)));
        Assert.Equal(2026, CardZodiac.CardYear(new DateTime(2026, 9, 30)));
        Assert.Equal(2027, CardZodiac.CardYear(new DateTime(2027, 1, 5)));
        Assert.Equal("令和元年", CardZodiac.Reiwa(2019));
        Assert.Equal("令和九年", CardZodiac.Reiwa(2027));
        Assert.Equal("令和十年", CardZodiac.Reiwa(2028));
        Assert.Equal("令和十二年", CardZodiac.Reiwa(2030));
        Assert.Equal("令和二十一年", CardZodiac.Reiwa(2039));
        Assert.Equal("{reiwa} 元旦 · 2027 · 未年", CardZodiac.Expand("{reiwa} 元旦 · {year} · {eto}年", 2027, CardLanguage.Ja).Replace("令和九年", "{reiwa}"));
        Assert.Equal("2027 羊年", CardZodiac.Expand("{year} {eto}年", 2027, CardLanguage.Zh));
        Assert.Equal("没有占位", CardZodiac.Expand("没有占位", 2027, CardLanguage.Ja));
    }

    [Fact]
    public void Zodiac_Decoration_AndDefaultTextUsesCardYear()
    {
        var t = CardTemplates.Parse("""
            { "id": "z", "decorations": [ { "kind": "zodiac", "rect": [10, 10, 30, 30], "style": "ink" } ],
              "texts": [ { "id": "date", "rect": [5, 100, 50, 10], "font": "Yu Mincho", "maxPt": 12,
                           "default": { "ja": "{reiwa} 元旦", "zh": "{year} {eto}年" } } ] }
            """);
        Assert.Equal(CardDecorationKind.Zodiac, t.Decorations[0].Kind);
        Assert.Equal("ink", t.Decorations[0].Style);
        var ex = Assert.Throws<CardTemplateException>(() => CardTemplates.Parse(
            """{ "id": "z", "decorations": [ { "kind": "zodiac", "rect": [10, 10, 30, 30], "style": "oil" } ], "photos": [ { "id": "a", "rect": [0, 0, 10, 10] } ] }"""));
        Assert.Contains(ex.Problems, p => p.Contains("ink 或 papercut"));

        var doc = new CardDocument(t, [], year: 2027);
        Assert.Equal("令和九年 元旦", doc.TextFor("date", CardLanguage.Ja));
        Assert.Equal("2027 羊年", doc.TextFor("date", CardLanguage.Zh));
        doc.SetText("date", "令和九年 元旦", CardLanguage.Ja);   // 和换过以后的默认一样：不算改过
        Assert.False(doc.CanUndo);
        Assert.Equal(2028, new CardDocument(t, [], year: 2028).Year);
    }

    [Fact]
    public void ShippedTemplates_AllParse_AndHaveTheirZodiacImages()
    {
        // 仓库里的 Assets/cards（从测试的输出目录往上找 SmartPhoto.slnx）
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SmartPhoto.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var cards = Path.Combine(dir!.FullName, "Assets", "cards");
        var files = Directory.GetFiles(cards, "*.json");
        Assert.Equal(4, files.Length);
        var ids = new HashSet<string>();
        foreach (var f in files)
        {
            var t = CardTemplates.Parse(File.ReadAllText(f), Path.GetFileName(f));
            Assert.True(ids.Add(t.Id), $"模板 id 重复：{t.Id}");
            Assert.Equal(Path.GetFileNameWithoutExtension(f), t.Id);
            Assert.All(t.Texts, x => Assert.False(string.IsNullOrEmpty(x.Label.Ja) || string.IsNullOrEmpty(x.Label.Zh), $"{t.Id}/{x.Id} 没有名字"));
        }
        foreach (var style in new[] { "ink", "papercut" })
            foreach (var name in CardZodiac.Names)
                Assert.True(File.Exists(Path.Combine(cards, "zodiac", style, name + ".png")), $"缺生肖图 {style}/{name}");
    }

    [Fact]
    public void PickFor_PrefersNewYearInSeason_AndMatchingFrameCount()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SmartPhoto.slnx"))) dir = dir.Parent;
        var templates = Directory.GetFiles(Path.Combine(dir!.FullName, "Assets", "cards"), "*.json").OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => CardTemplates.Parse(File.ReadAllText(f))).ToList();
        var dec = new DateTime(2026, 12, 7);
        var jan = new DateTime(2027, 1, 3);
        var jun = new DateTime(2026, 6, 1);
        Assert.Equal("newyear-wa", CardTemplates.PickFor(templates, 1, dec).Id);
        Assert.Equal("newyear-simple", CardTemplates.PickFor(templates, 2, jan).Id);
        Assert.Equal("newyear-simple", CardTemplates.PickFor(templates, 3, dec).Id);   // 年賀状里框最多的
        Assert.Equal("birthday", CardTemplates.PickFor(templates, 1, jun).Id);
        Assert.Equal("thanks", CardTemplates.PickFor(templates, 3, jun).Id);
        Assert.Throws<ArgumentException>(() => CardTemplates.PickFor([], 1, jun));
    }

    private static double Dip(double mm) => CardPrintLayout.MmToDip(mm);

    [Fact]
    public void PrintLayout_PostcardPaper_FillsImageableArea()
    {
        // 无边距明信片：可打印区域 = 整张纸，贺卡铺满
        double w = Dip(100), h = Dip(148);
        var p = CardPrintLayout.Place(w, h, (0, 0, w, h), 100, 148);
        Assert.False(p.Rotated);
        Assert.False(p.CropMarks);
        Assert.Equal(0, p.X, 3);
        Assert.Equal(w, p.Width, 3);
        Assert.Equal(h, p.Height, 3);

        // 有边距：按 100:148 缩进可打印区域，居中
        var q = CardPrintLayout.Place(w, h, (Dip(3), Dip(3), Dip(94), Dip(142)), 100, 148);
        Assert.Equal(q.Width / q.Height, 100.0 / 148, 6);
        Assert.True(q.X >= Dip(3) - 1e-6 && q.Y >= Dip(3) - 1e-6);
        Assert.True(q.X + q.Width <= Dip(97) + 1e-6 && q.Y + q.Height <= Dip(145) + 1e-6);
        Assert.False(q.ActualSize);
    }

    [Fact]
    public void PrintLayout_A4_ActualSizeCenteredWithCropMarks()
    {
        double w = Dip(210), h = Dip(297);
        var p = CardPrintLayout.Place(w, h, (Dip(4), Dip(4), Dip(202), Dip(289)), 100, 148);
        Assert.True(p.ActualSize);
        Assert.True(p.CropMarks);
        Assert.False(p.Rotated);
        Assert.Equal(Dip(100), p.Width, 3);
        Assert.Equal(Dip(148), p.Height, 3);
        Assert.Equal((w - Dip(100)) / 2, p.X, 3);
        Assert.Equal((h - Dip(148)) / 2, p.Y, 3);
    }

    [Fact]
    public void PrintLayout_LandscapeCardOnPortraitPostcard_Rotates()
    {
        double w = Dip(100), h = Dip(148);
        var p = CardPrintLayout.Place(w, h, (0, 0, w, h), 148, 100);
        Assert.True(p.Rotated);
        Assert.Equal(w, p.Width, 3);    // 转过以后 100 宽
        Assert.Equal(h, p.Height, 3);

        // 横放的明信片纸：不用转
        var q = CardPrintLayout.Place(h, w, (0, 0, h, w), 148, 100);
        Assert.False(q.Rotated);
    }

    [Fact]
    public void PrintLayout_SmallPaper_ShrinksToFit()
    {
        // L 判（89×127）比明信片小：缩小放进去
        double w = Dip(89), h = Dip(127);
        var p = CardPrintLayout.Place(w, h, (0, 0, w, h), 100, 148);
        Assert.False(p.ActualSize);
        Assert.True(p.Width <= w + 1e-6 && p.Height <= h + 1e-6);
        Assert.Equal(p.Width / p.Height, 100.0 / 148, 6);
    }

    private static int CountUndo(CardDocument doc)
    {
        // 数一数能撤销几步，再重做回来
        int n = 0;
        while (doc.Undo()) n++;
        for (int i = 0; i < n; i++) doc.Redo();
        return n;
    }
}

internal static class CardCropExtensions
{
    public static double Right(this CardCrop c) => c.X + c.Width;
}
