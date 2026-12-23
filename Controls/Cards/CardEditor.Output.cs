using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Cards;
using SmartPhoto.Imaging;
using SmartPhoto.Platform;
using Windows.Graphics.Printing;

namespace SmartPhoto.Controls.Cards;

/// <summary>
/// 贺卡编辑器的「完成」：存为图片（300 dpi PNG，不带 EXIF）、分享（Windows 分享面板）、打印（<see cref="CardPrinting"/>）。
/// 三个都用同一套渲染（<see cref="CardRenderer"/>），照片用编辑器里已经解码好的。
/// </summary>
public sealed partial class CardEditor
{
    private bool _exporting;
    private CardPrinting? _printing;
    private CardDocument? _printDoc;
    private CanvasRenderTarget? _printImage;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private Action? _toastAction;

    /// <summary>这次运行里上次存贺卡的文件夹（第一次是「图片」）。</summary>
    private static string? s_lastFolder;

    /// <summary>主窗口的句柄（分享面板、打印对话框要用）。</summary>
    public IntPtr WindowHandle { get; set; }

    /// <summary>打印（每个窗口一个，主窗口建好给进来）。</summary>
    internal CardPrinting? Printing
    {
        get => _printing;
        set
        {
            if (_printing is not null) _printing.Completed -= Printing_Completed;
            _printing = value;
            if (_printing is not null) _printing.Completed += Printing_Completed;
        }
    }

    /// <summary>文件名（不带扩展名）：「贺卡 2026-12-07」（式样书第 2 节）。</summary>
    private static string FileBaseName() => L($"贺卡 {DateTime.Today:yyyy-MM-dd}");

    private void Save_Click(object sender, RoutedEventArgs e) => _ = SaveAsync();
    private void Share_Click(object sender, RoutedEventArgs e) => _ = ShareAsync();
    private void Print_Click(object sender, RoutedEventArgs e) => _ = PrintAsync();

    /// <summary>
    /// 能不能导出：照片还在读的话等一下（返回 false）。<paramref name="notes"/>：读不出来的框、空着的框、放不下的文字（导出照样做，提示一句）。
    /// </summary>
    private bool CheckReady(out string notes)
    {
        notes = "";
        if (_doc is null || _exporting) return false;
        var inFrames = _doc.Template.Photos.Select(f => _doc.PhotoIn(f.Id)?.PhotoId).ToList();
        if (inFrames.Any(id => id is { } x && _loading.Contains(x)))
        {
            ShowToast(L("照片仍在读取，请稍后重试。"));
            return false;
        }
        var parts = new List<string>();
        int failed = inFrames.Count(id => id is { } x && (_failed.Contains(x) || !_images.ContainsKey(x)));
        int empty = inFrames.Count(id => id is null);
        if (failed > 0) parts.Add(L($"有 {failed} 个框的照片无法读取，已留空"));
        if (empty > 0) parts.Add(L($"有 {empty} 个框未放置照片"));
        if (_doc.Template.Texts.Any(b => !Fits(b, _doc.TextFor(b.Id, _lang)))) parts.Add(L("部分文字过长，超出框外"));
        if (parts.Count > 0) notes = L("（") + string.Join(L("；"), parts) + L("）");
        return true;
    }

    /// <summary>按 300 dpi 渲染成 PNG 写到 <paramref name="path"/>（先写临时文件再换名，写一半失败不留半个文件）。</summary>
    private async Task RenderToFileAsync(string path)
    {
        var partial = path + ".partial";
        using (var rt = CardRenderer.Render(CanvasDevice.GetSharedDevice(), _doc!, _lang, PhotoFor, Zodiac, stickers: StickerImage))
            await rt.SaveAsync(partial, CanvasBitmapFileFormat.Png);
        File.Move(partial, path, overwrite: true);
    }

