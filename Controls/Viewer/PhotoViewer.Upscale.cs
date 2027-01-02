using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Controls.Viewer;

/// <summary>查看器里的「放大照片…」（docs/design/upscale.md）：对话框里选倍数、看效果，存成原图旁边的新照片。</summary>
public sealed partial class PhotoViewer
{
    /// <summary>图库里的静态照片；视频、最近删除、图库外的文件不行。</summary>
    private bool CanUpscale => AppPurpose.IsFull && CanEdit && !IsTrashMode && !IsLoose(_current) && !_index.Photos[_current].IsVideo;

    private async void Upscale_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUpscale) return;
        long id = _index.Photos[_current].Id;
        var path = _index.GetFullPath(_current);
        try
        {
            var recipe = await Task.Run(() => GetRecipe(id));
            var overrides = ExportOverrides is { } get ? await Task.Run(() => get(id)) : null;
            // 人脸框是转正后原图上的：裁剪、旋转过就对不上了，预览用画面中央
            (double X, double Y)? center = null;
            if (recipe is null or { Geometry.IsIdentity: true, KeyFrameMs: null } && FaceBoxes is { } fb)
            {
                var faces = await Task.Run(() => fb(id));
                if (faces.Count > 0)
                {
                    var f = faces.MaxBy(f => f.W * f.H);
                    center = (f.X + f.W / 2, f.Y + f.H / 2);
                }
            }
            var saved = await UpscaleDialog.ShowAsync(XamlRoot, path, recipe, () => LiveVideoFor(id, recipe), overrides, center);
            if (saved is not { } s) return;
            ShowToast(L($"已保存为「{Path.GetFileName(s.Path)}」（{s.Result.Width} × {s.Result.Height}），与原图位于同一目录")
                + (s.Result.ExifTooLarge ? L("（原图的 EXIF 过大，导出的文件中不含拍摄时间、位置等信息）") : ""));
        }
        catch (Exception ex)
        {
            App.LogCrash("放大照片", ex);
            ShowToast(L($"放大失败：{ex.Message}"));
        }
        finally
        {
            Focus(FocusState.Programmatic);
        }
    }
}
