using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using SmartPhoto.Core.Cards;
using Windows.Foundation;
using Windows.UI;

namespace SmartPhoto.Imaging;

/// <summary>宛名面怎么画：预览时画格子和邮票框；数字要不要换成汉数字；字体；印不印寄件人。</summary>
/// <param name="GuideColor">格子的颜色（null = 模板里的红色；A4 试印时用灰色，不费彩色墨）。</param>
public sealed record AddressDrawOptions(bool Guides = false, bool KanjiDigits = true, string Font = "Yu Mincho", bool PrintSender = true, uint? GuideColor = null);

/// <summary>排完的结果：每块字缩到多大、放不放得下（缩到最小还放不下时 false，界面提示「地址太长」）。</summary>
public sealed record AddressFit(double AddressPt, bool AddressFits, double NamePt, bool NameFits, double SenderPt, bool SenderFits)
{
    public bool AllFit => AddressFits && NameFits && SenderFits;
}

/// <summary>
/// 画宛名面（docs/design/card-address.md 第 3 节）。全部按毫米画，外面给「毫米 → 目标坐标」的变换（和 <see cref="CardRenderer"/> 一样）。
/// 竖排自己一列一列地排：普通的字交给 DirectWrite 竖排（小的假名、「ー」「―」、括号它会换成竖排的字形），
/// 縦中横（两位数）横着画进一格。字号在模板的范围里找放得下的最大一档（先找地址不用折的，找不到再允许折成几列）。
/// </summary>
public static class AddressRenderer
{
    /// <summary>宛名面导出 / 打印的分辨率：只有黑字，按 600 dpi 渲染（字边清楚）。</summary>
    public const double PrintDpi = 600;

    private const double ColumnPitch = 1.55;   // 地址列距 = 字号 × 这个
    private const double NamePitch = 1.45;     // 连名的列距
    private const double NameGap = 0.5;        // 姓和名、名和敬称之间空多少（字号的倍数）
    private const double Address2Indent = 2;   // 地址 2 往下错开几个字
    private const double OrgIndent = 1;        // 公司名、部门往下错开几个字

    public static AddressFit Draw(CanvasDrawingSession ds, AddressTemplate t, AddressEntry recipient, AddressEntry? sender,
        AddressDrawOptions o, Matrix3x2 mmToTarget)
    {
        var old = ds.Transform;
        ds.Transform = mmToTarget * old;
        try
        {
            var black = Color.FromArgb(255, 20, 20, 20);
            if (o.Guides) DrawGuides(ds, t, o.GuideColor ?? t.GuideColor);
            DrawZip(ds, t.Zip, AddressLayout.ZipDigits(recipient.Zip), t.DigitFont, black);
            var names = AddressLayout.ArrangeNames(recipient);
            var (addrPt, addrOk) = DrawAddress(ds, t.Address, recipient, names, o, black);
            var (namePt, nameOk) = DrawNames(ds, t.Recipient, names, o, black, honorifics: true);
            double senderPt = 0;
            bool senderOk = true;
            if (o.PrintSender && sender is not null)
            {
                DrawZip(ds, t.SenderZip, AddressLayout.ZipDigits(sender.Zip), t.DigitFont, black);
                var sNames = AddressLayout.ArrangeNames(sender);
                var (sp, sok) = DrawAddress(ds, t.SenderAddress, sender, sNames, o, black, orgColumns: false);
                var (np, nok) = DrawNames(ds, t.SenderName, sNames, o, black, honorifics: false, bottom: true);
                senderPt = sp;
                senderOk = sok && nok;
                _ = np;
            }
            return new AddressFit(addrPt, addrOk, namePt, nameOk, senderPt, senderOk);
        }
        finally { ds.Transform = old; }
    }

    /// <summary>按 <paramref name="dpi"/> 渲染成一张白底的图（打印、检查工具用）。</summary>
    public static CanvasRenderTarget Render(CanvasDevice device, AddressTemplate t, AddressEntry recipient, AddressEntry? sender,
        AddressDrawOptions o, out AddressFit fit, double dpi = PrintDpi)
    {
        float dw = (float)(AddressTemplate.WidthMm / 25.4 * 96), dh = (float)(AddressTemplate.HeightMm / 25.4 * 96);
        var rt = new CanvasRenderTarget(device, dw, dh, (float)dpi);
        using var ds = rt.CreateDrawingSession();
        ds.Clear(Color.FromArgb(255, 255, 255, 255));
        fit = Draw(ds, t, recipient, sender, o, Matrix3x2.CreateScale((float)(96 / 25.4)));
        return rt;
    }

    // ---------------- 格子 ----------------

