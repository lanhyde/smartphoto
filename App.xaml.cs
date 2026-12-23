using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using SmartPhoto.Core;
using SmartPhoto.Imaging;
using SmartPhoto.ViewModels;

namespace SmartPhoto;

public partial class App : Application
{
    private MainWindow? _window;

    private static string? s_crashLogPath;
    private static MainWindow? s_mainWindow;

    /// <summary>
    /// 另一个实例启动时（见 Program）：把已有窗口提到前台；如果是双击文件启动的，就在这个窗口里打开那个文件。
    /// 在后台线程上调用。
    /// </summary>
    public static void OnActivatedAgain(AppActivationArguments args)
    {
        var file = GetActivatedFile(args);
        var notification = Platform.AppNotifications.ArgumentsOf(args);
        var w = s_mainWindow;
        w?.DispatcherQueue.TryEnqueue(() =>
        {
            BringToFront(w);
            if (file is not null) w.OpenFile(file);
            if (notification is not null) w.HandleNotification(notification);
        });
    }

    /// <summary>应用开着时点了系统通知（后台线程上调用）：窗口提到前面，再按通知的按钮打开视频 / 在文件夹中显示。</summary>
    public static void OnNotificationInvoked(System.Collections.Generic.IDictionary<string, string> args)
    {
        var w = s_mainWindow;
        w?.DispatcherQueue.TryEnqueue(() =>
        {
            BringToFront(w);
            w.HandleNotification(args);
        });
    }

