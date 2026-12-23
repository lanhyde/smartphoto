using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using SmartPhoto.Core.Cards;
using Windows.Foundation;
using Windows.UI;

namespace SmartPhoto.Imaging;

/// <summary>放进照片框的照片：已经按编辑配方渲染好的位图，<see cref="Focus"/> 是人脸的中心（0–1，没有就照片中心）。</summary>
public sealed record CardPhotoImage(CanvasBitmap Bitmap, (double X, double Y)? Focus);

/// <summary>预览时才画的东西：空框的提示、读不出来的框、选中的框。导出和打印不用（全是默认值）。</summary>
public sealed record CardDrawOptions(
    string? EmptyFrameText = null,
    string? FailedFrameText = null,
    IReadOnlySet<long>? FailedPhotos = null,
    string? SelectedFrameId = null,
    Color? SelectionColor = null,
    string? SelectedStickerId = null);

/// <summary>
/// 画贺卡（docs/design/greeting-cards.md 第 3、6 节）：背景、花纹、装饰、生肖图、照片、文字（横排 / 竖排）。
/// 全部按毫米画，外面给一个「毫米 → 目标坐标」的变换：编辑器预览、导出 PNG、打印都用这一个函数，看到的就是导出的。
/// 顺序：背景 → 装饰（照片下面的）→ 照片 → 装饰（<see cref="CardDecoration.Above"/> 的）→ 贴纸 → 文字。
/// </summary>
public static class CardRenderer
{
    /// <summary>生肖图从哪里来：(风格 ink / papercut, 名字 goat…) → 位图；找不到返回 null（不画）。</summary>
    public delegate CanvasBitmap? ZodiacSource(string style, string name);

    /// <summary>把整张卡按比例放进 <paramref name="target"/> 的正中（目标坐标，DIP 或像素都行）。</summary>
    public static Matrix3x2 Fit(CardTemplate template, Rect target)
    {
        double scale = Math.Min(target.Width / template.WidthMm, target.Height / template.HeightMm);
        double x = target.X + (target.Width - template.WidthMm * scale) / 2, y = target.Y + (target.Height - template.HeightMm * scale) / 2;
        return Matrix3x2.CreateScale((float)scale) * Matrix3x2.CreateTranslation((float)x, (float)y);
    }

    /// <param name="stickers">贴纸的图：<see cref="CardSticker.ImageKey"/> → 位图（直通透明度以外的都行，Win2D 的位图是预乘的）；没有就不画。</param>
    public static void Draw(CanvasDrawingSession ds, CardDocument doc, CardLanguage lang,
        Func<long, CardPhotoImage?> photos, ZodiacSource? zodiac, Matrix3x2 mmToTarget, CardDrawOptions? options = null,
        Func<string, CanvasBitmap?>? stickers = null)
    {
        var t = doc.Template;
        var old = ds.Transform;
        ds.Transform = mmToTarget * old;
        try
        {
            var paper = new Rect(0, 0, t.WidthMm, t.HeightMm);
            using (ds.CreateLayer(1f, paper))   // 出血的部分不画到纸外面
            {
                DrawBackground(ds, t, paper);
                foreach (var d in t.Decorations.Where(d => !d.Above)) DrawDecoration(ds, t, d, doc.Year, zodiac);
                foreach (var f in t.Photos) DrawFrame(ds, f, doc.PhotoIn(f.Id), photos, options);
                foreach (var d in t.Decorations.Where(d => d.Above)) DrawDecoration(ds, t, d, doc.Year, zodiac);
                foreach (var s in doc.State.Stickers) DrawSticker(ds, s, stickers?.Invoke(s.ImageKey));
                foreach (var box in t.Texts) DrawText(ds, box, doc.TextFor(box.Id, lang));
            }
            // 选中的贴纸：虚线框和右下角的把手（伸出纸外也画）
            if (options?.SelectedStickerId is { } sid && doc.Sticker(sid) is { } sel)
                DrawStickerSelection(ds, sel, options.SelectionColor ?? Colors(0xFF0078D4), mmToTarget);
        }
        finally { ds.Transform = old; }
    }

