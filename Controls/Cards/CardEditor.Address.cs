using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Cards;
using SmartPhoto.Imaging;
using Windows.Foundation;

namespace SmartPhoto.Controls.Cards;

/// <summary>
/// 贺卡编辑器的宛名面（docs/design/card-address.md 第 2 节）：上方「正面 / 宛名面」切换；宛名面时中间预览选中的收件人的宛名
/// （<see cref="AddressRenderer"/>，画出明信片上印好的红格子，打印时不印），右边是地址簿（<see cref="AddressPanel"/>）。
/// 正面的撤销、存为图片、分享在宛名面时藏起来（地址簿改了马上存）。
/// </summary>
public sealed partial class CardEditor
{
    private bool _addressMode;
    private static AddressTemplate? s_addressTemplate;
    private static bool s_addressTemplateTried;

    private void InitializeAddressSide()
    {
        Addresses.Changed += (_, _) => { if (_addressMode) Preview.Invalidate(); };
        Addresses.Message += text => ShowToast(text);
    }

    private static AddressTemplate? AddressTemplateOrNull()
    {
        if (s_addressTemplateTried) return s_addressTemplate;
        s_addressTemplateTried = true;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "cards", "address", "standard.json");
            s_addressTemplate = AddressTemplate.Parse(File.ReadAllText(path), "standard.json");
        }
        catch (Exception ex) { App.LogCrash("宛名面的模板读不出来", ex); }
        return s_addressTemplate;
    }

    private void SideBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) =>
        SetAddressMode(ReferenceEquals(SideBar.SelectedItem, AddressTab));

    /// <summary>打开编辑器时回到正面。</summary>
    private void ShowFront()
    {
        if (!ReferenceEquals(SideBar.SelectedItem, FrontTab)) SideBar.SelectedItem = FrontTab;
        SetAddressMode(false);
    }

    private void SetAddressMode(bool on)
    {
        if (on == _addressMode && (on ? Addresses.Visibility == Visibility.Visible : Panel.Visibility == Visibility.Visible)) return;
        _addressMode = on;
        if (on)
        {
            _selectedFrame = null;
            UpdateFrameActions();
            Addresses.Show();
        }
        TemplateList.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        Panel.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        Addresses.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        var front = on ? Visibility.Collapsed : Visibility.Visible;
        UndoButton.Visibility = RedoButton.Visibility = SaveButton.Visibility = ShareButton.Visibility = front;
        PrintButton.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(PrintButton, on
            ? L("打印勾选的收件人（每人一页）；未勾选时打印当前预览的收件人 (Ctrl+P)")
            : L("打印（在对话框中选择纸张大小：明信片，或先用普通纸试印）(Ctrl+P)"));
        HideToast();
        ApplyBodyLayout();
        Preview.Invalidate();
        Focus(FocusState.Programmatic);
    }

    // ---------------- 打印 ----------------

    private bool _addressPrinting, _addressShrunk;
    private int _addressPages;

    /// <summary>
    /// 宛名面的「打印」：勾选的收件人每人一页（没勾选时打印预览里的这个）。每页按纸张摆（<see cref="AddressPrintLayout"/>：
    /// 明信片纸原大小 + 位置微调；A4 原大小居中、画灰色的格子和裁切线）。每页先按 600 dpi 渲染成一张图再画到纸上（和正面一样，彩色打印机处理得快）。
    /// </summary>
    private async Task PrintAddressesAsync()
    {
        if (_printing is null || _exporting) return;
        var t = AddressTemplateOrNull();
        if (t is null) { ShowToast(L("无法读取收件人面模板。")); return; }
        var list = Addresses.Checked.ToList();
        if (list.Count == 0 && Addresses.Current is { } current) list.Add(current);
        if (list.Count == 0) { ShowToast(L("请先勾选要打印的收件人（或在列表中选择一个）。")); return; }
        // 打印对话框开着时地址簿可能被改：用这一刻的一份
        var recipients = list.Select(r => r.Clone()).ToList();
        var sender = Addresses.Sender?.Clone();
        var options = Addresses.Options(guides: false);
        var (ox, oy) = Addresses.Offset;
        _addressPrinting = true;
        _addressShrunk = false;
        _addressPages = recipients.Count;
        _printDoc = null;
        bool shown = false;
        await RunExportAsync(async () =>
        {
            shown = await _printing.ShowAsync(L($"收件人面（{recipients.Count} 张）"), false, recipients.Count, (ds, page, i) =>
            {
                ds.Clear(Windows.UI.Color.FromArgb(255, 255, 255, 255));
                if (i < 0 || i >= recipients.Count) return;
                var im = page.ImageableRect;
                var p = AddressPrintLayout.Place(page.PageSize.Width, page.PageSize.Height, (im.X, im.Y, im.Width, im.Height), ox, oy);
                if (!p.ActualSize) _addressShrunk = true;
                // A4 试印：画出明信片上印好的格子（灰色），剪下来对照
                var o = p.CropMarks ? options with { Guides = true, GuideColor = 0xFF9A9A9A } : options;
                using var image = AddressRenderer.Render(CanvasDevice.GetSharedDevice(), t, recipients[i], sender, o, out _);
                CardRenderer.DrawBitmapOnPage(ds, AddressTemplate.WidthMm, AddressTemplate.HeightMm, image, p);
            });
        }, L("无法打印"));
        if (!shown)
        {
            _addressPrinting = false;
            ShowToast(L("无法打开打印对话框（是否已安装打印机？）"));
        }
        else ShowToast(L("正面和收件人面需分两次打印：可先打印任意一面，第二次请将纸张翻面放回，并注意上下方向。"));
    }

    /// <summary>宛名面的打印结束了：返回 true（正面的处理不用管）。</summary>
    private bool AddressPrintCompleted(Windows.Graphics.Printing.PrintTaskCompletion completion)
    {
        if (!_addressPrinting) return false;
        _addressPrinting = false;
        switch (completion)
        {
            case Windows.Graphics.Printing.PrintTaskCompletion.Submitted:
                ShowToast(_addressShrunk
                    ? L($"已发送至打印机（{_addressPages} 张）。纸张小于明信片，已缩小打印，邮政编码可能与格子错位；收件人面建议按明信片原尺寸打印。")
                    : L($"已发送至打印机（{_addressPages} 张）。"));
                break;
            case Windows.Graphics.Printing.PrintTaskCompletion.Failed:
                ShowToast(L("打印失败，请检查打印机是否有纸、是否已连接。"));
                break;
        }
        return true;
    }

    private void DrawAddressPreview(CanvasDrawingSession ds)
    {
        var t = AddressTemplateOrNull();
        double w = Math.Max(1, Preview.ActualWidth - 2 * PreviewMargin), h = Math.Max(1, Preview.ActualHeight - 2 * PreviewMargin);
        if (t is null)
        {
            ds.DrawText(L("无法读取收件人面模板"), new Rect(PreviewMargin, PreviewMargin, w, h), Windows.UI.Color.FromArgb(255, 200, 200, 200),
                new CanvasTextFormat { FontSize = 14, HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center });
            return;
        }
        double scale = Math.Min(w / AddressTemplate.WidthMm, h / AddressTemplate.HeightMm);
        float x = (float)(PreviewMargin + (w - AddressTemplate.WidthMm * scale) / 2), y = (float)(PreviewMargin + (h - AddressTemplate.HeightMm * scale) / 2);
        float pw = (float)(AddressTemplate.WidthMm * scale), ph = (float)(AddressTemplate.HeightMm * scale);
        for (int i = 1; i <= 4; i++)
            ds.FillRoundedRectangle(x - i * 1.5f, y - i * 1.5f + 3, pw + i * 3, ph + i * 3, i * 2, i * 2, Windows.UI.Color.FromArgb(18, 0, 0, 0));
        ds.FillRectangle(x, y, pw, ph, Windows.UI.Color.FromArgb(255, 255, 255, 255));
        var m = Matrix3x2.CreateScale((float)scale) * Matrix3x2.CreateTranslation(x, y);
        var recipient = Addresses.Current;
        AddressFit? fit = null;
        try { fit = AddressRenderer.Draw(ds, t, recipient ?? new AddressEntry(), Addresses.Sender, Addresses.Options(guides: true), m); }
        catch (Exception ex) when (!CanvasDevice.GetSharedDevice().IsDeviceLost(ex.HResult)) { App.LogCrash("宛名面：预览画不出来", ex); }
        if (recipient is null)
        {
            using var fmt = new CanvasTextFormat { FontSize = 14, HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center, WordWrapping = CanvasWordWrapping.Wrap };
            ds.DrawText(Addresses.Book?.Recipients.Count > 0 ? L("请在右侧选择一个收件人") : L("请在右侧「新建」收件人，\n或从 CSV 导入"),
                new Rect(x + pw * 0.15, y + ph * 0.3, pw * 0.7, ph * 0.3), Windows.UI.Color.FromArgb(255, 150, 150, 150), fmt);
        }
        Addresses.ShowFit(recipient is null ? null : fit);
    }
}
