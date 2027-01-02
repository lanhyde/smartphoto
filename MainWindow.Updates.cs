using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Platform;
using SmartPhoto.Views;

namespace SmartPhoto;

/// <summary>「有新版本」的提示条（docs/design/update-and-purpose.md 第 2 节）。在图库上面，看大图、放幻灯片时被盖住，不打断。</summary>
public sealed partial class MainWindow
{
    private Version? _newVersion;

    /// <summary>图库载入完、向导做完以后调用。</summary>
    private void StartUpdates()
    {
        UpdateService.Found += v =>
        {
            if (_newVersion == v && UpdateBar.IsOpen) return;
            _newVersion = v;
            var now = AppInfo.Version;
            UpdateBar.Message = L($"有新版本 {v}，当前版本为 {$"{now.Major}.{now.Minor}.{now.Build}"}。");
            UpdateBarButtons.Visibility = Visibility.Visible;
            UpdateBar.IsOpen = true;
        };
        if (!UpdateService.Start(DispatcherQueue)) return;
        UpdateBar.Message = L("SmartPhoto 将每天检查一次新版本，仅读取公开的版本号，不发送照片或使用情况。可在「设置 › 关于」中关闭。");
        UpdateBarButtons.Visibility = Visibility.Collapsed;
        UpdateBar.IsOpen = true;
    }

    private void UpdateView_Click(object sender, RoutedEventArgs e) => SettingsView.OpenDownloadPage();

    private void UpdateSkip_Click(object sender, RoutedEventArgs e)
    {
        if (_newVersion is { } v) UpdateService.Skip(v);
        UpdateBar.IsOpen = false;
    }

    private void UpdateBar_Close(InfoBar sender, object args)
    {
        if (_newVersion is not null) UpdateService.Snooze();
    }
}
