using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SmartPhoto.Core.Ocr;
using SmartPhoto.Core.Timeline;
using Windows.ApplicationModel.DataTransfer;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 大图里的「文字」（式样书 docs/design/ocr.md 第 5 节）：照片上用框标出认出的每一行，点一下复制这一行；
/// 右侧面板列出全部文字，可以选中一部分复制，或者「复制全部」。
/// 行框放在 ImageHost 里，ImageHost 的尺寸就是「适应窗口」的照片大小，放大、平移由 ScrollViewer 做，框自然跟着走。
/// 编辑过的照片识别的是原图，框的位置对不上，只显示面板不画框。
/// </summary>
public sealed partial class PhotoViewer
{
    private static readonly SolidColorBrush s_boxFill = new(ColorHelper.FromArgb(0x30, 0x5B, 0x8C, 0xFF));
    private static readonly SolidColorBrush s_boxFillHover = new(ColorHelper.FromArgb(0x70, 0x5B, 0x8C, 0xFF));
    private static readonly SolidColorBrush s_boxBorder = new(ColorHelper.FromArgb(0xC0, 0x5B, 0x8C, 0xFF));

    private Func<long, Task<OcrRecord?>>? _ocrGetter;
    private Action<long>? _ocrPrioritize;
    private bool _textOpen;
    private OcrRecord? _textRecord;
    private CancellationTokenSource? _textCts;

    /// <param name="getter">读一张照片的识别结果（还没识别时为 null）。</param>
    /// <param name="prioritize">让这张插到识别队列最前面。</param>
    public void InitializeText(Func<long, Task<OcrRecord?>> getter, Action<long> prioritize)
    {
        _ocrGetter = getter;
        _ocrPrioritize = prioritize;
        ImageHost.SizeChanged += (_, _) => LayoutTextBoxes();
    }

    private bool CanShowText => IsOpen && !_closing && _current >= 0 && _current < _index.Count
                                && !_index.Photos[_current].IsVideo && _ocrGetter is not null && AppPurpose.IsFull;

    private void TextButton_Click(object sender, RoutedEventArgs e)
    {
        SetTextOpen(TextButton.IsChecked == true);
        Focus(FocusState.Programmatic);   // 方向键继续翻页
    }

    private void ToggleText() => SetTextOpen(!_textOpen);

    /// <summary>焦点在文字面板里（选文字、Ctrl+C）时，按键交给它，不当快捷键。</summary>
    private bool IsTextInputFocused() =>
        XamlRoot is not null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is TextBox;

    private void SetTextOpen(bool open)
    {
        _textOpen = open && CanShowText;
        TextButton.IsChecked = _textOpen;
        TextPanel.Visibility = _textOpen ? Visibility.Visible : Visibility.Collapsed;
        UpdateZoomBar();
        if (_textOpen) { SetLookupOpen(false); _ = LoadTextAsync(); }
        else HideTextBoxes();
    }

    /// <summary>换了一张照片（ShowAtAsync 里调）：按钮跟着变，打开着就加载这一张的文字。</summary>
    private void OnPhotoChangedForText(TimelinePhoto photo)
    {
        _textCts?.Cancel();
        _textRecord = null;
        HideTextBoxes();
        TextButton.Visibility = photo.IsVideo || _ocrGetter is null || AppPurpose.IsSimple ? Visibility.Collapsed : Visibility.Visible;
        if (photo.IsVideo) { SetTextOpen(false); return; }
        if (_textOpen) _ = LoadTextAsync();
    }

    /// <summary>关闭查看器时调：面板关掉（下次打开默认不显示）。</summary>
    private void ResetText()
    {
        _textCts?.Cancel();
        _textOpen = false;
        TextButton.IsChecked = false;
        TextPanel.Visibility = Visibility.Collapsed;
        UpdateZoomBar();
        HideTextBoxes();
    }

