namespace SmartPhoto.Core.Viewing;

/// <summary>
/// 大图缩放条的计算。倍数 1 = 适应窗口；oneToOne = 显示到原图像素 1:1 时的倍数（小图铺满窗口时小于 1）。
/// </summary>
public static class ZoomMath
{
    /// <summary>按一次 + 或 − 变多少。</summary>
    public const double Step = 1.25;

    /// <summary>滑块（0..1）→ 倍数（1..max）。按比例走：每移动一样远，画面都放大同样的倍率。</summary>
    public static double FromSlider(double position, double max) =>
        max <= 1 ? 1 : Math.Pow(max, Math.Clamp(position, 0, 1));

    /// <summary>倍数 → 滑块（0..1）。</summary>
    public static double ToSlider(double zoom, double max) =>
        max <= 1 || zoom <= 1 ? 0 : Math.Min(1, Math.Log(zoom) / Math.Log(max));

    /// <summary>显示的百分比：100 = 原图像素 1:1。</summary>
    public static int Percent(double zoom, double oneToOne) =>
        oneToOne <= 0 ? 100 : Math.Max(1, (int)Math.Round(zoom / oneToOne * 100));

    /// <summary>放大或缩小一级；跨过 1:1 时正好停在 1:1。</summary>
    public static double Next(double zoom, bool zoomIn, double max, double oneToOne)
    {
        double next = Math.Clamp(zoomIn ? zoom * Step : zoom / Step, 1, max);
        if (oneToOne > 1 && oneToOne < max && Math.Abs(zoom - oneToOne) > 0.01 * oneToOne
            && (zoomIn ? zoom < oneToOne && next > oneToOne : zoom > oneToOne && next < oneToOne)) return oneToOne;
        return next;
    }

    /// <summary>点百分比：不在 1:1 就到 1:1，已经在就回到适应窗口；到不了 1:1 的小图在适应窗口和 2 倍之间切换。</summary>
    public static double Toggle(double zoom, double max, double oneToOne)
    {
        if (oneToOne <= 1.01) return zoom > 1.05 ? 1 : Math.Min(2, max);
        return Math.Abs(zoom - oneToOne) <= 0.01 * oneToOne ? 1 : Math.Min(oneToOne, max);
    }

    /// <summary>一个方向上的新滚动位置：画面正中的那一点缩放后还在正中（到边就停）。</summary>
    /// <param name="size">倍数 1 时图的长度。</param>
    public static double CenterOffset(double offset, double viewport, double size, double zoom, double newZoom)
    {
        double center = size * zoom <= viewport ? size / 2 : (offset + viewport / 2) / zoom;
        return Math.Clamp(center * newZoom - viewport / 2, 0, Math.Max(0, size * newZoom - viewport));
    }
}
