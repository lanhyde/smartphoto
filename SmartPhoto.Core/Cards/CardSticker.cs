namespace SmartPhoto.Core.Cards;

/// <summary>
/// 贺卡上的贴纸（docs/design/subject-cutout.md 第 9 节）：一张透明 PNG（抠出来的主体），在照片框上面、文字下面。
/// 位置都按纸上的毫米：中心 (<see cref="CenterX"/>, <see cref="CenterY"/>)、宽 <see cref="WidthMm"/>（高按图的比例）、顺时针转 <see cref="RotationDeg"/> 度。
/// 图本身不在这里（编辑器开着时在内存里，按 <see cref="ImageKey"/> 找）。
/// </summary>
public sealed record CardSticker(string Id, string ImageKey, int PixelWidth, int PixelHeight,
    double CenterX, double CenterY, double WidthMm, double RotationDeg)
{
    public double HeightMm => WidthMm * PixelHeight / Math.Max(1, PixelWidth);

    /// <summary>印出来每英寸多少像素。</summary>
    public double Dpi => PixelWidth / (WidthMm / CardLayout.MmPerInch);
}

/// <summary>贴纸的摆放换算。</summary>
public static class CardStickers
{
    /// <summary>最小宽度（毫米）。</summary>
    public const double MinWidthMm = 8;

    /// <summary>低于这么多 dpi 时提示「放得太大，印出来会糊」（照片按 300 dpi 印，150 以下看得出糊）。</summary>
    public const double LowDpi = 150;

    /// <summary>新加的贴纸：放在卡的中间，长边是卡短边的 45%。</summary>
    public static CardSticker Default(CardTemplate t, string id, string imageKey, int pixelWidth, int pixelHeight)
    {
        double side = Math.Min(t.WidthMm, t.HeightMm) * 0.45;
        double w = pixelWidth >= pixelHeight ? side : side * pixelWidth / Math.Max(1, pixelHeight);
        return Clamp(new CardSticker(id, imageKey, pixelWidth, pixelHeight, t.WidthMm / 2, t.HeightMm / 2, w, 0), t);
    }

    /// <summary>大小限在 <see cref="MinWidthMm"/>–卡长边的 2 倍，中心不出纸（贴纸可以伸出纸外，出血的部分不印）。</summary>
    public static CardSticker Clamp(CardSticker s, CardTemplate t)
    {
        double maxW = 2 * Math.Max(t.WidthMm, t.HeightMm);
        double w = double.IsFinite(s.WidthMm) ? Math.Clamp(s.WidthMm, MinWidthMm, maxW) : MinWidthMm;
        double cx = double.IsFinite(s.CenterX) ? Math.Clamp(s.CenterX, 0, t.WidthMm) : t.WidthMm / 2;
        double cy = double.IsFinite(s.CenterY) ? Math.Clamp(s.CenterY, 0, t.HeightMm) : t.HeightMm / 2;
        double r = double.IsFinite(s.RotationDeg) ? Normalize(s.RotationDeg) : 0;
        return s with { WidthMm = w, CenterX = cx, CenterY = cy, RotationDeg = r };
    }

    /// <summary>角度收到 (-180, 180]。</summary>
    public static double Normalize(double deg)
    {
        deg %= 360;
        if (deg > 180) deg -= 360;
        if (deg <= -180) deg += 360;
        return deg;
    }

    /// <summary>纸上的点 → 贴纸自己的坐标（中心是原点、没转的时候的毫米）。</summary>
    public static (double X, double Y) ToLocal(CardSticker s, double x, double y)
    {
        double a = -s.RotationDeg * Math.PI / 180, dx = x - s.CenterX, dy = y - s.CenterY;
        return (dx * Math.Cos(a) - dy * Math.Sin(a), dx * Math.Sin(a) + dy * Math.Cos(a));
    }

    /// <summary>贴纸自己的坐标 → 纸上的点。</summary>
    public static (double X, double Y) ToPaper(CardSticker s, double lx, double ly)
    {
        double a = s.RotationDeg * Math.PI / 180;
        return (s.CenterX + lx * Math.Cos(a) - ly * Math.Sin(a), s.CenterY + lx * Math.Sin(a) + ly * Math.Cos(a));
    }

    /// <summary>点在贴纸的范围里（转过的矩形，外扩 <paramref name="slopMm"/>）。</summary>
    public static bool Contains(CardSticker s, double x, double y, double slopMm = 0)
    {
        var (lx, ly) = ToLocal(s, x, y);
        return Math.Abs(lx) <= s.WidthMm / 2 + slopMm && Math.Abs(ly) <= s.HeightMm / 2 + slopMm;
    }

    /// <summary>右下角的把手（拖它缩放、转）在纸上的位置。</summary>
    public static (double X, double Y) Handle(CardSticker s) => ToPaper(s, s.WidthMm / 2, s.HeightMm / 2);

    /// <summary>
    /// 拖右下角的把手：把手从 <paramref name="from"/> 拖到 <paramref name="to"/>（纸上的毫米），<paramref name="start"/> 是按下时的贴纸。
    /// 离中心远了就放大、绕中心转了多少贴纸就转多少（中心不动）。
    /// </summary>
    public static CardSticker DragHandle(CardSticker start, (double X, double Y) from, (double X, double Y) to, CardTemplate t)
    {
        double fx = from.X - start.CenterX, fy = from.Y - start.CenterY, tx = to.X - start.CenterX, ty = to.Y - start.CenterY;
        double d0 = Math.Sqrt(fx * fx + fy * fy), d1 = Math.Sqrt(tx * tx + ty * ty);
        if (d0 < 1e-6 || d1 < 1e-6) return start;
        double turn = (Math.Atan2(ty, tx) - Math.Atan2(fy, fx)) * 180 / Math.PI;
        return Clamp(start with { WidthMm = start.WidthMm * d1 / d0, RotationDeg = start.RotationDeg + turn }, t);
    }

    /// <summary>滚轮：以中心放大 <paramref name="factor"/> 倍。</summary>
    public static CardSticker Zoom(CardSticker s, double factor, CardTemplate t) => Clamp(s with { WidthMm = s.WidthMm * factor }, t);
}
