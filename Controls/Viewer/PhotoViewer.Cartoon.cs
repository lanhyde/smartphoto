using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Viewer;

/// <summary>查看器里的「卡通化…」（docs/design/cartoon-generative.md）：对话框里选风格、生成，存成原图旁边的新照片。</summary>
public sealed partial class PhotoViewer
{
    /// <summary>条件和放大照片一样，还要这个版本带着计算程序（只有 x64 版有）。</summary>
    private bool CanCartoon => CanUpscale && CartoonService.IsAvailable;

    private async void Cartoon_Click(object sender, RoutedEventArgs e)
    {
        if (!CanCartoon) return;
        long id = _index.Photos[_current].Id;
        var path = _index.GetFullPath(_current);
        try
        {
            var recipe = await Task.Run(() => GetRecipe(id));
            var overrides = ExportOverrides is { } get ? await Task.Run(() => get(id)) : null;
            var saved = await CartoonDialog.ShowAsync(XamlRoot, path, recipe, () => LiveVideoFor(id, recipe), overrides);
            if (saved is not { } s) return;
            ShowToast(L($"已保存为「{Path.GetFileName(s.Path)}」（{s.Result.Width} × {s.Result.Height}），与原图位于同一目录")
                + (s.Result.ExifTooLarge ? L("（原图的 EXIF 过大，导出的文件中不含拍摄时间、位置等信息）") : ""));
        }
        catch (Exception ex)
        {
            App.LogCrash("卡通化", ex);
            ShowToast(L($"卡通化失败：{ex.Message}"));
        }
        finally
        {
            Focus(FocusState.Programmatic);
        }
    }
}