    private static void DrawGuides(CanvasDrawingSession ds, AddressTemplate t, uint color)
    {
        var c = Colors(color);
        float line = 0.3f;
        foreach (var boxes in new[] { t.Zip, t.SenderZip })
        {
            foreach (var x in boxes.X)
                ds.DrawRectangle((float)x, (float)boxes.Top, (float)boxes.Width, (float)boxes.Height, c, line);
        }
        // 收件人格子前 3 格和后 4 格之间的短横线（明信片上印着的）
        var z = t.Zip;
        if (z.X.Count == 7)
        {
            float mid = (float)((z.X[2] + z.Width + z.X[3]) / 2), y = (float)(z.Top + z.Height / 2);
            ds.DrawLine(mid - 0.6f, y, mid + 0.6f, y, c, line);
        }
        if (t.Stamp.Width > 0)
        {
            using var style = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
            ds.DrawRectangle((float)t.Stamp.X, (float)t.Stamp.Y, (float)t.Stamp.Width, (float)t.Stamp.Height, Color.FromArgb(255, 190, 190, 190), 0.25f, style);
        }
    }

    private static void DrawZip(CanvasDrawingSession ds, AddressZipBoxes boxes, string? digits, string font, Color color)
    {
        if (digits is null || boxes.X.Count != 7) return;
        using var fmt = new CanvasTextFormat
        {
            FontFamily = font,
            FontSize = (float)CardLayout.PtToMm(boxes.DigitPt),
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };
        for (int i = 0; i < 7; i++)
            ds.DrawText(digits[i].ToString(), new Rect(boxes.X[i], boxes.Top, boxes.Width, boxes.Height), color, fmt);
    }

    // ---------------- 地址 ----------------

    private sealed record Column(string Text, double Indent);

    /// <summary>地址（和公司名、部门）：从区域右边往左一列一列，上端对齐（地址 2、公司名往下错开）。</summary>
    private static (double Pt, bool Fits) DrawAddress(CanvasDrawingSession ds, AddressTextArea area, AddressEntry e, NameLayout names,
        AddressDrawOptions o, Color color, bool orgColumns = true)
    {
        var sources = new List<(string Text, double Indent)>();
        if (e.Address1.Length > 0) sources.Add((e.Address1, 0));
        if (e.Address2.Length > 0) sources.Add((e.Address2, Address2Indent));
        if (orgColumns)
        {
            // 只有公司名（没有个人）时：部门（没有部门就是公司名）放到姓名的位置，这里只放剩下的
            bool org = names.People.Count == 0;
            if (names.Company.Length > 0 && !(org && names.Department.Length == 0)) sources.Add((names.Company, OrgIndent));
            if (names.Department.Length > 0 && !org) sources.Add((names.Department, OrgIndent));
        }
        if (sources.Count == 0) return (area.MaxPt, true);
        var r = area.Rect;
        var m = new Measurer(ds, o.Font, o.KanjiDigits);

        List<Column>? Arrange(double pt, bool allowBreak)
        {
            double em = CardLayout.PtToMm(pt);
            var cols = new List<Column>();
            foreach (var (text, indentEm) in sources)
            {
                double indent = indentEm * em;
                var parts = allowBreak
                    ? AddressLayout.BreakColumns(text, s => m.Length(s, em) <= r.Height - indent + 1e-6)
                    : [text];
                foreach (var p in parts)
                {
                    double len = m.Length(p, em);
                    if (len > r.Height + 1e-6) return null;
                    cols.Add(new Column(p, Math.Min(indent, r.Height - len)));
                }
            }
            double width = (cols.Count - 1) * em * ColumnPitch + em;
            return width <= r.Width + 1e-6 ? cols : null;
        }

        var (pt, ok) = CardLayout.FitFontSize(area.MinPt, area.MaxPt, p => Arrange(p, false) is not null);
        List<Column>? columns = ok ? Arrange(pt, false) : null;
        if (columns is null)
        {
            (pt, ok) = CardLayout.FitFontSize(area.MinPt, area.MaxPt, p => Arrange(p, true) is not null);
            columns = Arrange(pt, true);
        }
        if (columns is null)
        {
            // 缩到最小还放不下：照样按最小字号画（超出去的部分照样印，界面提示）
            double em0 = CardLayout.PtToMm(area.MinPt);
            columns = sources.SelectMany(s => AddressLayout.BreakColumns(s.Text, x => m.Length(x, em0) <= r.Height).Select(p => new Column(p, 0))).ToList();
            ok = false;
        }
        double emF = CardLayout.PtToMm(pt);
        double x = r.Right - emF / 2;
        foreach (var c in columns)
        {
            m.DrawColumn(c.Text, emF, x, r.Y + c.Indent, color);
            x -= emF * ColumnPitch;
        }
        return (pt, ok);
    }

    // ---------------- 姓名 ----------------

