namespace SmartPhoto.Core.Cards;

/// <summary>
/// 宛名面在打印纸上怎么放（docs/design/card-address.md 第 5 节）。和正面（<see cref="CardPrintLayout"/>）不同，宛名面<b>不缩放</b>：
/// 缩一点邮编就对不上明信片上印好的格子。
/// <list type="bullet">
/// <item>明信片纸：按原大小放在纸的正中（就是铺满），加上用户设的位置微调（打印机进纸偏多少就反着挪多少）。</item>
/// <item>比明信片大的纸（A4 试印）：原大小放在正中，画裁切线和邮编格子，剪下来叠在真明信片上对照。不加微调（微调是给明信片纸的）。</item>
/// <item>原大小放不下可打印区域：缩小放进去（邮编格子会对不上，界面提示「最好用明信片原大小打印」）。</item>
/// </list>
/// 纸是横放的时候转 90°（宛名面是竖的）。
/// </summary>
public static class AddressPrintLayout
{
    /// <param name="offsetXmm">往右挪（毫米，宛名面的方向）。</param>
    /// <param name="offsetYmm">往下挪。</param>
    public static CardPrintPlacement Place(double pageW, double pageH, (double X, double Y, double Width, double Height) imageable,
        double offsetXmm = 0, double offsetYmm = 0)
    {
        double cardW = AddressTemplate.WidthMm, cardH = AddressTemplate.HeightMm;
        bool rotated = pageW > pageH + 1;
        double cw = CardPrintLayout.MmToDip(rotated ? cardH : cardW), ch = CardPrintLayout.MmToDip(rotated ? cardW : cardH);
        double slack = CardPrintLayout.MmToDip(CardPrintLayout.SameSizeSlackMm);
        var (ix, iy, iw, ih) = imageable;
        if (iw <= 0 || ih <= 0) (ix, iy, iw, ih) = (0, 0, pageW, pageH);

        bool postcardSized = pageW <= cw + slack && pageH <= ch + slack;
        if (postcardSized && pageW >= cw - slack && pageH >= ch - slack)
        {
            // 宛名面的方向挪 (dx, dy)：顺时针转 90° 以后，宛名面的右是纸的下、宛名面的下是纸的左
            double dx = CardPrintLayout.MmToDip(offsetXmm), dy = CardPrintLayout.MmToDip(offsetYmm);
            var (px, py) = rotated ? (-dy, dx) : (dx, dy);
            return new CardPrintPlacement((pageW - cw) / 2 + px, (pageH - ch) / 2 + py, cw, ch, rotated, ActualSize: true, CropMarks: false);
        }
        if (!postcardSized && cw <= iw + 0.5 && ch <= ih + 0.5)
        {
            double x = Math.Clamp((pageW - cw) / 2, ix, ix + iw - cw);
            double y = Math.Clamp((pageH - ch) / 2, iy, iy + ih - ch);
            return new CardPrintPlacement(x, y, cw, ch, rotated, ActualSize: true, CropMarks: true);
        }
        double s = Math.Min(iw / cw, ih / ch);
        double w = cw * s, h = ch * s;
        return new CardPrintPlacement(ix + (iw - w) / 2, iy + (ih - h) / 2, w, h, rotated, ActualSize: Math.Abs(s - 1) < 0.005, CropMarks: !postcardSized);
    }
}