    /// <summary>「存为图片」：另存为对话框（默认「图片」文件夹、「贺卡 2026-12-07.png」）。</summary>
    private async Task SaveAsync()
    {
        if (!CheckReady(out var notes)) return;
        string? path;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = FileBaseName(),
                DefaultFileExtension = ".png",
                // 只写 SuggestedStartLocation 时对话框会打开上次用过的文件夹（别的功能存视频时的「视频」），所以直接给文件夹
                SuggestedFolder = s_lastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            };
            picker.FileTypeChoices.Add(L("PNG 图片"), new List<string> { ".png" });
            path = (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception ex)
        {
            ShowToast(L($"无法打开保存对话框：{ex.Message}"));
            return;
        }
        Focus(FocusState.Programmatic);
        if (string.IsNullOrEmpty(path) || _doc is null) return;
        await RunExportAsync(async () =>
        {
            await RenderToFileAsync(path);
            s_lastFolder = Path.GetDirectoryName(path);
            _doc?.MarkSaved();
            ShowToast(L($"已保存为「{Path.GetFileName(path)}」{notes}"), L("在文件夹中显示"), () => ShowInFolder(path));
        }, L("无法保存"));
    }

    /// <summary>「分享」：先存到临时文件夹（一天后清掉），再打开 Windows 的分享面板。</summary>
    private async Task ShareAsync()
    {
        if (!CheckReady(out var notes)) return;
        await RunExportAsync(async () =>
        {
            var path = Path.Combine(ShareSheet.NewTempFolder(), FileBaseName() + ".png");
            await RenderToFileAsync(path);
            ShareSheet.Share(WindowHandle, [path], L("贺卡"));
            if (notes.Length > 0) ShowToast(L("分享的贺卡") + notes);
        }, L("无法分享"));
    }

    /// <summary>「打印」：系统打印对话框，纸张由用户选；贺卡按纸张摆（<see cref="CardPrintLayout"/>）。</summary>
    private async Task PrintAsync()
    {
        if (_addressMode) { await PrintAddressesAsync(); return; }
        if (_printing is null || !CheckReady(out var notes)) return;
        _addressPrinting = false;
        // 先按 300 dpi 渲染成一张图（和「存为图片」一样），打印对话框的预览和打印都只画这张图。
        // 打印时（用户点了「打印」以后才真正画）编辑器可能已经关了，这张图一直留到下次打印。
        var doc = _doc!;
        var template = doc.Template;
        _printDoc = doc;
        bool shown = false;
        await RunExportAsync(async () =>
        {
            _printImage?.Dispose();
            _printImage = CardRenderer.Render(CanvasDevice.GetSharedDevice(), doc, _lang, PhotoFor, Zodiac, stickers: StickerImage);
            var card = _printImage;
            shown = await _printing.ShowAsync(FileBaseName(), template.Landscape, (ds, page) =>
            {
                ds.Clear(Windows.UI.Color.FromArgb(255, 255, 255, 255));
                var im = page.ImageableRect;
                var p = CardPrintLayout.Place(page.PageSize.Width, page.PageSize.Height, (im.X, im.Y, im.Width, im.Height), template.WidthMm, template.HeightMm);
                CardRenderer.DrawOnPage(ds, template, card, p);
            });
        }, L("无法打印"));
        if (!shown) ShowToast(L("无法打开打印对话框（是否已安装打印机？）"));
        else if (notes.Length > 0) ShowToast(L("打印的贺卡") + notes);
    }

    private void Printing_Completed(PrintTaskCompletion completion)
    {
        if (AddressPrintCompleted(completion)) return;
        bool mine = _printDoc is not null && ReferenceEquals(_printDoc, _doc);
        switch (completion)
        {
            case PrintTaskCompletion.Submitted:
                _printDoc?.MarkSaved();
                if (mine) ShowToast(L("已发送至打印机。"));
                break;
            case PrintTaskCompletion.Failed:
                if (mine) ShowToast(L("打印失败，请检查打印机是否有纸、是否已连接。"));
                break;
        }
        _printDoc = null;
    }

    private async Task RunExportAsync(Func<Task> work, string failure)
    {
        _exporting = true;
        SaveButton.IsEnabled = ShareButton.IsEnabled = PrintButton.IsEnabled = false;
        try { await work(); }
        catch (Exception ex)
        {
            App.LogCrash($"贺卡：{failure}", ex);
            ShowToast(L($"{failure}：{ex.Message}"));
        }
        finally
        {
            _exporting = false;
            SaveButton.IsEnabled = ShareButton.IsEnabled = PrintButton.IsEnabled = true;
        }
    }

    private static void ShowInFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { App.LogCrash("贺卡：打不开文件夹", ex); }
    }

    // ---------------- 提示 ----------------

    private void ShowToast(string text, string? actionText = null, Action? action = null)
    {
        if (!IsOpen) return;
        ToastText.Text = text;
        _toastAction = action;
        ToastAction.Content = actionText;
        ToastAction.Visibility = actionText is null ? Visibility.Collapsed : Visibility.Visible;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Tick -= ToastTimer_Tick;
        _toastTimer.Tick += ToastTimer_Tick;
        _toastTimer.Start();
    }

    private void ToastTimer_Tick(object? sender, object e) => HideToast();

    private void HideToast()
    {
        _toastTimer.Stop();
        ToastBorder.Visibility = Visibility.Collapsed;
        _toastAction = null;
    }

    private void ToastAction_Click(object sender, RoutedEventArgs e)
    {
        var action = _toastAction;
        HideToast();
        action?.Invoke();
    }
}