    /// <summary>
    /// 姓名：每人一列，排在区域正中（几个人时从右往左并排，本人在最右）。姓、名、敬称各自对齐：
    /// 名从同一个高度开始（同姓的连名不印姓），敬称也在同一个高度。整块在区域里上下居中（寄件人贴底）。
    /// </summary>
    private static (double Pt, bool Fits) DrawNames(CanvasDrawingSession ds, AddressTextArea area, NameLayout names,
        AddressDrawOptions o, Color color, bool honorifics, bool bottom = false)
    {
        var people = names.People.Select(p => (Family: p.Family, Given: p.Given, Hon: honorifics ? p.Honorific : "", p.SameFamily)).ToList();
        if (people.Count == 0 && honorifics)
        {
            var org = names.Department.Length > 0 ? names.Department : names.Company;
            if (org.Length > 0) people.Add((org, "", names.OrgHonorific ?? L("御中"), false));
        }
        if (people.Count == 0) return (area.MaxPt, true);
        var r = area.Rect;
        var m = new Measurer(ds, o.Font, o.KanjiDigits);

        (double Fam, double Giv, double Hon, double Total, double Width) Measure(double pt)
        {
            double em = CardLayout.PtToMm(pt);
            double fam = people.Max(p => m.Length(p.Family, em));
            double giv = people.Max(p => m.Length(p.Given, em));
            double hon = people.Max(p => m.Length(p.Hon, em));
            double gap = em * NameGap;
            double total = fam + (giv > 0 ? gap + giv : 0) + (hon > 0 ? gap + hon : 0);
            double width = (people.Count - 1) * em * NamePitch + em;
            return (fam, giv, hon, total, width);
        }

        var (pt, ok) = CardLayout.FitFontSize(area.MinPt, area.MaxPt, p =>
        {
            var s = Measure(p);
            return s.Total <= r.Height + 1e-6 && s.Width <= r.Width + 1e-6;
        });
        var size = Measure(pt);
        double emF = CardLayout.PtToMm(pt), gapF = emF * NameGap;
        double top = bottom ? r.Bottom - size.Total : r.Y + Math.Max(0, (r.Height - size.Total) / 2);
        double x = r.X + r.Width / 2 + (people.Count - 1) * emF * NamePitch / 2;
        foreach (var p in people)
        {
            if (!p.SameFamily) m.DrawColumn(p.Family, emF, x, top, color);
            double y = top + size.Fam + (size.Giv > 0 ? gapF : 0);
            m.DrawColumn(p.Given, emF, x, y, color);
            if (p.Hon.Length > 0) m.DrawColumn(p.Hon, emF, x, y + size.Giv + gapF, color);
            x -= emF * NamePitch;
        }
        return (pt, ok);
    }

    // ---------------- 竖排一列 ----------------

    /// <summary>量 / 画竖排的一列。一次排版里同样的字、同样的字号只排一次（找字号、分列时量很多遍）。</summary>
    private sealed class Measurer(CanvasDrawingSession ds, string font, bool kanjiDigits)
    {
        private readonly Dictionary<(string, double, bool), double> _lengths = [];

        /// <summary>这段字竖排时有多长（毫米）。</summary>
        public double Length(string text, double em)
        {
            if (text.Length == 0) return 0;
            double total = 0;
            foreach (var run in AddressLayout.ToVertical(text, kanjiDigits))
            {
                if (run.TateChuYoko) { total += em; continue; }
                var key = (run.Text, em, true);
                if (!_lengths.TryGetValue(key, out var len))
                {
                    using var l = Vertical(run.Text, em);
                    len = l.LayoutBounds.Height;
                    _lengths[key] = len;
                }
                total += len;
            }
            return total;
        }

        /// <summary>从 (<paramref name="cx"/>, <paramref name="top"/>) 往下画一列，<paramref name="cx"/> 是这一列的中线。</summary>
        public void DrawColumn(string text, double em, double cx, double top, Color color)
        {
            double y = top;
            foreach (var run in AddressLayout.ToVertical(text, kanjiDigits))
            {
                if (run.TateChuYoko)
                {
                    using var h = Horizontal(run.Text, em);
                    // 按字形本身（不是行框）放在这一格正中；宽了就压扁
                    var b = h.DrawBounds;
                    float sx = (float)Math.Min(1, em * 0.95 / Math.Max(b.Width, 1e-6));
                    var old = ds.Transform;
                    ds.Transform = Matrix3x2.CreateScale(sx, 1) * Matrix3x2.CreateTranslation((float)cx, (float)(y + em / 2)) * old;
                    ds.DrawTextLayout(h, (float)(-(b.X + b.Width / 2)), (float)(-(b.Y + b.Height / 2)), color);
                    ds.Transform = old;
                    y += em;
                    continue;
                }
                using var l = Vertical(run.Text, em);
                var lb = l.LayoutBounds;
                ds.DrawTextLayout(l, (float)(cx - (lb.X + lb.Width / 2)), (float)(y - lb.Y), color);
                y += lb.Height;
            }
        }

        private CanvasTextLayout Vertical(string text, double em)
        {
            using var fmt = new CanvasTextFormat
            {
                FontFamily = font,
                FontSize = (float)em,
                Direction = CanvasTextDirection.TopToBottomThenRightToLeft,
                WordWrapping = CanvasWordWrapping.NoWrap,
            };
            return new CanvasTextLayout(ds, text, fmt, (float)(em * 3), 10000);
        }

        private CanvasTextLayout Horizontal(string text, double em)
        {
            using var fmt = new CanvasTextFormat { FontFamily = font, FontSize = (float)em, WordWrapping = CanvasWordWrapping.NoWrap };
            return new CanvasTextLayout(ds, text, fmt, 10000, (float)(em * 3));
        }
    }

    private static Color Colors(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