    /// <summary>
    /// 导出：按 <paramref name="dpi"/> 渲染成位图（明信片 300 dpi = 1181×1748），位图记着 dpi（存 PNG 时写进去，别的程序按 100×148 mm 打印）。
    /// </summary>
    public static CanvasRenderTarget Render(CanvasDevice device, CardDocument doc, CardLanguage lang,
        Func<long, CardPhotoImage?> photos, ZodiacSource? zodiac, double dpi = CardLayout.ExportDpi,
        Func<string, CanvasBitmap?>? stickers = null)
    {
        var (w, h) = CardLayout.PixelSize(doc.Template, dpi);
        float dw = (float)(w * 96 / dpi), dh = (float)(h * 96 / dpi);
        var rt = new CanvasRenderTarget(device, dw, dh, (float)dpi);
        using var ds = rt.CreateDrawingSession();
        ds.Clear(Colors(0xFFFFFFFF));
        Draw(ds, doc, lang, photos, zodiac, Fit(doc.Template, new Rect(0, 0, dw, dh)), stickers: stickers);
        return rt;
    }

    /// <summary>
    /// 打印：按 <see cref="CardPrintLayout.Place"/> 算好的位置把贺卡画在纸上（坐标是纸的 DIP），转 90° 的顺时针转；
    /// 普通纸上试印时在四个角外面画裁切线。
    /// </summary>
    public static void DrawOnPage(CanvasDrawingSession ds, CardDocument doc, CardLanguage lang,
        Func<long, CardPhotoImage?> photos, ZodiacSource? zodiac, CardPrintPlacement p) =>
        DrawOnPage(ds, doc.Template, p, m => Draw(ds, doc, lang, photos, zodiac, m));

    /// <summary>
    /// 打印用：把已经渲染好的整张贺卡（<see cref="Render"/> 出来的 300 dpi 位图）画到纸上。
    /// 交给打印机的只有一张图：打印对话框改选项时预览马上重画，打印任务也小（逐个画图层、裁切、文字时
    /// 打印驱动要一块一块地栅格化，彩色喷墨打印机处理得很慢）。
    /// </summary>
    public static void DrawOnPage(CanvasDrawingSession ds, CardTemplate template, CanvasBitmap card, CardPrintPlacement p) =>
        DrawBitmapOnPage(ds, template.WidthMm, template.HeightMm, card, p);

    /// <summary>把一张已经渲染好的图（<paramref name="widthMm"/>×<paramref name="heightMm"/> 毫米大小）按摆法画到纸上（宛名面也用）。</summary>
    public static void DrawBitmapOnPage(CanvasDrawingSession ds, double widthMm, double heightMm, CanvasBitmap card, CardPrintPlacement p) =>
        DrawOnPage(ds, widthMm, heightMm, p, m =>
        {
            var old = ds.Transform;
            ds.Transform = m * old;
            try
            {
                ds.DrawImage(card, new Rect(0, 0, widthMm, heightMm), new Rect(new Point(0, 0), card.Size),
                    1f, CanvasImageInterpolation.HighQualityCubic);
            }
            finally { ds.Transform = old; }
        });

    private static void DrawOnPage(CanvasDrawingSession ds, CardTemplate t, CardPrintPlacement p, Action<Matrix3x2> drawCard) =>
        DrawOnPage(ds, t.WidthMm, t.HeightMm, p, drawCard);

