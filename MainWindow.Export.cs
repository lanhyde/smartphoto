using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Imaging;
using SmartPhoto.ViewModels;

namespace SmartPhoto;

/// <summary>多选「导出」（docs/design/export-share.md）：选项 → 选文件夹 → 逐张导出（进度、取消）→ 打开文件夹。</summary>
public sealed partial class MainWindow
{
    private CancellationTokenSource? _exportCts;

    private async void SelExport_Click(object sender, RoutedEventArgs e)
    {
        if (_exportCts is not null) return;   // 上一批还在导
        var ids = TimelineView.SelectedIds.ToList();
        if (ids.Count == 0) return;
        try
        {
            var (items, skipped) = await Vm.GetExportItemsAsync(ids);
            if (items.Count == 0)
            {
                ShowResult(L("所选项目均不在图库中，无可导出的内容。"));
                return;
            }
            var note = ExportNote(L("导出"), items, skipped);
            var options = await Controls.ExportOptionsDialog.ShowAsync(Content.XamlRoot, L("导出"), L("选择文件夹…"), AppSettings.ExportOptions, note);
            if (options is null) return;
            AppSettings.ExportOptions = options;

            var picker = new FolderPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            var folder = (await picker.PickSingleFolderAsync())?.Path;
            if (string.IsNullOrEmpty(folder)) return;

            EndSelection();
            await RunExportAsync(items, folder, options, skipped);
        }
        catch (Exception ex)
        {
            App.LogCrash("批量导出", ex);
            ShowResult(L($"导出失败：{ex.Message}"));
        }
    }

