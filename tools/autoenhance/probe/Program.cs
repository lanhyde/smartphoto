// 一键自动增强第 0 步（docs/design/auto-enhance.md 第 11 节）。只读照片，输出写到给的文件夹。算法在 SmartPhoto.Core/Editing/AutoEnhance.cs（第 1 步从这里的原型搬过去）。
//
// dotnet run -c Release -- calib
//   在中灰上试色温 / 色调滑块 ±1，打印颜色变了多少（填 AutoEnhance 里的 WarmthPerCool / TintPerGreen）。
// dotnet run -c Release -- measure <list.tsv> <out.tsv>
//   list.tsv：id \t 路径 \t 人脸框（x,y,w,h;…，0..1，可以空）。每张缩小到长边 384 算统计，写一行。
// dotnet run -c Release -- sheet <list.tsv> <输出文件夹>
//   每张出「原图 | 自动」，5 张一页拼成 sheet_01.jpg…，自动那边下面写滑块值和原因；另写 values.tsv。
using System.Runtime.InteropServices.WindowsRuntime;

using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.UI;
using Colors = Microsoft.UI.Colors;

using var device = new CanvasDevice();

switch (args[0])
{
    case "calib": Calib(); break;
    case "measure": await MeasureAll(args[1], args[2]); break;
    case "sheet": await Sheets(args[1], args[2]); break;
}

void Calib()
{
    const int S = 16;
    var gray = new byte[S * S * 4];
    for (int i = 0; i < S * S; i++) { gray[i * 4] = gray[i * 4 + 1] = gray[i * 4 + 2] = 128; gray[i * 4 + 3] = 255; }
    using var bmp = CanvasBitmap.CreateFromBytes(device, gray, S, S, DirectXPixelFormat.B8G8R8A8UIntNormalized);
    foreach (var (name, a) in new[]
    {
        ("warmth +1", new Adjustments { Warmth = 1 }), ("warmth -1", new Adjustments { Warmth = -1 }),
        ("warmth +0.25", new Adjustments { Warmth = 0.25 }),
        ("tint +1", new Adjustments { Tint = 1 }), ("tint -1", new Adjustments { Tint = -1 }),
        ("tint +0.25", new Adjustments { Tint = 0.25 }),
    })
    {
        var px = Render(bmp, S, S, new EditRecipe { Adjust = a });
        double b = px[0] / 255.0, g = px[1] / 255.0, r = px[2] / 255.0;
        Console.WriteLine($"{name,-14} r={r:0.000} g={g:0.000} b={b:0.000}  cool(b-r)/g={(b - r) / g:+0.000;-0.000}  green(g-(r+b)/2)/g={(g - (r + b) / 2) / g:+0.000;-0.000}");
    }
}

byte[] Render(CanvasBitmap bmp, int w, int h, EditRecipe recipe)
{
    using var rt = new CanvasRenderTarget(device, w, h, 96);
    using (var ds = rt.CreateDrawingSession())
    {
        ds.Clear(Colors.Black);
        ds.DrawImage(EditPipeline.ApplyColor(bmp, recipe, device));
    }
    return rt.GetPixelBytes();
}

static List<(string Id, string Path, List<(double X, double Y, double W, double H)> Faces)> ReadList(string path) =>
    File.ReadAllLines(path).Where(l => l.Length > 0).Select(l =>
    {
        var f = l.Split('\t');
        var faces = new List<(double X, double Y, double W, double H)>();
        if (f.Length > 2 && f[2].Length > 0)
            foreach (var box in f[2].Split(';'))
            {
                var v = box.Split(',').Select(double.Parse).ToArray();
                faces.Add((v[0], v[1], v[2], v[3]));
            }
        return (f[0], f[1], faces);
    }).ToList();

static async Task<(byte[] Px, int W, int H)> Decode(string path, int longEdge)
{
    var file = await StorageFile.GetFileFromPathAsync(path);
    using var stream = await file.OpenReadAsync();
    var dec = await BitmapDecoder.CreateAsync(stream);
    uint pw = dec.PixelWidth, ph = dec.PixelHeight;
    double k = Math.Min(1.0, (double)longEdge / Math.Max(pw, ph));
    var t = new BitmapTransform
    {
        ScaledWidth = (uint)Math.Max(1, Math.Round(pw * k)),
        ScaledHeight = (uint)Math.Max(1, Math.Round(ph * k)),
        InterpolationMode = BitmapInterpolationMode.Fant,
    };
    var data = await dec.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, t,
        ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
    bool swap = dec.OrientedPixelWidth != dec.PixelWidth && dec.PixelWidth != dec.PixelHeight;
    int w = (int)(swap ? t.ScaledHeight : t.ScaledWidth), h = (int)(swap ? t.ScaledWidth : t.ScaledHeight);
    return (data.DetachPixelData(), w, h);
}

