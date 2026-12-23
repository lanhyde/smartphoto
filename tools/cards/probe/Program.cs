// 贺卡第 0 步的试做（docs/design/greeting-cards.md 第 11 节）。只画生成的内容，不读图库。
//
// CardProbe text <输出文件夹>
//   列出系统里的日文 / 中文字体，画一张 1181×1748（明信片 300 dpi）的测试卡：
//   竖排的贺词（标点、长音、数字、括号）、横排对照、青海波花纹、水引线 → card-text.png；结果写进 text.log
// CardProbe print <输出文件夹>
//   开一个小窗口，用 PrintManagerInterop 打开系统打印对话框，CanvasPrintDocument 提供预览和打印内容；
//   每次纸张变化记下纸张大小和可打印区域 → print.log
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Printing;
using Microsoft.Graphics.Canvas.Text;
using Windows.Graphics.Printing;
using Color = Windows.UI.Color;

internal static class Program
{
    const float W = 1181, H = 1748;   // 100×148 mm @ 300 dpi
    static string s_out = "";
    static void Log(string file, string line)
    {
        File.AppendAllText(Path.Combine(s_out, file), line + "\n");
    }

    [STAThread]
    static int Main(string[] args)
    {
        s_out = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(s_out);
        if (args[0] == "text") { TextProbe(); return 0; }
        if (args[0] == "print") { PrintProbe(); return 0; }
        return 2;
    }

    // ---------------- 竖排 ----------------

    static void TextProbe()
    {
        var families = CanvasTextFormat.GetSystemFontFamilies(["ja-JP", "zh-CN"]);
        foreach (var f in families.Where(f => f.Contains("Yu ") || f.Contains("Mincho") || f.Contains("Gothic") || f.Contains("YaHei")
                                              || f.Contains("Meiryo") || f.Contains("SimSun") || f.Contains("游") || f.Contains("UD ")))
            Log("text.log", "font " + f);

        var device = CanvasDevice.GetSharedDevice();
        using var rt = new CanvasRenderTarget(device, W, H, 96);
        using (var ds = rt.CreateDrawingSession())
        {
            ds.Clear(Color.FromArgb(255, 252, 249, 242));
            Seigaiha(ds, new Windows.Foundation.Rect(0, 1300, W, 448), 70, Color.FromArgb(255, 222, 232, 240));
            // 水引线
            ds.DrawLine(80, 1260, W - 80, 1260, Color.FromArgb(255, 200, 30, 40), 6);

            float x = W - 120;
            foreach (var (font, size, text) in new[]
            {
                ("Yu Mincho", 150f, "謹賀新年"),
                ("Yu Mincho", 56f, "明けましておめでとうございます。本年も、どうぞ「よろしく」お願いいたします。"),
                ("Yu Gothic", 56f, "ラーメン・コーヒー（二〇二七年）2027年 令和9年 1月1日"),
                ("Microsoft YaHei", 56f, "新年快乐，万事如意！「羊年」——2027"),
                ("Yu Gothic|stacked", 56f, "2027年 令和9年 1月1日 ABC"),
            })
            {
                var fmt = new CanvasTextFormat
                {
                    FontFamily = font.Split('|')[0], FontSize = size,
                    VerticalGlyphOrientation = font.EndsWith("|stacked") ? CanvasVerticalGlyphOrientation.Stacked : CanvasVerticalGlyphOrientation.Default,
                    Direction = CanvasTextDirection.TopToBottomThenRightToLeft,
                    WordWrapping = CanvasWordWrapping.Character,
                };
                using var layout = new CanvasTextLayout(ds, text, fmt, 1000, 1080);   // 竖排时 width = 列方向的总宽，height = 每列长度
                var b = layout.LayoutBounds;
                Log("text.log", $"{font} {size}: layout {b.Width:0}x{b.Height:0} lines={layout.LineMetrics.Length}");
                Log("text.log", $"   bounds x={b.X:0} y={b.Y:0}");
                // 竖排从布局框的右边开始往左排：框的右边对准 x
                var origin = new Vector2(x - 1000, 80);
                ds.DrawTextLayout(layout, origin, Color.FromArgb(255, 30, 30, 30));
                ds.DrawRectangle(new Windows.Foundation.Rect(origin.X + b.X, origin.Y + b.Y, b.Width, b.Height), Color.FromArgb(80, 255, 0, 0));
                x -= (float)b.Width + 40;
            }

            // 横排对照
            var h = new CanvasTextFormat { FontFamily = "Yu Gothic", FontSize = 40 };
            ds.DrawText("横排：本年もよろしくお願いいたします　2027", 80, 1180, Color.FromArgb(255, 60, 60, 60), h);
        }
        var path = Path.Combine(s_out, "card-text.png");
        rt.SaveAsync(path).AsTask().GetAwaiter().GetResult();
        Log("text.log", "saved " + path);
    }

    /// <summary>青海波：一排排同心圆弧，下一排错开半个。</summary>
    static void Seigaiha(CanvasDrawingSession ds, Windows.Foundation.Rect area, float r, Color line)
    {
        using var layer = ds.CreateLayer(1f, area);
        for (int row = 0; ; row++)
        {
            float cy = (float)area.Y + row * r * 0.5f;
            if (cy - r > area.Bottom) break;
            float offset = row % 2 == 0 ? 0 : r;
            for (float cx = (float)area.X - r + offset; cx < area.Right + r; cx += 2 * r)
            {
                ds.FillCircle(cx, cy, r, Color.FromArgb(255, 252, 249, 242));
                for (int k = 1; k <= 3; k++) ds.DrawCircle(cx, cy, r * k / 3.2f, line, 3);
            }
        }
    }

