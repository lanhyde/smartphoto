namespace SmartPhoto.Core.Cards;

/// <summary>照片在框里的位置：在「铺满框」的基础上再放大 <see cref="Zoom"/> 倍（≥ 1），框的中心对着照片上的 (<see cref="CenterX"/>, <see cref="CenterY"/>)（0–1）。</summary>
public readonly record struct CardPlacement(double Zoom, double CenterX, double CenterY)
{
    public static readonly CardPlacement Centered = new(1, 0.5, 0.5);
}

/// <summary>照片上要画进框里的那一块（照片像素）。</summary>
public readonly record struct CardCrop(double X, double Y, double Width, double Height);

/// <summary>贺卡的排版换算（docs/design/greeting-cards.md 第 3、6 节）：毫米 ↔ 像素、照片在框里的裁切、文字缩字号。</summary>
public static class CardLayout
{
    public const double MmPerInch = 25.4, PointsPerInch = 72;

    /// <summary>导出用 300 dpi：明信片 1181×1748。</summary>
    public const double ExportDpi = 300;

    /// <summary>照片在框里最多再放大到铺满的这么多倍。</summary>
    public const double MaxZoom = 8;

    public static double MmToPx(double mm, double dpi) => mm / MmPerInch * dpi;
    public static double PtToPx(double pt, double dpi) => pt / PointsPerInch * dpi;
    public static double PtToMm(double pt) => pt / PointsPerInch * MmPerInch;

    /// <summary>整张卡的像素大小（四舍五入）。</summary>
    public static (int Width, int Height) PixelSize(CardTemplate template, double dpi) =>
        ((int)Math.Round(MmToPx(template.WidthMm, dpi)), (int)Math.Round(MmToPx(template.HeightMm, dpi)));

    // ---------------- 照片框 ----------------

    /// <summary>铺满框时照片的缩放（框的单位 / 照片像素）。</summary>
    public static double FillScale(double photoW, double photoH, double frameW, double frameH) =>
        Math.Max(frameW / photoW, frameH / photoH);

    /// <summary>
    /// 默认位置：铺满，框的中心对着 <paramref name="focus"/>（人脸的中心，0–1；没有就照片中心），
    /// 照片不够挪的方向就贴边（框里不留空）。
    /// </summary>
    public static CardPlacement Default(double photoW, double photoH, double frameW, double frameH, (double X, double Y)? focus = null)
    {
        var (fx, fy) = focus ?? (0.5, 0.5);
        return Clamp(new CardPlacement(1, fx, fy), photoW, photoH, frameW, frameH);
    }

    /// <summary>框里看得到的那一块（照片像素）。</summary>
    public static CardCrop Crop(CardPlacement p, double photoW, double photoH, double frameW, double frameH)
    {
        p = Clamp(p, photoW, photoH, frameW, frameH);
        double scale = FillScale(photoW, photoH, frameW, frameH) * p.Zoom;
        double w = Math.Min(photoW, frameW / scale), h = Math.Min(photoH, frameH / scale);
        return new CardCrop(p.CenterX * photoW - w / 2, p.CenterY * photoH - h / 2, w, h);
    }

    /// <summary>放大倍数限在 1–<see cref="MaxZoom"/>，中心限在框不会露出照片外面的范围里。</summary>
    public static CardPlacement Clamp(CardPlacement p, double photoW, double photoH, double frameW, double frameH)
    {
        double zoom = double.IsFinite(p.Zoom) ? Math.Clamp(p.Zoom, 1, MaxZoom) : 1;
        double scale = FillScale(photoW, photoH, frameW, frameH) * zoom;
        // 看得到的那一块占照片宽、高的比例
        double vw = Math.Min(1, frameW / scale / photoW), vh = Math.Min(1, frameH / scale / photoH);
        double cx = double.IsFinite(p.CenterX) ? Math.Clamp(p.CenterX, vw / 2, 1 - vw / 2) : 0.5;
        double cy = double.IsFinite(p.CenterY) ? Math.Clamp(p.CenterY, vh / 2, 1 - vh / 2) : 0.5;
        return new CardPlacement(zoom, cx, cy);
    }

