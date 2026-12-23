using System;
using System.Collections.Generic;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace SmartPhoto.Platform;

/// <summary>
/// Windows 的系统通知（docs/design/memory-export.md 第 14 节）：导出视频导完时窗口不在最前面就弹一条。
/// 用 Windows App SDK 的 <see cref="AppNotificationManager"/>；打包的应用在 Package.appxmanifest 里注册了通知的 COM 激活。
/// <para>
/// 点了通知：应用开着时在这个进程里收到 <see cref="AppNotificationManager.NotificationInvoked"/>；
/// 应用关着时系统启动应用，激活的种类是 <see cref="ExtendedActivationKind.AppNotification"/>（<see cref="ArgumentsOf"/>）。
/// 参数：action = show（点通知本身）/ open / reveal，path = 视频文件。
/// </para>
/// </summary>
internal static class AppNotifications
{
    public const string ActionKey = "action", PathKey = "path";
    public const string Show = "show", Open = "open", Reveal = "reveal";

    private static bool s_registered;

    /// <summary>主实例启动时注册一次。<paramref name="invoked"/> 在后台线程上调用。</summary>
    public static void Register(Action<IDictionary<string, string>> invoked)
    {
        if (s_registered) return;
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, e) => invoked(e.Arguments);
            AppNotificationManager.Default.Register();
            s_registered = true;
        }
        catch (Exception ex) { App.LogCrash("注册系统通知", ex); }
    }

    /// <summary>点通知启动的应用：通知带的参数；别的方式启动返回 null。</summary>
    public static IDictionary<string, string>? ArgumentsOf(AppActivationArguments args)
    {
        try
        {
            return args.Kind == ExtendedActivationKind.AppNotification && args.Data is AppNotificationActivatedEventArgs n ? n.Arguments : null;
        }
        catch (Exception ex)
        {
            App.LogCrash("通知的激活参数", ex);
            return null;
        }
    }

    /// <summary>「视频导出完成」：标题、一行说明；「打开」「在文件夹中显示」。</summary>
    public static void ShowVideoDone(string title, string message, string path) =>
        Send(new AppNotificationBuilder()
            .AddArgument(ActionKey, Show)
            .AddText(title)
            .AddText(message)
            .AddButton(new AppNotificationButton(L("打开")).AddArgument(ActionKey, Open).AddArgument(PathKey, path))
            .AddButton(new AppNotificationButton(L("在文件夹中显示")).AddArgument(ActionKey, Reveal).AddArgument(PathKey, path)));

    /// <summary>出错了：标题、原因；点了把窗口提到前面。</summary>
    public static void ShowFailed(string title, string message) =>
        Send(new AppNotificationBuilder().AddArgument(ActionKey, Show).AddText(title).AddText(message));

    private static void Send(AppNotificationBuilder builder)
    {
        if (!s_registered) return;
        try
        {
            // 系统设置里关掉了这个应用的通知就不发
            if (AppNotificationManager.Default.Setting != AppNotificationSetting.Enabled) return;
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception ex) { App.LogCrash("系统通知", ex); }
    }
}