async Task MeasureAll(string list, string outPath)
{
    using var w = new StreamWriter(outPath);
    w.WriteLine("id\tp01\tp05\tp50\tp95\tp99\tmean\tfracHi\tfracLo\tfracBright\tchroma\tnr\tng\tnb\tneutral\tfaceY\tfaceArea\tnight\tmono");
    int done = 0;
    foreach (var (id, path, faces) in ReadList(list))
    {
        try
        {
            var (px, pw, ph) = await Decode(path, 384);
            var s = AutoEnhance.Measure(px, pw, ph, faces);
            w.WriteLine(string.Join('\t', id, s.P01, s.P05, s.P50, s.P95, s.P99, s.Mean, s.FracHi, s.FracLo, s.FracBright,
                s.Chroma, s.NeutralR, s.NeutralG, s.NeutralB, s.NeutralFrac, s.FaceY?.ToString() ?? "", s.FaceArea, s.IsLowKey ? 1 : 0, s.IsMono ? 1 : 0));
        }
        catch (Exception e) { Console.Error.WriteLine($"{id}: {e.Message}"); }
        if (++done % 100 == 0) Console.WriteLine(done);
    }
}

async Task Sheets(string list, string outDir)
{
    Directory.CreateDirectory(outDir);
    const int Cell = 520, Caption = 54, PerSheet = 5, Gap = 8;
    var items = ReadList(list);
    var fmt = new CanvasTextFormat { FontFamily = "Microsoft YaHei UI", FontSize = 15, WordWrapping = CanvasWordWrapping.Wrap };
    using var values = new StreamWriter(Path.Combine(outDir, "values.tsv"));
    values.WriteLine("no\tid\texposure\tbrightness\thighlights\tshadows\tcontrast\tvibrance\twarmth\ttint\twhy");
    for (int sheet = 0; sheet * PerSheet < items.Count; sheet++)
    {
        var page = items.Skip(sheet * PerSheet).Take(PerSheet).ToList();
        int W = Cell * 2 + Gap * 3, H = page.Count * (Cell + Caption + Gap) + Gap;
        using var rt = new CanvasRenderTarget(device, W, H, 96);
        using (var ds = rt.CreateDrawingSession())
        {
            ds.Clear(Color.FromArgb(255, 32, 32, 32));
            for (int i = 0; i < page.Count; i++)
            {
                int no = sheet * PerSheet + i + 1;
                var (id, path, faces) = page[i];
                float top = Gap + i * (Cell + Caption + Gap);
                try
                {
                    var (px, pw, ph) = await Decode(path, 1024);
                    var (sp, sw, sh) = await Decode(path, 384);
                    var s = AutoEnhance.Measure(sp, sw, sh, faces);
                    var a = AutoEnhance.Suggest(s, out var notes);
                    string why = notes == AutoEnhanceNotes.None ? "" : notes.ToString();
                    using var bmp = CanvasBitmap.CreateFromBytes(device, px, pw, ph, DirectXPixelFormat.B8G8R8A8UIntNormalized);
                    double k = Math.Min((double)Cell / pw, (double)Cell / ph);
                    var dst = new Windows.Foundation.Rect(0, 0, pw * k, ph * k);
                    float ox = (float)((Cell - dst.Width) / 2), oy = (float)((Cell - dst.Height) / 2);
                    ds.DrawImage(bmp, new Windows.Foundation.Rect(Gap + ox, top + oy, dst.Width, dst.Height), new Windows.Foundation.Rect(0, 0, pw, ph));
                    var auto = EditPipeline.ApplyColor(bmp, new EditRecipe { Adjust = a }, device);
                    ds.DrawImage(auto, new Windows.Foundation.Rect(Gap * 2 + Cell + ox, top + oy, dst.Width, dst.Height), new Windows.Foundation.Rect(0, 0, pw, ph),
                        1, CanvasImageInterpolation.HighQualityCubic);
                    string v = Describe(a);
                    ds.DrawText($"{no}. 原图", Gap, top + Cell + 4, Colors.White, fmt);
                    ds.DrawText($"自动：{v}" + (why.Length > 0 ? $"（{why}）" : ""),
                        new Windows.Foundation.Rect(Gap * 2 + Cell, top + Cell + 4, Cell, Caption), Colors.White, fmt);
                    values.WriteLine(string.Join('\t', no, id, a.Exposure, a.Brightness, a.Highlights, a.Shadows, a.Contrast, a.Vibrance, a.Warmth, a.Tint, why));
                }
                catch (Exception e)
                {
                    ds.DrawText($"{no}. 读不了：{e.Message}", Gap, top + 10, Colors.OrangeRed, fmt);
                }
            }
        }
        await rt.SaveAsync(Path.Combine(outDir, $"sheet_{sheet + 1:00}.jpg"), CanvasBitmapFileFormat.Jpeg, 0.9f);
        Console.WriteLine($"sheet {sheet + 1}");
    }
}

static string Describe(Adjustments a)
{
    var parts = new List<string>();
    void Add(string name, double v) { if (Math.Abs(v) >= 0.005) parts.Add($"{name} {v * 100:+0;-0}"); }
    Add("曝光", a.Exposure); Add("亮度", a.Brightness); Add("高光", a.Highlights); Add("阴影", a.Shadows);
    Add("对比度", a.Contrast); Add("自然饱和度", a.Vibrance); Add("色温", a.Warmth); Add("色调", a.Tint);
    return parts.Count == 0 ? "不动" : string.Join("  ", parts);
}
