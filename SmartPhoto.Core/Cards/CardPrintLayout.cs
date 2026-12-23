namespace SmartPhoto.Core.Cards;

/// <summary>贺卡在打印纸上的位置：<see cref="Rect"/> 是贺卡（转过以后）占的矩形，单位和纸一样（DIP）；<see cref="Rotated"/> 时顺时针转 90° 放。</summary>
public readonly record struct CardPrintPlacement(double X, double Y, double Width, double Height, bool Rotated, bool ActualSize, bool CropMarks);

/// <summary>
/// 打印时贺卡怎么放在纸上（docs/design/greeting-cards.md 第 5 节）。纸是用户在打印对话框里选的，不一定是明信片：
/// <list type="bullet">
/// <item>纸和贺卡差不多大（明信片）：按 100:148 放进打印机给的可打印区域，不裁掉内容（无边距时可打印区域就是整张纸）。</item>
/// <item>纸比贺卡大（A4 等，「先在普通纸上试印」）：按原大小放在纸的正中，画裁切线，好对照位置。</item>
/// <item>原大小放不下可打印区域：缩小放进去。</item>
/// </list>
/// 纸的方向和贺卡不一样时（横的贺卡、竖的明信片）转 90°。
/// </summary>
public static class CardPrintLayout
{
    public const double DipPerInch = 96;

    /// <summary>纸比贺卡每边大这么多（毫米）以内都算「明信片大小」，铺满可打印区域。</summary>
    public const double SameSizeSlackMm = 6;

    /// <summary>裁切线离贺卡多远、多长（毫米）。</summary>
    public const double CropMarkGapMm = 2, CropMarkLengthMm = 6;

    public static double MmToDip(double mm) => mm / CardLayout.MmPerInch * DipPerInch;

    /// <param name="pageW">纸宽（DIP）。</param>
    /// <param name="pageH">纸高（DIP）。</param>
    /// <param name="imageable">可打印区域（DIP）。</param>
    public static CardPrintPlacement Place(double pageW, double pageH, (double X, double Y, double Width, double Height) imageable,
        double cardWmm, double cardHmm)
    {
        // 纸的方向和贺卡不同：转 90°
        bool rotated = (pageW > pageH) != (cardWmm > cardHmm) && Math.Abs(pageW - pageH) > 1 && Math.Abs(cardWmm - cardHmm) > 0.1;
        double cw = rotated ? cardHmm : cardWmm, ch = rotated ? cardWmm : cardHmm;   // 转过以后的毫米
        double cwDip = MmToDip(cw), chDip = MmToDip(ch), slack = MmToDip(SameSizeSlackMm);
        var (ix, iy, iw, ih) = imageable;
        if (iw <= 0 || ih <= 0) (ix, iy, iw, ih) = (0, 0, pageW, pageH);

        bool postcardSized = pageW <= cwDip + slack && pageH <= chDip + slack;
        if (!postcardSized && cwDip <= iw + 0.5 && chDip <= ih + 0.5)
        {
            // 原大小放在纸的正中（可打印区域不对称时挪进去）
            double x = Math.Clamp((pageW - cwDip) / 2, ix, ix + iw - cwDip);
            double y = Math.Clamp((pageH - chDip) / 2, iy, iy + ih - chDip);
            return new CardPrintPlacement(x, y, cwDip, chDip, rotated, ActualSize: true, CropMarks: true);
        }
        double s = Math.Min(iw / cwDip, ih / chDip);
        double w = cwDip * s, h = chDip * s;
        return new CardPrintPlacement(ix + (iw - w) / 2, iy + (ih - h) / 2, w, h, rotated,
            ActualSize: Math.Abs(s - 1) < 0.005, CropMarks: !postcardSized);
    }
}
