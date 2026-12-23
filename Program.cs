using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace SmartPhoto;

/// <summary>
/// 自定义入口：保证只运行一个实例。两个实例同时扫描、同时写缩略图缓存会互相冲突，
/// 第二次启动时把激活转给已经在运行的那个，然后退出。
/// （项目里定义了 DISABLE_XAML_GENERATED_MAIN，所以不再生成默认的 Main。）
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        if (RedirectToExistingInstance())
            return 0;

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }

    private static bool RedirectToExistingInstance()
    {
        var mainInstance = AppInstance.FindOrRegisterForKey("main");
        if (mainInstance.IsCurrent)
        {
            mainInstance.Activated += (_, e) => App.OnActivatedAgain(e);
            // 系统通知（docs/design/memory-export.md 第 14 节）：应用开着时点了通知在这个进程里收到
            Platform.AppNotifications.Register(App.OnNotificationInvoked);
            return false;
        }

        // 在后台线程上等待转交完成，避免在 STA 线程上阻塞 COM 调用
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        Task.Run(() => mainInstance.RedirectActivationToAsync(activation).AsTask()).Wait();
        return true;
    }
}
