// 贺卡第 2 步的核对（docs/design/greeting-cards.md 第 9 节）。直接编译应用的 Imaging/CardRenderer.cs，
// 读 Assets/cards 里的模板和生肖图，用生成的测试照片（天空、山、一个人，人脸位置已知）按日文、中文各渲染一张 300 dpi 的 PNG，
// 检查：位图大小 1181×1748 / 1748×1181、PNG 里写着 300 dpi、每段文字放得下、太长的文字会缩到最小并报告放不下。不读图库。
//
// dotnet run -c Release -- <Assets/cards 文件夹> <输出文件夹> [年份，默认 2027]
using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using SmartPhoto.Core.Cards;
using SmartPhoto.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Color = Windows.UI.Color;

var assets = Path.GetFullPath(args[0]);
var outDir = Path.GetFullPath(args[1]);
int year = args.Length > 2 ? int.Parse(args[2]) : 2027;
Directory.CreateDirectory(outDir);
int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "  通过" : "× 失败")}  {what}");
    if (!ok) failures++;
}

var device = CanvasDevice.GetSharedDevice();

// ---------- 生成的照片 ----------
// 1、3：横的（人在左边 / 右边）；2、4：竖的。人脸位置就是 Focus。
var photos = new Dictionary<long, CardPhotoImage>
{
    [1] = MakePhoto(1600, 1200, 0.32, 0.38, Color.FromArgb(255, 120, 170, 220)),
    [2] = MakePhoto(1200, 1600, 0.55, 0.30, Color.FromArgb(255, 240, 180, 120)),
    [3] = MakePhoto(1600, 1200, 0.70, 0.45, Color.FromArgb(255, 150, 200, 160)),
    [4] = MakePhoto(1200, 1600, 0.40, 0.42, Color.FromArgb(255, 200, 160, 210)),
};

CardPhotoImage MakePhoto(int w, int h, double fx, double fy, Color sky)
{
    var rt = new CanvasRenderTarget(device, w, h, 96);
    using var ds = rt.CreateDrawingSession();
    using (var g = new CanvasLinearGradientBrush(ds, sky, Color.FromArgb(255, 250, 245, 235)) { StartPoint = new(0, 0), EndPoint = new(0, h * 0.7f) })
        ds.FillRectangle(0, 0, w, h, g);
    ds.FillCircle(w * 0.85f, h * 0.15f, h * 0.07f, Color.FromArgb(255, 255, 230, 150));
    // 山
    using (var pb = new Microsoft.Graphics.Canvas.Geometry.CanvasPathBuilder(ds))
    {
        pb.BeginFigure(0, h * 0.75f);
        for (int i = 0; i <= 8; i++) pb.AddLine(w * i / 8f, h * (0.62f + 0.08f * MathF.Sin(i * 1.7f)));
        pb.AddLine(w, h); pb.AddLine(0, h);
        pb.EndFigure(Microsoft.Graphics.Canvas.Geometry.CanvasFigureLoop.Closed);
        using var geo = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geo, Color.FromArgb(255, 90, 130, 90));
    }
    // 一个人：脸在 (fx, fy)
    float s = Math.Min(w, h);
    float cx = (float)(fx * w), cy = (float)(fy * h), r = s * 0.09f;
    ds.FillRoundedRectangle(cx - r * 1.6f, cy + r * 1.1f, r * 3.2f, h, r, r, Color.FromArgb(255, 200, 70, 60));
    ds.FillCircle(cx, cy, r, Color.FromArgb(255, 240, 200, 170));
    ds.FillCircle(cx - r * 0.35f, cy - r * 0.1f, r * 0.08f, Color.FromArgb(255, 40, 30, 30));
    ds.FillCircle(cx + r * 0.35f, cy - r * 0.1f, r * 0.08f, Color.FromArgb(255, 40, 30, 30));
    ds.DrawLine(cx - r * 0.3f, cy + r * 0.4f, cx + r * 0.3f, cy + r * 0.4f, Color.FromArgb(255, 150, 60, 60), r * 0.08f);
    // 照片的长宽比标在角上，看裁切对不对
    ds.DrawText($"{w}×{h}", 20, 20, Color.FromArgb(255, 30, 30, 30), new Microsoft.Graphics.Canvas.Text.CanvasTextFormat { FontSize = s * 0.04f });
    return new CardPhotoImage(rt, (fx, fy));
}

// ---------- 生肖图 ----------
var zodiacCache = new Dictionary<string, CanvasBitmap?>();
CanvasBitmap? Zodiac(string style, string name)
{
    var key = style + "/" + name;
    if (!zodiacCache.TryGetValue(key, out var bmp))
    {
        var path = Path.Combine(assets, "zodiac", style, name + ".png");
        bmp = File.Exists(path) ? CanvasBitmap.LoadAsync(device, path).AsTask().GetAwaiter().GetResult() : null;
        zodiacCache[key] = bmp;
    }
    return bmp;
}