    private async Task LoadTextAsync()
    {
        _textCts?.Cancel();
        var cts = new CancellationTokenSource();
        _textCts = cts;
        var ct = cts.Token;
        if (!CanShowText) return;
        var photo = _index.Photos[_current];
        TextContent.Text = "";
        CopyAllTextButton.IsEnabled = false;

        if (IsLoose(_current))
        {
            SetTextStatus(L("不对图库外的照片进行文字识别。加入图库后将自动识别。"));
            return;
        }

        SetTextStatus(L("正在读取…"));
        var record = await _ocrGetter!(photo.Id);
        if (record is null)
        {
            // 还没识别到这张：插队，然后等它出来（最多 30 秒）
            SetTextStatus(L("此照片尚未识别，正在识别…"));
            _ocrPrioritize?.Invoke(photo.Id);
            for (int i = 0; i < 30 && record is null; i++)
            {
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
                record = await _ocrGetter!(photo.Id);
            }
        }
        if (ct.IsCancellationRequested) return;
        if (record is null) { SetTextStatus(L("识别尚未完成，请稍后重新打开。")); return; }

        _textRecord = record;
        if (record.State == OcrState.Failed) { SetTextStatus(L("无法读取此照片，未进行识别。")); return; }
        if (!record.HasText) { SetTextStatus(L("未识别到文字。")); return; }

        TextContent.Text = string.Join("\n", record.Lines.Select(l => l.Text));
        CopyAllTextButton.IsEnabled = true;
        SetTextStatus(photo.IsEdited ? L("已编辑照片的识别基于原图，因此不在照片上显示文字框。") : null);
        if (!photo.IsEdited) ShowTextBoxes(record.Lines);
    }

    private void SetTextStatus(string? text)
    {
        TextStatus.Text = text ?? "";
        TextStatus.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------------- 照片上的行框 ----------------

    private void ShowTextBoxes(IReadOnlyList<OcrLine> lines)
    {
        TextOverlay.Children.Clear();
        foreach (var line in lines)
        {
            var box = new Border
            {
                Tag = line,
                Background = s_boxFill,
                BorderBrush = s_boxBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
            };
            ToolTipService.SetToolTip(box, L("点击复制此行"));
            box.PointerEntered += (_, _) => box.Background = s_boxFillHover;
            box.PointerExited += (_, _) => box.Background = s_boxFill;
            box.Tapped += (_, e) =>
            {
                e.Handled = true;   // 不要触发 ImageHost 的「点一下显示 / 隐藏顶栏」
                CopyText(line.Text, L("已复制此行"));
                // 框是 Border，拿不到焦点：点了以后焦点会跑到大图外面，Esc、方向键就不灵了。拿回来
                Focus(FocusState.Programmatic);
            };
            box.DoubleTapped += (_, e) => e.Handled = true;   // 不要触发放大
            TextOverlay.Children.Add(box);
        }
        TextOverlay.Visibility = Visibility.Visible;
        LayoutTextBoxes();
    }

    private void HideTextBoxes()
    {
        TextOverlay.Children.Clear();
        TextOverlay.Visibility = Visibility.Collapsed;
    }

    /// <summary>行框的位置 = 相对坐标 × ImageHost 的尺寸（外扩 2 像素，框不压字）。</summary>
    private void LayoutTextBoxes()
    {
        if (TextOverlay.Children.Count == 0) return;
        double w = ImageHost.Width, h = ImageHost.Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return;
        TextOverlay.Width = w;
        TextOverlay.Height = h;
        foreach (var child in TextOverlay.Children)
        {
            if (child is not Border { Tag: OcrLine l } box) continue;
            Canvas.SetLeft(box, l.X * w - 2);
            Canvas.SetTop(box, l.Y * h - 2);
            box.Width = Math.Max(4, l.Width * w + 4);
            box.Height = Math.Max(4, l.Height * h + 4);
        }
    }

    // ---------------- 复制 ----------------

    private void CopyAllText_Click(object sender, RoutedEventArgs e)
    {
        if (_textRecord is { HasText: true } r) CopyText(string.Join("\n", r.Lines.Select(l => l.Text)), L("已复制全部文字"));
        Focus(FocusState.Programmatic);
    }

    private void CopyText(string text, string toast)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            Clipboard.SetContent(data);
            ShowToast(toast);
        }
        catch (Exception)
        {
            ShowToast(L("复制失败（剪贴板被其他程序占用），请重试"));
        }
    }
}
