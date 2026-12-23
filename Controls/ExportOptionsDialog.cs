using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Metadata;

namespace SmartPhoto.Controls;

/// <summary>
/// 导出 / 分享的选项对话框（docs/design/export-share.md 第 2 节）：尺寸、质量、去掉位置、去掉相机和设备信息。
/// </summary>
internal static class ExportOptionsDialog
{
    /// <returns>选好的选项；取消时 null。</returns>
    public static async Task<ExportOptions?> ShowAsync(XamlRoot root, string title, string primaryText, ExportOptions initial, string? note = null)
    {
        var panel = new StackPanel { Spacing = 14, MinWidth = 380 };
        if (note is not null)
            panel.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 });

        // 一列：RadioButtons 多列时是先往下排再换列，四个尺寸会排成「原尺寸 2048 / 3840 1080」，顺序乱
        var sizes = new RadioButtons { Header = L("尺寸"), MaxColumns = 1 };
        foreach (var s in ExportOptions.SizeChoices)
            sizes.Items.Add(s is { } px ? L($"长边 {px} 像素") : L("原始尺寸"));
        sizes.SelectedIndex = System.Math.Max(0, System.Array.IndexOf(ExportOptions.SizeChoices, initial.MaxLongSide));
        panel.Children.Add(sizes);

        var quality = new RadioButtons { Header = L("质量"), MaxColumns = 2 };
        quality.Items.Add(L("高"));
        quality.Items.Add(L("标准（文件大小约减半）"));
        quality.SelectedIndex = initial.Quality < (ExportOptions.HighQuality + ExportOptions.StandardQuality) / 2 ? 1 : 0;
        panel.Children.Add(quality);

        var privacy = new StackPanel { Spacing = 2 };
        privacy.Children.Add(new TextBlock { Text = L("隐私"), Margin = new Thickness(0, 0, 0, 4) });
        var location = new CheckBox { Content = L("移除位置"), IsChecked = initial.RemoveLocation };
        var device = new CheckBox { Content = L("移除相机和设备信息（品牌型号、镜头、序列号）"), IsChecked = initial.RemoveDeviceInfo };
        privacy.Children.Add(location);
        privacy.Children.Add(device);
        privacy.Children.Add(new TextBlock
        {
            Text = L("拍摄时间和曝光参数将保留。原图不会被修改。"),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 4, 0, 0),
        });
        panel.Children.Add(privacy);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = title,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = primaryText,
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        return new ExportOptions(
            ExportOptions.SizeChoices.ElementAtOrDefault(sizes.SelectedIndex),
            quality.SelectedIndex == 1 ? ExportOptions.StandardQuality : ExportOptions.HighQuality,
            location.IsChecked == true,
            device.IsChecked == true);
    }
}