// ---------- 每个模板 ----------
var files = Directory.GetFiles(assets, "*.json").OrderBy(f => f).ToList();
Check(files.Count == 4, $"模板 {files.Count} 个");
var rendered = new List<(string Name, string Path, bool Landscape)>();
foreach (var file in files)
{
    var template = CardTemplates.Parse(File.ReadAllText(file), Path.GetFileName(file));
    Console.WriteLine($"— {template.Id}（{template.Name.Ja} / {template.Name.Zh}）：照片框 {template.Photos.Count}，文字 {template.Texts.Count}");
    foreach (var lang in new[] { CardLanguage.Ja, CardLanguage.Zh })
    {
        var doc = new CardDocument(template, [1, 2, 3, 4], year);
        if (template.Texts.Any(t => t.Id == "signature"))
            doc.SetText("signature", lang == CardLanguage.Ja ? "山田 太郎・花子" : "王小明 李华", lang);
        var sw = Stopwatch.StartNew();
        using var rt = CardRenderer.Render(device, doc, lang, id => photos.GetValueOrDefault(id), Zodiac);
        var ms = sw.ElapsedMilliseconds;
        var (ew, eh) = CardLayout.PixelSize(template, 300);
        Check(rt.SizeInPixels.Width == ew && rt.SizeInPixels.Height == eh, $"{template.Id} {lang}：{rt.SizeInPixels.Width}×{rt.SizeInPixels.Height}（{ms} ms）");
        foreach (var box in template.Texts)
        {
            var text = doc.TextFor(box.Id, lang);
            if (text.Length == 0) continue;
            using var layout = CardRenderer.LayoutText(device, box, text, out bool fits);
            Check(fits, $"    「{box.Id}」放得下：{layout.DefaultFontSize / 25.4 * 72:0.#} pt「{text.Replace("\n", " / ")}」");
        }
        var path = Path.Combine(outDir, $"{template.Id}-{lang.ToString().ToLowerInvariant()}.png");
        await rt.SaveAsync(path, CanvasBitmapFileFormat.Png);
        rendered.Add(($"{template.Id}-{lang}", path, template.Landscape));
    }
}

// ---------- PNG 里的 dpi ----------
{
    var file = await StorageFile.GetFileFromPathAsync(rendered[0].Path);
    using var stream = await file.OpenReadAsync();
    var decoder = await BitmapDecoder.CreateAsync(stream);
    Check(Math.Abs(decoder.DpiX - 300) < 0.5, $"PNG 里写着 {decoder.DpiX:0} dpi");
}

// ---------- 太长的文字：缩到最小还放不下时报告 ----------
{
    var template = CardTemplates.Parse(File.ReadAllText(files.First(f => f.EndsWith("newyear-wa.json"))));
    var box = template.Texts.First(t => t.Id == "greeting");
    using var ok = CardRenderer.LayoutText(device, box, "謹賀新年", out bool fitsShort);
    using var tooLong = CardRenderer.LayoutText(device, box, string.Concat(Enumerable.Repeat("明けましておめでとうございます", 4)), out bool fitsLong);
    Check(fitsShort && !fitsLong, "太长的贺词：报告放不下");
    Check(Math.Abs(tooLong.DefaultFontSize - CardLayout.PtToMm(box.MinPt)) < 1e-3, $"太长的贺词缩到最小 {box.MinPt} pt");
}

// ---------- 对照图：8 张缩小拼在一起 ----------
{
    const float cellW = 560, cellH = 560;
    using var sheet = new CanvasRenderTarget(device, cellW * 4, cellH * 2, 96);
    using (var ds = sheet.CreateDrawingSession())
    {
        ds.Clear(Color.FromArgb(255, 70, 70, 70));
        for (int i = 0; i < rendered.Count; i++)
        {
            using var bmp = await CanvasBitmap.LoadAsync(device, rendered[i].Path, 96);
            var size = bmp.Size;
            double s = Math.Min((cellW - 30) / size.Width, (cellH - 30) / size.Height);
            float x = (i % 4) * cellW + (float)(cellW - size.Width * s) / 2, y = (i / 4) * cellH + (float)(cellH - size.Height * s) / 2;
            ds.DrawImage(bmp, new Rect(x, y, size.Width * s, size.Height * s), new Rect(0, 0, size.Width, size.Height), 1, CanvasImageInterpolation.HighQualityCubic);
        }
    }
    await sheet.SaveAsync(Path.Combine(outDir, "contact.png"));
}