    private static void DrawOnPage(CanvasDrawingSession ds, double widthMm, double heightMm, CardPrintPlacement p, Action<Matrix3x2> drawCard)
    {
        Matrix3x2 m;
        if (p.Rotated)
        {
            // 毫米 (x, y) → 转 90° 后 (-y, x)，再挪到矩形里：贺卡的上边在右边
            float s = (float)(p.Width / heightMm);
            m = Matrix3x2.CreateScale(s) * Matrix3x2.CreateRotation(MathF.PI / 2)
                * Matrix3x2.CreateTranslation((float)(p.X + heightMm * s), (float)p.Y);
        }
        else
        {
            float s = (float)(p.Width / widthMm);
            m = Matrix3x2.CreateScale(s) * Matrix3x2.CreateTranslation((float)p.X, (float)p.Y);
        }
        drawCard(m);
        if (!p.CropMarks) return;
        float gap = (float)CardPrintLayout.MmToDip(CardPrintLayout.CropMarkGapMm), len = (float)CardPrintLayout.MmToDip(CardPrintLayout.CropMarkLengthMm);
        float stroke = (float)CardPrintLayout.MmToDip(0.2);
        var color = Colors(0xFF606060);
        float l = (float)p.X, r = (float)(p.X + p.Width), top = (float)p.Y, b = (float)(p.Y + p.Height);
        foreach (var x in new[] { l, r })
            foreach (var y in new[] { top, b })
            {
                float sx = x == l ? -1 : 1, sy = y == top ? -1 : 1;
                ds.DrawLine(x + sx * gap, y, x + sx * (gap + len), y, color, stroke);   // 横的
                ds.DrawLine(x, y + sy * gap, x, y + sy * (gap + len), color, stroke);   // 竖的
            }
    }

    // ---------------- 背景和装饰 ----------------

    private static void DrawBackground(CanvasDrawingSession ds, CardTemplate t, Rect paper)
    {
        if (t.Background.Color2 is { } c2)
        {
            using var brush = new CanvasLinearGradientBrush(ds, Colors(t.Background.Color), Colors(c2))
            {
                StartPoint = new Vector2(0, 0), EndPoint = new Vector2(0, (float)t.HeightMm),
            };
            ds.FillRectangle(paper, brush);
        }
        else ds.FillRectangle(paper, Colors(t.Background.Color));
    }

    private static void DrawDecoration(CanvasDrawingSession ds, CardTemplate t, CardDecoration d, int year, ZodiacSource? zodiac)
    {
        var r = ToRect(d.Rect);
        var color = Colors(d.Color);
        float stroke = (float)d.StrokeMm;
        switch (d.Kind)
        {
            case CardDecorationKind.Line:
                using (var style = new CanvasStrokeStyle { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round })
                    ds.DrawLine((float)d.Rect.X, (float)d.Rect.Y, (float)d.Rect.Right, (float)d.Rect.Bottom, color, stroke, style);
                break;
            case CardDecorationKind.Rect:
                if (stroke > 0) ds.DrawRectangle(Deflate(r, stroke / 2), color, stroke); else ds.FillRectangle(r, color);
                break;
            case CardDecorationKind.Ellipse:
                {
                    var c = new Vector2((float)(r.X + r.Width / 2), (float)(r.Y + r.Height / 2));
                    float rx = (float)r.Width / 2, ry = (float)r.Height / 2;
                    if (stroke > 0) ds.DrawEllipse(c, rx - stroke / 2, ry - stroke / 2, color, stroke); else ds.FillEllipse(c, rx, ry, color);
                    break;
                }
            case CardDecorationKind.Seal:
                DrawSeal(ds, d, r, color);
                break;
            case CardDecorationKind.Pattern:
                using (ds.CreateLayer(1f, r))
                    DrawPattern(ds, d.Pattern, r, (float)d.ScaleMm, color, Colors(t.Background.Color));
                break;
            case CardDecorationKind.Zodiac:
                if (zodiac?.Invoke(d.Style ?? "ink", CardZodiac.NameOf(year)) is { } bmp)
                {
                    // 按比例放进框的正中
                    var size = bmp.Size;
                    double s = Math.Min(r.Width / size.Width, r.Height / size.Height);
                    double w = size.Width * s, h = size.Height * s;
                    ds.DrawImage(bmp, new Rect(r.X + (r.Width - w) / 2, r.Y + (r.Height - h) / 2, w, h), new Rect(0, 0, size.Width, size.Height),
                        1f, CanvasImageInterpolation.HighQualityCubic);
                }
                break;
        }
    }

