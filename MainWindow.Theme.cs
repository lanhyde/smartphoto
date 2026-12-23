using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SmartPhoto.ViewModels;
using Windows.UI;

namespace SmartPhoto;

/// <summary>
/// 外观：颜色模式（跟随系统 / 浅色 / 深色）和 Mica。
/// 主题设在 WindowRoot 上（Application.RequestedTheme 运行时改不了）；大图浏览和编辑器自己固定深色。
/// Mica 只铺在标题栏和侧边栏，照片区域（ContentHost）始终是不透明底色，免得壁纸的色调影响看照片。
/// </summary>
public sealed partial class MainWindow
{
    private void SetUpAppearance()
    {
        // Windows 11 才有 Mica；Windows 10 上标题栏 / 侧边栏保持 AppChromeBackgroundBrush 的纯色
        if (MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop();
            WindowRoot.Background = new SolidColorBrush(Colors.Transparent);
            AppTitleBar.Background = new SolidColorBrush(Colors.Transparent);
            Sidebar.Background = new SolidColorBrush(Colors.Transparent);
        }
        WindowRoot.ActualThemeChanged += (_, _) => UpdateCaptionButtonColors();
        ApplyColorMode(AppSettings.ColorMode);
    }

    /// <summary>0 = 跟随系统，1 = 浅色，2 = 深色。设置页改了会调这里，立即生效。</summary>
    public void ApplyColorMode(int mode)
    {
        WindowRoot.RequestedTheme = mode switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        UpdateCaptionButtonColors();
    }

    /// <summary>对话框不跟 WindowRoot 的主题走（它在弹出层里），打开前设成和窗口一样。</summary>
    public static ElementTheme CurrentTheme(XamlRoot? root) =>
        (root?.Content as FrameworkElement)?.ActualTheme ?? ElementTheme.Default;

    /// <summary>系统的最小化 / 最大化 / 关闭按钮不认 XAML 主题，按当前实际主题配色。</summary>
    private void UpdateCaptionButtonColors()
    {
        var tb = AppWindow.TitleBar;
        bool dark = WindowRoot.ActualTheme == ElementTheme.Dark;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (dark)
        {
            tb.ButtonForegroundColor = Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF4);
            tb.ButtonInactiveForegroundColor = Color.FromArgb(0xFF, 0x70, 0x71, 0x78);
            tb.ButtonHoverBackgroundColor = Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
            tb.ButtonHoverForegroundColor = Colors.White;
            tb.ButtonPressedBackgroundColor = Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF);
            tb.ButtonPressedForegroundColor = Colors.White;
        }
        else
        {
            tb.ButtonForegroundColor = Color.FromArgb(0xFF, 0x1B, 0x1C, 0x1F);
            tb.ButtonInactiveForegroundColor = Color.FromArgb(0xFF, 0x8A, 0x8C, 0x93);
            tb.ButtonHoverBackgroundColor = Color.FromArgb(0x10, 0x00, 0x00, 0x00);
            tb.ButtonHoverForegroundColor = Colors.Black;
            tb.ButtonPressedBackgroundColor = Color.FromArgb(0x08, 0x00, 0x00, 0x00);
            tb.ButtonPressedForegroundColor = Colors.Black;
        }
    }
}