    private static void BringToFront(MainWindow w)
    {
        if (w.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p &&
            p.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
            p.Restore();
        w.Activate();
    }

    /// <summary>
    /// 激活参数里的文件：双击 / 「打开方式」走文件激活；命令行 <c>SmartPhoto.exe 路径</c> 走普通启动，参数就是路径。
    /// 不是文件启动时返回 null。
    /// </summary>
    private static string? GetActivatedFile(AppActivationArguments args)
    {
        try
        {
            if (args.Kind == ExtendedActivationKind.File &&
                args.Data is Windows.ApplicationModel.Activation.IFileActivatedEventArgs fa)
            {
                foreach (var item in fa.Files)
                    if (item is Windows.Storage.IStorageFile f && !string.IsNullOrEmpty(f.Path)) return f.Path;
                return null;
            }
            if (args.Kind == ExtendedActivationKind.Launch &&
                args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs la)
            {
                // 打包时是参数本身；不打包（MSI 版的文件关联）时是整个命令行，前面带着 exe 自己的路径
                foreach (var arg in SplitCommandLine(la.Arguments))
                    if (!arg.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(arg)) return Path.GetFullPath(arg);
            }
        }
        catch (Exception ex)
        {
            LogCrash("激活参数", ex);
        }
        return null;
    }

    /// <summary>按 Windows 命令行的规则拆参数（双引号括起来的算一个，不处理转义的引号：路径里不会有）。</summary>
    internal static List<string> SplitCommandLine(string? line)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(line)) return args;
        var cur = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (var c in line)
        {
            if (c == '"') { quoted = !quoted; any = true; }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) { args.Add(cur.ToString()); cur.Clear(); any = false; }
            }
            else { cur.Append(c); any = true; }
        }
        if (any) args.Add(cur.ToString());
        return args;
    }

    public App()
    {
        // 崩溃日志：未处理异常写到数据目录的 crash.log，方便事后排查（不吞掉异常）。
        // AppDomain 的处理器要在 InitializeComponent 之前挂上：App.xaml 解析失败也能记下来
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("AppDomain", e.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) => LogCrash("未观察的 Task", e.Exception);

        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            // 这里抛出的异常会穿过 Application.Start 的原生回调变成 fail-fast，AppDomain 的处理器收不到
            LogCrash("App.xaml", ex);
            throw;
        }
        UnhandledException += (_, e) => LogCrash("UI 线程", e.Exception);
    }

    internal static void LogCrash(string source, Exception? ex)
    {
        try
        {
            var path = s_crashLogPath ?? Path.Combine(GetDataDirectory(), "crash.log");
            File.AppendAllText(path, $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{source}]\n{ex}\n\n");
        }
        catch { }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var dataDir = GetDataDirectory();
        s_crashLogPath = Path.Combine(dataDir, "crash.log");
        bool libraryExisted = File.Exists(Path.Combine(dataDir, "library.db"));
        Localization.LanguageStartup.Apply(existingUser: libraryExisted);
        var library = new LibraryService(dataDir, new WicThumbnailEncoder(),
            Path.Combine(AppContext.BaseDirectory, "Assets", "geo", "places.bin.gz"), new WicImageHasher(),
            new WinRtOcrRecognizer(),
            Path.Combine(AppContext.BaseDirectory, "Assets", "models"), new WicFaceImageSource(),
            Imaging.WicFaceImageSource.DecodeThumbnailAsync,
            Path.Combine(AppContext.BaseDirectory, "Assets", "lookup", "labels.bin.gz"));
        // 照片旁边的 sidecar（docs/design/sidecar.md）：写不进去、读不了的记在 LocalState\sidecar.log
        // 导入的 LUT 滤镜（docs/design/lut-histogram.md）
        Imaging.LutCache.Library = new Core.Editing.LutLibrary(Path.Combine(dataDir, "luts"));
        var sidecarLog = Path.Combine(dataDir, "sidecar.log");
        library.Sidecars.Log = library.Scanner.Log = (line, ex) =>
        {
            try { File.AppendAllText(sidecarLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{(ex is null ? "" : " · " + ex.Message)}{Environment.NewLine}"); }
            catch { }
        };
        library.SetSidecarsEnabled(ViewModels.AppSettings.SaveSidecars);
        library.Sidecars.Start();
        var vm = new MainViewModel(library);

        _window = new MainWindow(vm);
        s_mainWindow = _window;
        _window.BeginSetup(libraryExisted);   // 第一次打开的向导（docs/design/i18n-setup-wizard.md 第 2 节）
        _window.Activate();

        // 双击图片启动：先把图片显示出来，图库在后台初始化（载入完会再和库里的记录对上）
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        if (GetActivatedFile(activation) is { } file)
            _window.OpenFile(file);
        // 应用关着时点了系统通知（第 14 节）：照样打开视频 / 在文件夹中显示
        if (Platform.AppNotifications.ArgumentsOf(activation) is { } notification)
            _window.HandleNotification(notification);

        await vm.InitializeAsync();
        _window.AfterInitializeSetup();
    }

    /// <summary>打包运行时用应用自己的 LocalFolder；不打包运行时退回 %LocalAppData%\SmartPhoto。</summary>
    internal static string GetDataDirectory()
    {
        string root;
        try
        {
            root = Windows.Storage.ApplicationData.Current.LocalFolder.Path;
        }
        catch (Exception)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartPhoto");
        }
        if (TestProfile is { } p)
        {
            var dir = Path.Combine(root, "profiles", p);
            Directory.CreateDirectory(dir);
            return dir;
        }
        return root;
    }

    private static string? s_testProfile;
#if DEBUG
    private static bool s_testProfileRead;
#endif

    /// <summary>
    /// 调试版：LocalState\test-profile.txt 里写一个名字，这次运行就像一个全新的用户（数据在 LocalState\profiles\名字，
    /// 设置在单独的一组里），用来试第一次打开的向导，不动真的图库和设置。发布版永远是 null。
    /// </summary>
    internal static string? TestProfile
    {
        get
        {
#if DEBUG
            if (!s_testProfileRead)
            {
                s_testProfileRead = true;
                try
                {
                    var flag = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "test-profile.txt");
                    if (File.Exists(flag) && File.ReadAllText(flag).Trim() is { Length: > 0 } name
                        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                        s_testProfile = name;
                }
                catch (Exception) { }
            }
#endif
            return s_testProfile;
        }
    }

    /// <summary>
    /// 重新打开应用（换了界面语言以后）。先放开「只运行一个实例」的登记，不然新进程会把自己转给正在退出的这个。
    /// 成功时这个进程马上结束；失败时返回原因。
    /// </summary>
    internal static string? Restart()
    {
        try
        {
            AppInstance.GetCurrent().UnregisterKey();
            var reason = AppInstance.Restart("");
            return reason.ToString();
        }
        catch (Exception ex)
        {
            LogCrash("重新打开", ex);
            return ex.Message;
        }
    }
}