    /// <summary>印章：圆角方块填满颜色，中间一个白字（或者 strokeMm &gt; 0 时只画框，字用同一个颜色）。</summary>
    private static void DrawSeal(CanvasDrawingSession ds, CardDecoration d, Rect r, Color color)
    {
        float corner = (float)Math.Min(r.Width, r.Height) * 0.16f;
        float stroke = (float)d.StrokeMm;
        Color textColor;
        if (stroke > 0)
        {
            ds.DrawRoundedRectangle(Deflate(r, stroke / 2), corner, corner, color, stroke);
            textColor = color;
        }
        else
        {
            ds.FillRoundedRectangle(r, corner, corner, color);
            textColor = Colors(0xFFFFFFFF);
        }
        using var fmt = new CanvasTextFormat
        {
            FontFamily = d.Font ?? "Yu Mincho",
            FontSize = (float)(Math.Min(r.Width, r.Height) * 0.66),
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap,
            FontWeight = new Windows.UI.Text.FontWeight { Weight = 700 },
        };
        ds.DrawText(d.Text ?? "", r, textColor, fmt);
    }

    /// <summary>在 r 里铺花纹；s 是花纹的大小（毫米），fill 是背景色（青海波一排盖住一排要用）。</summary>
    private static void DrawPattern(CanvasDrawingSession ds, CardPatternKind kind, Rect r, float s, Color color, Color fill)
    {
        float x0 = (float)r.X, y0 = (float)r.Y, x1 = (float)r.Right, y1 = (float)r.Bottom;
        switch (kind)
        {
            case CardPatternKind.Seigaiha:
                {
                    // 一排排半圆叠起来：每个是 3 个同心圆，下一排错开半个、往下半个半径
                    float line = s * 0.07f;
                    for (int row = 0; ; row++)
                    {
                        float cy = y0 + row * s * 0.5f;
                        if (cy - s > y1) break;
                        float offset = row % 2 == 0 ? 0 : s;
                        for (float cx = x0 - s + offset; cx < x1 + s; cx += 2 * s)
                        {
                            ds.FillCircle(cx, cy, s, fill);
                            for (int k = 1; k <= 3; k++) ds.DrawCircle(cx, cy, s * k / 3.3f, color, line);
                        }
                    }
                    break;
                }
            case CardPatternKind.Dots:
                {
                    float rad = s * 0.16f;
                    int row = 0;
                    for (float y = y0 + s / 2; y < y1 + s; y += s * 0.866f, row++)
                        for (float x = x0 + (row % 2 == 0 ? s / 2 : 0); x < x1 + s; x += s)
                            ds.FillCircle(x, y, rad, color);
                    break;
                }
            case CardPatternKind.Stripes:
                {
                    float w = s * 0.28f, h = y1 - y0;
                    for (float x = x0 - h; x < x1 + s; x += s) ds.DrawLine(x, y1, x + h, y0, color, w);
                    break;
                }
            case CardPatternKind.Asanoha:
                {
                    // 麻の葉：等边三角形铺满，每个三角形画三边和中心到三个角的线
                    float h = s * 0.8660254f, line = s * 0.035f;
                    int row = 0;
                    for (float y = y0 - h; y < y1 + h; y += h, row++)
                    {
                        float shift = row % 2 == 0 ? 0 : s / 2;
                        for (float x = x0 - s + shift; x < x1 + s; x += s)
                        {
                            Triangle(ds, new(x, y + h), new(x + s / 2, y), new(x + s, y + h), color, line);   // 尖朝上
                            Triangle(ds, new(x + s / 2, y), new(x + s * 1.5f, y), new(x + s, y + h), color, line);   // 尖朝下
                        }
                    }
                    break;
                }
        }
    }

    private static void Triangle(CanvasDrawingSession ds, Vector2 a, Vector2 b, Vector2 c, Color color, float line)
    {
        var m = (a + b + c) / 3;
        ds.DrawLine(a, b, color, line);
        ds.DrawLine(b, c, color, line);
        ds.DrawLine(c, a, color, line);
        ds.DrawLine(m, a, color, line);
        ds.DrawLine(m, b, color, line);
        ds.DrawLine(m, c, color, line);
    }

    // ---------------- 照片 ----------------