    private async Task RunExportAsync(IReadOnlyList<ExportItem> items, string folder, Core.Metadata.ExportOptions options, int skipped)
    {
        using var cts = new CancellationTokenSource();
        _exportCts = cts;
        try
        {
            ShowProgress(ProgressText(L("正在导出"), 0, items.Count), cts);
            var progress = new Progress<double>(n => ShowProgress(ProgressText(L("正在导出"), n, items.Count), cts));
            var r = await Task.Run(() => ExportBatch.RunAsync(items, folder, options, progress, cts.Token));

            var parts = new List<string>
            {
                r.Cancelled ? L($"已取消：已导出 {r.Files.Count:N0} 个") : L($"已将 {r.Files.Count:N0} 个导出至 {folder}"),
            };
            if (skipped > 0) parts.Add(L($"已跳过 {skipped:N0} 个不在图库中的项目"));
            if (r.Failed.Count > 0)
                parts.Add(L($"{r.Failed.Count:N0} 个失败（{string.Join(L("、"), r.Failed.Take(3).Select(f => f.Name))}{(r.Failed.Count > 3 ? L(" 等") : "")}）"));
            if (r.NoExif > 0) parts.Add(L($"{r.NoExif:N0} 张无法仅移除所选信息，未写入 EXIF"));
            foreach (var (name, error) in r.Failed) App.LogCrash($"导出 {name}", new Exception(error));

            var first = r.Files.FirstOrDefault();
            ShowResult(string.Join(L("；"), parts), first is null ? null : L("打开文件夹"), first is null ? null : () =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{first}\"") { UseShellExecute = true })?.Dispose(); }
                catch (Exception) { }
                return Task.CompletedTask;
            });
        }
        finally
        {
            _exportCts = null;
        }
    }

    // ---------------- 分享 ----------------

    private void SelShare_Click(object sender, RoutedEventArgs e) => _ = ShareAsync(TimelineView.SelectedIds.ToList(), fromViewer: false);

    /// <summary>分享：选项（默认去掉位置）→ 导出到临时文件夹 → Windows 分享面板。</summary>
    private async Task ShareAsync(IReadOnlyList<long> ids, bool fromViewer)
    {
        if (_exportCts is not null || ids.Count == 0) return;
        void Say(string message) { if (fromViewer && Viewer.IsOpen) Viewer.ShowMessage(message); else ShowResult(message); }
        try
        {
            var (items, skipped) = await Vm.GetExportItemsAsync(ids);
            if (items.Count == 0)
            {
                Say(L("暂不支持分享不在图库中的文件。"));
                return;
            }
            var note = ExportNote(L("分享"), items, skipped);
            var options = await Controls.ExportOptionsDialog.ShowAsync(Content.XamlRoot, L("分享"), L("分享…"), AppSettings.ShareOptions, note);
            if (fromViewer && Viewer.IsOpen) Viewer.Focus(FocusState.Programmatic);
            if (options is null) return;
            AppSettings.ShareOptions = options;

            var folder = Platform.ShareSheet.NewTempFolder();
            using var cts = new CancellationTokenSource();
            _exportCts = cts;
            ExportBatch.Summary r;
            try
            {
                // 一张照片从大图分享：很快，大图上提示一句就行；改过的视频、多张：进度条（能取消）
                bool bar = items.Count > 1 || !fromViewer || items[0].IsEditedVideo;
                if (bar) ShowProgress(ProgressText(L("正在准备"), 0, items.Count), cts);
                else Viewer.ShowMessage(L("正在准备…"));
                var progress = new Progress<double>(n => { if (bar) ShowProgress(ProgressText(L("正在准备"), n, items.Count), cts); });
                r = await Task.Run(() => ExportBatch.RunAsync(items, folder, options, progress, cts.Token));
            }
            finally
            {
                _exportCts = null;
            }
            ResultBar.IsOpen = false;
            if (r.Cancelled || r.Files.Count == 0)
            {
                Say(r.Cancelled ? L("已取消分享") : L($"无法分享：{r.Failed.FirstOrDefault().Error}"));
                return;
            }
            bool allVideos = items.All(i => i.IsVideo);
            Platform.ShareSheet.Share(WinRT.Interop.WindowNative.GetWindowHandle(this), r.Files,
                r.Files.Count == 1 ? (allVideos ? L("分享视频") : L("分享照片")) : L($"分享 {r.Files.Count} 个{(allVideos ? L("视频") : L("文件"))}"));
            if (r.Failed.Count > 0) Say(L($"{r.Failed.Count:N0} 个准备失败，未分享"));
        }
        catch (Exception ex)
        {
            App.LogCrash("分享", ex);
            Say(L($"分享失败：{ex.Message}"));
        }
    }

    /// <summary>选项对话框上的说明：几张照片、几个视频（改过的视频要重新做，没改过的给原文件）。</summary>
    private static string ExportNote(string verb, IReadOnlyList<ExportItem> items, int skipped)
    {
        int videos = items.Count(i => i.IsVideo), edited = items.Count(i => i.IsEditedVideo), photos = items.Count - videos;
        var parts = new List<string>();
        if (photos > 0) parts.Add(photos == 1 ? L("一张照片（JPEG）") : L($"{photos:N0} 张照片（JPEG）"));
        if (videos > 0) parts.Add(videos == 1 ? L("一个视频") : L($"{videos:N0} 个视频"));
        var text = L($"{verb}{string.Join(L("和"), parts)}。");
        if (edited > 0)
            text += edited == videos ? L("已编辑的视频需重新编码为 MP4，较长的视频需要一些时间。") : L($"其中 {edited:N0} 个已编辑的视频需重新编码为 MP4，未编辑的视频将提供原文件。");
        else if (videos > 0)
            text += L("视频未经编辑，将提供原文件（尺寸和质量设置对视频无效，原有的拍摄时间和位置信息也会保留）。");
        if (skipped > 0) text += L($"将跳过 {skipped:N0} 个不在图库中的项目。");
        return text;
    }

    /// <summary>「正在导出 3 / 10」；只有一个时「正在导出 34%」。</summary>
    private static string ProgressText(string verb, double done, int count) =>
        count == 1 ? $"{verb} {Math.Clamp(done, 0, 1) * 100:0}%" : string.Create(Loc.Culture, $"{verb} {(int)done:N0} / {count:N0}");

    /// <summary>导出进度：一直开着（不自动关），带「取消」。</summary>
    private void ShowProgress(string message, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested) return;
        ResultBar.Message = message;
        if (ResultBar.ActionButton is not Button { Tag: CancellationTokenSource current } || !ReferenceEquals(current, cts))
        {
            var button = new Button { Content = L("取消"), Tag = cts };
            button.Click += (_, _) => { try { cts.Cancel(); } catch (ObjectDisposedException) { } ResultBar.Message = L("正在取消…"); };
            ResultBar.ActionButton = button;
        }
        ResultBar.IsOpen = true;
    }
}
