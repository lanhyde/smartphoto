using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 大图里的视频（docs/design/video-edit.md 第 7、9 节）：
///   · 「导出」：改过的问「改好的视频（MP4）」还是「原视频」；没改过的直接拷贝原文件。
///     改好的在后台做，提示里有进度和「取消」；遵守导出设置里的「去掉位置」。
///   · 右键「存这一帧为照片」：现在这一帧（套编辑）存成 JPEG 放在视频旁边。
/// </summary>
public sealed partial class PhotoViewer
{
    private CancellationTokenSource? _videoExportCts;

    /// <summary>这个视频改过（剪、画面、声音）。</summary>
    private bool CurrentVideoEdited => _currentRecipe?.ForVideo() is { IsIdentity: false };

    /// <summary>「导出」按在视频上。</summary>
    private void ExportVideoFile_Click(FrameworkElement anchor)
    {
        if (!CurrentVideoEdited) { _ = ExportVideoFileAsync(original: true); return; }
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var edited = new MenuFlyoutItem { Text = L("导出编辑后的视频（MP4）…"), Icon = new FontIcon { Glyph = "" } };
        edited.Click += (_, _) => _ = ExportVideoFileAsync(original: false);
        var original = new MenuFlyoutItem { Text = L("导出原视频…"), Icon = new FontIcon { Glyph = "" } };
        original.Click += (_, _) => _ = ExportVideoFileAsync(original: true);
        menu.Items.Add(edited);
        menu.Items.Add(original);
        menu.ShowAt(anchor);
    }

    private async Task ExportVideoFileAsync(bool original)
    {
        if (!CanEdit || _videoExportCts is not null) return;
        var photo = _index.Photos[_current];
        if (!photo.IsVideo) return;
        var source = _index.GetFullPath(_current);
        var folder = Path.GetDirectoryName(source) ?? "";
        var ext = original ? Path.GetExtension(source) : ".mp4";
        var recipe = _currentRecipe;
        _videoPlayer?.Pause();
        UpdateVideoChrome();

        string? dest;
        try
        {
            var picker = new FileSavePicker(HostWindowId)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(ExportNaming.SuggestFileName(source, folder, ext)),
                DefaultFileExtension = ext,
                SuggestedFolder = folder,
            };
            picker.FileTypeChoices.Add(original ? L("视频") : L("MP4 视频"), new List<string> { ext });
            dest = (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception ex)
        {
            ShowToast(L($"无法打开保存对话框：{ex.Message}"));
            return;
        }
        Focus(FocusState.Programmatic);
        if (string.IsNullOrEmpty(dest)) return;
        if (string.Equals(Path.GetFullPath(dest), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
        {
            ShowToast(L("无法覆盖原视频，请使用其他文件名。"));
            return;
        }

        using var cts = new CancellationTokenSource();
        _videoExportCts = cts;
        try
        {
            var taken = TakenInfo is { } f ? await Task.Run(() => f(photo.Id)) : default;
            var item = new ExportItem(photo.Id, source, null, original ? null : recipe, null, IsVideo: true, Taken: taken);
            ShowToast(original ? L("正在导出…") : L("正在导出 0%"), autoHide: false);
            if (!original)
            {
                ToastAction.Content = L("取消");
                ToastAction.Visibility = Visibility.Visible;
                _toastAction = () => { cts.Cancel(); return Task.CompletedTask; };
            }
            var progress = new Progress<double>(v =>
            {
                if (!cts.IsCancellationRequested && _videoExportCts == cts) ToastText.Text = L($"正在导出 {Math.Clamp(v, 0, 1) * 100:0}%");
            });
            bool removeLocation = ViewModels.AppSettings.ExportOptions.RemoveLocation;
            await Task.Run(() => ExportBatch.ExportVideoAsync(item, dest, removeLocation, progress, cts.Token));
            ShowToast(L($"已导出{(original ? L("原视频") : L("编辑后的视频"))}\n{dest}"));
        }
        catch (OperationCanceledException)
        {
            ShowToast(L("已取消导出"));
        }
        catch (Exception ex)
        {
            App.LogCrash("导出视频", ex);
            ShowToast(L($"导出失败：{ex.Message}"));
        }
        finally
        {
            _videoExportCts = null;
        }
    }

    /// <summary>右键「存这一帧为照片」：只有放着视频时。</summary>
    private bool CanSaveVideoFrame => CanEdit && !IsTrashMode && IsVideoShown && _videoPlayer is not null;

    private async void SaveFrameItem_Click(object sender, RoutedEventArgs e)
    {
        if (!CanSaveVideoFrame) return;
        var photo = _index.Photos[_current];
        var path = _index.GetFullPath(_current);
        _videoPlayer!.Pause();
        UpdateVideoChrome();
        // 剪过的：播放器的时间从剪的开头算
        var recipe = _currentRecipe?.ForVideo() ?? EditRecipe.Identity;
        double start = recipe.Video.IsTrimmed && photo.DurationMs > 0 ? VideoTrim.Range(recipe.Video, photo.DurationMs).Start : 0;
        int ms = (int)Math.Round(start + _videoPlayer.PlaybackSession.Position.TotalMilliseconds);
        ShowToast(L("正在保存此帧…"), autoHide: false);
        try
        {
            var name = await SaveVideoFrameAsync(photo.Id, path, ms, recipe);
            ShowToast(L($"已保存为「{name}」，与视频文件位于同一目录"));
        }
        catch (Exception ex)
        {
            ShowToast(L($"保存失败：{ex.Message}"));
        }
    }
}