    private static void DrawFrame(CanvasDrawingSession ds, CardPhotoFrame f, CardFramePhoto? fp,
        Func<long, CardPhotoImage?> photos, CardDrawOptions? options)
    {
        var outer = ToRect(f.Rect);
        float corner = (float)f.CornerMm, border = (float)f.BorderMm;
        if (border > 0) ds.FillRoundedRectangle(outer, corner, corner, Colors(f.BorderColor));
        var inner = Deflate(outer, border);
        float ic = Math.Max(0, corner - border);
        using var clip = CanvasGeometry.CreateRoundedRectangle(ds, inner, ic, ic);

        var image = fp is null ? null : photos(fp.PhotoId);
        bool failed = fp is not null && (options?.FailedPhotos?.Contains(fp.PhotoId) ?? false);
        if (image is not null && !failed)
        {
            var size = image.Bitmap.Size;
            var placement = fp!.Placement ?? CardLayout.Default(size.Width, size.Height, inner.Width, inner.Height, image.Focus);
            var crop = CardLayout.Crop(placement, size.Width, size.Height, inner.Width, inner.Height);
            using (ds.CreateLayer(1f, clip))
                ds.DrawImage(image.Bitmap, inner, new Rect(crop.X, crop.Y, crop.Width, crop.Height), 1f, CanvasImageInterpolation.HighQualityCubic);
        }
        else if (options is not null)
        {
            // 预览里：空框 / 读不出来的框
            ds.FillGeometry(clip, Colors(0xFFE9E5DD));
            var text = failed || (fp is not null && image is null) ? options.FailedFrameText : options.EmptyFrameText;
            if (!string.IsNullOrEmpty(text))
            {
                using var fmt = new CanvasTextFormat
                {
                    FontFamily = "Yu Gothic UI", FontSize = (float)Math.Clamp(Math.Min(inner.Width, inner.Height) / 8, 2.5, 5),
                    HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center,
                };
                ds.DrawText(text, inner, Colors(0xFF8A8478), fmt);
            }
        }
        if (options?.SelectedFrameId == f.Id)
            ds.DrawRoundedRectangle(Deflate(outer, -0.4f), corner + 0.4f, corner + 0.4f, options.SelectionColor ?? Colors(0xFF0078D4), 0.8f);
    }

    // ---------------- 贴纸 ----------------

    private static void DrawSticker(CanvasDrawingSession ds, CardSticker s, CanvasBitmap? bitmap)
    {
        if (bitmap is null) return;
        var old = ds.Transform;
        ds.Transform = Matrix3x2.CreateRotation((float)(s.RotationDeg * Math.PI / 180)) * Matrix3x2.CreateTranslation((float)s.CenterX, (float)s.CenterY) * old;
        try
        {
            ds.DrawImage(bitmap, new Rect(-s.WidthMm / 2, -s.HeightMm / 2, s.WidthMm, s.HeightMm),
                new Rect(new Point(0, 0), bitmap.Size), 1f, CanvasImageInterpolation.HighQualityCubic);
        }
        finally { ds.Transform = old; }
    }

    /// <summary>把手的半径（屏幕上的 DIP）。</summary>
    public const float StickerHandleDip = 7;

    private static void DrawStickerSelection(CanvasDrawingSession ds, CardSticker s, Color color, Matrix3x2 mmToTarget)
    {
        float px = new Vector2(mmToTarget.M11, mmToTarget.M12).Length();   // 1 毫米多少目标单位
        if (px <= 0) return;
        // 进来时 ds.Transform 已经是「毫米 → 目标」
        var old = ds.Transform;
        ds.Transform = Matrix3x2.CreateRotation((float)(s.RotationDeg * Math.PI / 180)) * Matrix3x2.CreateTranslation((float)s.CenterX, (float)s.CenterY) * old;
        try
        {
            float w = (float)s.WidthMm, h = (float)s.HeightMm, line = 1.5f / px, r = StickerHandleDip / px;
            using var dash = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
            ds.DrawRectangle(-w / 2, -h / 2, w, h, Colors(0xA0000000), line * 2);
            ds.DrawRectangle(-w / 2, -h / 2, w, h, color, line, dash);
            ds.FillCircle(w / 2, h / 2, r, Colors(0xFFFFFFFF));
            ds.DrawCircle(w / 2, h / 2, r, color, line * 1.5f);
        }
        finally { ds.Transform = old; }
    }