// ---------- 打印的摆法：明信片纸（竖）、A4（竖），横的贺卡和竖的贺卡各一张，存成 PNG 看转向和裁切线 ----------
{
    double Dip(double mm) => CardPrintLayout.MmToDip(mm);
    var pages = new (string Name, double W, double H, (double, double, double, double) Im)[]
    {
        ("hagaki", Dip(100), Dip(148), (0, 0, Dip(100), Dip(148))),
        ("a4", Dip(210), Dip(297), (Dip(4), Dip(4), Dip(202), Dip(289))),
    };
    foreach (var id in new[] { "newyear-wa", "newyear-simple" })
    {
        var template = CardTemplates.Parse(File.ReadAllText(files.First(f => f.EndsWith(id + ".json"))));
        var doc = new CardDocument(template, [1, 2, 3], year);
        foreach (var page in pages)
        {
            var p = CardPrintLayout.Place(page.W, page.H, page.Im, template.WidthMm, template.HeightMm);
            Check(p.X >= -0.01 && p.Y >= -0.01 && p.X + p.Width <= page.W + 0.01 && p.Y + p.Height <= page.H + 0.01,
                $"打印 {id} 在 {page.Name} 上：{p.Width / 96 * 25.4:0.#}×{p.Height / 96 * 25.4:0.#} mm，转 {p.Rotated}，裁切线 {p.CropMarks}");
            using var rt = new CanvasRenderTarget(device, (float)page.W, (float)page.H, 150);
            using (var ds = rt.CreateDrawingSession())
            {
                ds.Clear(Color.FromArgb(255, 255, 255, 255));
                CardRenderer.DrawOnPage(ds, doc, CardLanguage.Ja, i => photos.GetValueOrDefault(i), Zodiac, p);
            }
            await rt.SaveAsync(Path.Combine(outDir, $"print-{id}-{page.Name}.png"));
            // 应用里打印用的：先渲染成一张 300 dpi 的图再画到纸上
            using var card = CardRenderer.Render(device, doc, CardLanguage.Ja, i => photos.GetValueOrDefault(i), Zodiac);
            using var rt2 = new CanvasRenderTarget(device, (float)page.W, (float)page.H, 150);
            using (var ds = rt2.CreateDrawingSession())
            {
                ds.Clear(Color.FromArgb(255, 255, 255, 255));
                CardRenderer.DrawOnPage(ds, template, card, p);
            }
            await rt2.SaveAsync(Path.Combine(outDir, $"print-{id}-{page.Name}-bitmap.png"));
        }
    }
}