    // ---------------- 打印 ----------------

    static void PrintProbe()
    {
        System.Windows.Forms.Application.EnableVisualStyles();
        var form = new System.Windows.Forms.Form { Text = "CardProbe 打印", Width = 420, Height = 160 };
        var button = new System.Windows.Forms.Button { Text = "打印…", Dock = System.Windows.Forms.DockStyle.Fill };
        form.Controls.Add(button);
        CanvasPrintDocument? doc = null;
        var hwnd = IntPtr.Zero;

        form.Shown += (_, _) =>
        {
            hwnd = form.Handle;
            // 和应用里一样：UI 线程上有 Windows App SDK 的 DispatcherQueue，CanvasPrintDocument 在 UI 线程上建
            s_queue = Microsoft.UI.Dispatching.DispatcherQueueController.CreateOnCurrentThread();
            var manager = PrintManagerInterop.GetForWindow(hwnd);
            manager.PrintTaskRequested += (_, e) =>
            {
                Log("print.log", "PrintTaskRequested");
                var task = e.Request.CreatePrintTask("SmartPhoto 贺卡试印", src =>
                {
                    Log("print.log", $"source requested on thread {Environment.CurrentManagedThreadId}");
                    src.SetSource(doc);
                });
                task.Options.MediaSize = PrintMediaSize.JapanHagakiPostcard;
                task.Options.Orientation = PrintOrientation.Portrait;
                task.Options.Bordering = PrintBordering.Borderless;
                // 「纸张大小」放到对话框第一页（默认要点「更多设置」才看得到）
                task.Options.DisplayedOptions.Add(StandardPrintTaskOptions.MediaSize);
                Log("print.log", $"requested media={task.Options.MediaSize} bordering={task.Options.Bordering} displayed={string.Join(",", task.Options.DisplayedOptions)}");
                task.Completed += (_, c) => Log("print.log", "Completed " + c.Completion);
            };
        };
        button.Click += async (_, _) =>
        {
            // 每次打印用新的 CanvasPrintDocument（同一个第二次用不会再有回调），在 UI 线程上建
            try { doc = CreateDocument(); Log("print.log", $"document created on thread {Environment.CurrentManagedThreadId}"); }
            catch (Exception ex) { Log("print.log", "CreateDocument failed: " + ex); }
            try { Log("print.log", "ShowPrintUI " + await PrintManagerInterop.ShowPrintUIForWindowAsync(hwnd)); }
            catch (Exception ex) { Log("print.log", "ShowPrintUI failed: " + ex); }
        };
        System.Windows.Forms.Application.Run(form);
    }

    static Microsoft.UI.Dispatching.DispatcherQueueController? s_queue;

    static CanvasPrintDocument CreateDocument()
    {
                    var doc = new CanvasPrintDocument();
                    doc.PrintTaskOptionsChanged += (d, a) =>
                    {
                        var page = a.PrintTaskOptions.GetPageDescription(1);
                        Log("print.log", $"options (thread {Environment.CurrentManagedThreadId}): page {page.PageSize.Width:0.#}x{page.PageSize.Height:0.#} DIP " +
                                         $"({page.PageSize.Width / 96 * 25.4:0.#}x{page.PageSize.Height / 96 * 25.4:0.#} mm) " +
                                         $"imageable {page.ImageableRect} dpi {page.DpiX}x{page.DpiY}");
                        d.SetPageCount(1);
                        d.InvalidatePreview();
                    };
                    doc.Preview += (d, a) =>
                    {
                        var page = a.PrintTaskOptions.GetPageDescription(1);
                        Draw(a.DrawingSession, page);
                    };
                    doc.Print += (d, a) =>
                    {
                        var page = a.PrintTaskOptions.GetPageDescription(1);
                        Log("print.log", $"Print: page {page.PageSize} imageable {page.ImageableRect} dpi {page.DpiX}");
                        using var ds = a.CreateDrawingSession();
                        Draw(ds, page);
                    };
                    return doc;
    }

    /// <summary>按纸张大小画测试卡：可打印区域画框，贺卡按 100:148 放进可打印区域里。</summary>
    static void Draw(CanvasDrawingSession ds, PrintPageDescription page)
    {
        var size = page.PageSize;
        var im = page.ImageableRect;
        ds.Clear(Color.FromArgb(255, 255, 255, 255));
        ds.DrawRectangle(im, Color.FromArgb(255, 0, 160, 255), 1);
        double scale = Math.Min(im.Width / 100.0, im.Height / 148.0);
        double cw = 100 * scale, ch = 148 * scale;
        var card = new Windows.Foundation.Rect(im.X + (im.Width - cw) / 2, im.Y + (im.Height - ch) / 2, cw, ch);
        ds.FillRectangle(card, Color.FromArgb(255, 252, 240, 230));
        ds.DrawRectangle(card, Color.FromArgb(255, 200, 30, 40), 2);
        var fmt = new CanvasTextFormat { FontFamily = "Yu Mincho", FontSize = (float)(ch / 8), Direction = CanvasTextDirection.TopToBottomThenRightToLeft };
        ds.DrawText("謹賀新年", new Vector2((float)(card.Right - ch / 6), (float)(card.Y + ch / 16)), Color.FromArgb(255, 30, 30, 30), fmt);
        var small = new CanvasTextFormat { FontFamily = "Yu Gothic", FontSize = 10 };
        ds.DrawText($"page {size.Width:0}x{size.Height:0} DIP, imageable {im.X:0},{im.Y:0} {im.Width:0}x{im.Height:0}", (float)card.X + 6, (float)card.Bottom - 20, Color.FromArgb(255, 60, 60, 60), small);
    }
}