    // ---------------- 文字 ----------------

    /// <summary>同一段文字在同一个框里缩到多大，算过就记住（预览每次重画不用再二分一遍）。</summary>
    private static readonly ConcurrentDictionary<(CardTextBox Box, string Text), double> s_fitted = new();

    private static void DrawText(CanvasDrawingSession ds, CardTextBox box, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        using var layout = LayoutText(ds, box, text, out _);
        var r = ToRect(box.Rect);
        ds.DrawTextLayout(layout, (float)r.X, (float)r.Y, Colors(box.Color));
    }

    /// <summary>排好版的文字（字号已经缩到放得下）；<paramref name="fits"/> 是缩到最小还放不下时 false（编辑器提示「文字太长」）。</summary>
    public static CanvasTextLayout LayoutText(ICanvasResourceCreator rc, CardTextBox box, string text, out bool fits)
    {
        if (s_fitted.Count > 500) s_fitted.Clear();
        bool ok = true;
        double pt = s_fitted.GetOrAdd((box, text), key =>
        {
            // 先找每一行（竖排是每一列）都不用折的字号：句子中间折开、一个字掉到下一列很难看；
            // 字号范围里找不到，再退一步允许折行
            int paragraphs = key.Text.Split('\n').Length;
            var (whole, wholeFits) = CardLayout.FitFontSize(key.Box.MinPt, key.Box.MaxPt, p =>
            {
                using var l = Build(rc, key.Box, key.Text, p);
                return Fits(l, key.Box) && l.LineMetrics.Length <= paragraphs;
            });
            if (wholeFits) return whole;
            var (size, f) = CardLayout.FitFontSize(key.Box.MinPt, key.Box.MaxPt, p =>
            {
                using var l = Build(rc, key.Box, key.Text, p);
                return Fits(l, key.Box);
            });
            ok = f;
            return size;
        });
        var layout = Build(rc, box, text, pt);
        fits = ok && Fits(layout, box);
        return layout;
    }

    private static bool Fits(CanvasTextLayout l, CardTextBox box)
    {
        var b = l.LayoutBounds;
        const double eps = 0.01;   // 毫米
        return b.Width <= box.Rect.Width + eps && b.Height <= box.Rect.Height + eps;
    }

    private static CanvasTextLayout Build(ICanvasResourceCreator rc, CardTextBox box, string text, double pt)
    {
        var align = box.Align switch
        {
            CardTextAlign.Center => CanvasHorizontalAlignment.Center,
            CardTextAlign.End => CanvasHorizontalAlignment.Right,
            _ => CanvasHorizontalAlignment.Left,
        };
        using var fmt = new CanvasTextFormat
        {
            FontFamily = box.Font,
            FontSize = (float)CardLayout.PtToMm(pt),
            FontWeight = box.Bold ? new Windows.UI.Text.FontWeight { Weight = 700 } : new Windows.UI.Text.FontWeight { Weight = 400 },
            // 竖排：从上到下、从右往左；HorizontalAlignment 是沿着读的方向（竖排时是上 / 中 / 下）
            Direction = box.Vertical ? CanvasTextDirection.TopToBottomThenRightToLeft : CanvasTextDirection.LeftToRightThenTopToBottom,
            VerticalGlyphOrientation = box.Vertical && box.StackedDigits ? CanvasVerticalGlyphOrientation.Stacked : CanvasVerticalGlyphOrientation.Default,
            HorizontalAlignment = align,
            // 按 Unicode 的规则换行：「、」「。」不会跑到行首（第 0 步试过，按字符换行会）
            WordWrapping = CanvasWordWrapping.Wrap,
        };
        return new CanvasTextLayout(rc, text, fmt, (float)box.Rect.Width, (float)box.Rect.Height);
    }

    // ---------------- 小工具 ----------------

    private static Rect ToRect(CardRect r) => new(r.X, r.Y, Math.Max(0, r.Width), Math.Max(0, r.Height));

    private static Rect Deflate(Rect r, float by) =>
        new(r.X + by, r.Y + by, Math.Max(0, r.Width - 2 * by), Math.Max(0, r.Height - 2 * by));

    private static Color Colors(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