    /// <summary>在框里拖动 (<paramref name="dx"/>, <paramref name="dy"/>)（和框同一个单位）：照片跟着手走。</summary>
    public static CardPlacement Pan(CardPlacement p, double dx, double dy, double photoW, double photoH, double frameW, double frameH)
    {
        p = Clamp(p, photoW, photoH, frameW, frameH);
        double scale = FillScale(photoW, photoH, frameW, frameH) * p.Zoom;
        return Clamp(p with { CenterX = p.CenterX - dx / scale / photoW, CenterY = p.CenterY - dy / scale / photoH },
            photoW, photoH, frameW, frameH);
    }

    /// <summary>
    /// 以框里的 (<paramref name="anchorX"/>, <paramref name="anchorY"/>)（0–1，鼠标所在处）为中心放大 <paramref name="factor"/> 倍：
    /// 鼠标下面的那一点不动（碰到边时贴边）。
    /// </summary>
    public static CardPlacement ZoomAt(CardPlacement p, double factor, double anchorX, double anchorY,
        double photoW, double photoH, double frameW, double frameH)
    {
        p = Clamp(p, photoW, photoH, frameW, frameH);
        double fill = FillScale(photoW, photoH, frameW, frameH);
        double oldScale = fill * p.Zoom;
        var next = Clamp(p with { Zoom = p.Zoom * factor }, photoW, photoH, frameW, frameH);
        double newScale = fill * next.Zoom;
        // 锚点在照片上的位置（照片像素），放大前后保持在框的同一处
        double ox = (anchorX - 0.5) * frameW, oy = (anchorY - 0.5) * frameH;
        double px = p.CenterX * photoW + ox / oldScale, py = p.CenterY * photoH + oy / oldScale;
        return Clamp(next with { CenterX = (px - ox / newScale) / photoW, CenterY = (py - oy / newScale) / photoH },
            photoW, photoH, frameW, frameH);
    }

    /// <summary>人脸框（0–1 的矩形）合起来的中心，稍微往上一点（头上留的空少一些，人像的习惯）。没有人脸返回 null。</summary>
    public static (double X, double Y)? FaceFocus(IEnumerable<(double X, double Y, double Width, double Height)> faces)
    {
        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
        int n = 0;
        foreach (var f in faces)
        {
            if (!(f.Width > 0 && f.Height > 0)) continue;
            l = Math.Min(l, f.X); t = Math.Min(t, f.Y); r = Math.Max(r, f.X + f.Width); b = Math.Max(b, f.Y + f.Height);
            n++;
        }
        if (n == 0) return null;
        return (Math.Clamp((l + r) / 2, 0, 1), Math.Clamp((t + b) / 2 + (b - t) * 0.1, 0, 1));
    }

    // ---------------- 文字 ----------------

    /// <summary>字号按这么多点一档往下试。</summary>
    public const double FontStepPt = 0.5;

    /// <summary>
    /// 放得下的最大字号：从 <paramref name="maxPt"/> 往下，每 <see cref="FontStepPt"/> 一档，用 <paramref name="fits"/> 判断
    /// （渲染那边按这个字号排一次版，看有没有超出文字框）。缩到 <paramref name="minPt"/> 还放不下时返回 (minPt, false)。
    /// 放得下的字号是连续的一段（字越小越放得下），所以二分查找。
    /// </summary>
    public static (double Pt, bool Fits) FitFontSize(double minPt, double maxPt, Func<double, bool> fits)
    {
        if (maxPt < minPt) (minPt, maxPt) = (maxPt, minPt);
        if (fits(maxPt)) return (maxPt, true);
        // 第 k 档 = minPt + k × step，最后一档（k = count）就是 maxPt
        int count = (int)Math.Ceiling((maxPt - minPt) / FontStepPt - 1e-9);
        if (count == 0 || !fits(minPt)) return (minPt, false);
        double Value(int k) => k >= count ? maxPt : minPt + k * FontStepPt;
        // minPt 放得下、maxPt 放不下：找最大的放得下的一档（lo 放得下，hi 放不下）
        int lo = 0, hi = count;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (fits(Value(mid))) lo = mid; else hi = mid;
        }
        return (Value(lo), true);
    }
}