// ---------- 宛名面（docs/design/card-address.md 第 2 步）：假地址渲染 600 dpi PNG（带格子的预览样式和打印样式） ----------
{
    var addrTemplate = AddressTemplate.Parse(File.ReadAllText(Path.Combine(assets, "address", "standard.json")), "standard.json");
    AddressEntry E(string zip, string a1, string a2, string fam, string giv, string company = "", string dept = "", params (string F, string G, string H)[] joint) =>
        AddressBook.Clean(new AddressEntry
        {
            Zip = zip, Address1 = a1, Address2 = a2, Company = company, Department = dept,
            Name = new AddressName { Family = fam, Given = giv },
            Joint = joint.Select(j => new AddressName { Family = j.F, Given = j.G, Honorific = j.H }).ToList(),
        });
    var sender = E("0010001", "架空県試験市一番町5-6", "", "試験", "一郎", joint: ("", "和子", ""));
    var cases = new (string Name, AddressEntry R, AddressEntry? S, AddressDrawOptions O)[]
    {
        ("standard", E("123-4567", "架空県見本市北町1-2-3", "テストハイツ101", "見本", "太郎", joint: ("", "花子", "様")), sender, new AddressDrawOptions()),
        ("long", E("2500000", "神奈川県見本郡試験町大字架空字長名小字1234-5", "グランドテストレジデンス見本タワー22階2203号室", "長名", "太郎兵衛", "架空商事株式会社", "第二営業部"),
            sender, new AddressDrawOptions(KanjiDigits: false)),
        ("org", E("9876543", "架空県見本市南町10-20", "見本ビル3F", "", "", "架空商事株式会社", "総務部"), sender, new AddressDrawOptions(Font: "Yu Gothic")),
        ("joint", E("", "架空県見本市西町7-8-9", "", "見本", "誠", joint: [("", "恵子", "様"), ("", "翔", "くん"), ("別姓", "一", "様")]), null, new AddressDrawOptions()),
    };
    var sheetItems = new List<string>();
    foreach (var c in cases)
    {
        foreach (var guides in new[] { true, false })
        {
            var sw = Stopwatch.StartNew();
            using var rt = AddressRenderer.Render(device, addrTemplate, c.R, c.S, c.O with { Guides = guides }, out var fit);
            var ms = sw.ElapsedMilliseconds;
            var name = $"address-{c.Name}{(guides ? "-guides" : "")}.png";
            await rt.SaveAsync(Path.Combine(outDir, name), CanvasBitmapFileFormat.Png);
            if (guides) sheetItems.Add(Path.Combine(outDir, name));
            if (!guides) continue;
            Check(rt.SizeInPixels.Width == 2362 && rt.SizeInPixels.Height == 3496, $"宛名面 {c.Name}：{rt.SizeInPixels.Width}×{rt.SizeInPixels.Height}（{ms} ms）");
            Check(fit.AllFit, $"    放得下：地址 {fit.AddressPt:0.#} pt {fit.AddressFits}，姓名 {fit.NamePt:0.#} pt {fit.NameFits}，寄件人 {fit.SenderPt:0.#} pt {fit.SenderFits}");
        }
    }
    // 太长的地址：缩到最小还放不下 → 报告
    {
        var tooLong = E("1234567", string.Concat(Enumerable.Repeat("架空県見本市北町一丁目", 12)), string.Concat(Enumerable.Repeat("テストハイツ", 10)), "見本", "太郎");
        using var rt = AddressRenderer.Render(device, addrTemplate, tooLong, null, new AddressDrawOptions(), out var fit);
        Check(!fit.AddressFits && fit.NameFits, $"宛名面：太长的地址报告放不下（{fit.AddressPt} pt）");
    }
    // 打印的摆法：明信片纸（竖、横 + 微调）、A4（灰色格子 + 裁切线），和应用一样先渲染成图再画到纸上
    {
        double Dip(double mm) => CardPrintLayout.MmToDip(mm);
        var pages = new (string Name, double W, double H, (double, double, double, double) Im, double Ox, double Oy)[]
        {
            ("hagaki", Dip(100), Dip(148), (Dip(3), Dip(3), Dip(94), Dip(142)), 0, 0),
            ("hagaki-offset", Dip(100), Dip(148), (0, 0, Dip(100), Dip(148)), 2, -1.5),
            ("hagaki-landscape", Dip(148), Dip(100), (0, 0, Dip(148), Dip(100)), 0, 0),
            ("a4", Dip(210), Dip(297), (Dip(4), Dip(4), Dip(202), Dip(289)), 2, 2),
        };
        foreach (var page in pages)
        {
            var p = AddressPrintLayout.Place(page.W, page.H, page.Im, page.Ox, page.Oy);
            Check(p.ActualSize && Math.Abs(Math.Max(p.Width, p.Height) - Dip(148)) < 0.01,
                $"宛名面打印 {page.Name}：原大小，{p.X / 96 * 25.4:0.##}, {p.Y / 96 * 25.4:0.##} mm，转 {p.Rotated}，格子和裁切线 {p.CropMarks}");
            var o = p.CropMarks ? new AddressDrawOptions(Guides: true, GuideColor: 0xFF9A9A9A) : new AddressDrawOptions();
            using var img = AddressRenderer.Render(device, addrTemplate, cases[0].R, cases[0].S, o, out _);
            using var rt = new CanvasRenderTarget(device, (float)page.W, (float)page.H, 150);
            using (var ds = rt.CreateDrawingSession())
            {
                ds.Clear(Color.FromArgb(255, 255, 255, 255));
                CardRenderer.DrawBitmapOnPage(ds, AddressTemplate.WidthMm, AddressTemplate.HeightMm, img, p);
                ds.DrawRectangle(0, 0, (float)page.W, (float)page.H, Color.FromArgb(255, 0, 120, 255), 1); // 纸的边
            }
            await rt.SaveAsync(Path.Combine(outDir, $"address-print-{page.Name}.png"));
        }
    }
    const float cw = 600, ch = 880;
    using var sheet = new CanvasRenderTarget(device, cw * sheetItems.Count, ch, 96);
    using (var ds = sheet.CreateDrawingSession())
    {
        ds.Clear(Color.FromArgb(255, 70, 70, 70));
        for (int i = 0; i < sheetItems.Count; i++)
        {
            using var bmp = await CanvasBitmap.LoadAsync(device, sheetItems[i], 96);
            double s = Math.Min((cw - 20) / bmp.Size.Width, (ch - 20) / bmp.Size.Height);
            ds.DrawImage(bmp, new Rect(i * cw + (cw - bmp.Size.Width * s) / 2, (ch - bmp.Size.Height * s) / 2, bmp.Size.Width * s, bmp.Size.Height * s),
                new Rect(0, 0, bmp.Size.Width, bmp.Size.Height), 1, CanvasImageInterpolation.HighQualityCubic);
        }
    }
    await sheet.SaveAsync(Path.Combine(outDir, "address-contact.png"));
}

Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
return failures == 0 ? 0 : 1;
