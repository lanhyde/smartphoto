using System;
using Microsoft.UI.Dispatching;
using Windows.Devices.Enumeration;

namespace SmartPhoto.Import;

/// <summary>
/// 监听手机插拔（DeviceWatcher，和 <see cref="WpdDeviceSource.DeviceSelector"/> 同一个选择器）。
/// 插上、拔掉之后 1 秒（等设备稳定、合并连续的事件）在 UI 线程上触发 <see cref="DevicesChanged"/>。
/// </summary>
public sealed partial class DeviceMonitor : IDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly DeviceWatcher _watcher;
    private readonly DispatcherQueueTimer _debounce;
    private bool _enumerated;

    public DeviceMonitor(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _debounce = dispatcher.CreateTimer();
        _debounce.Interval = TimeSpan.FromSeconds(1);
        _debounce.IsRepeating = false;
        _debounce.Tick += (_, _) => DevicesChanged?.Invoke(this, EventArgs.Empty);

        _watcher = DeviceInformation.CreateWatcher(WpdDeviceSource.DeviceSelector);
        _watcher.Added += (_, info) =>
        {
            ImportLog.Write(L($"设备已连接：{info.Name} {info.Id}"));
            Changed();
        };
        _watcher.Removed += (_, update) =>
        {
            ImportLog.Write(L($"设备已移除：{update.Id}"));
            // 马上告诉外面别再碰它（每碰一次 Windows 就弹一个「设备没有响应」对话框），不等防抖
            _dispatcher.TryEnqueue(() => DeviceRemoved?.Invoke(this, update.Id));
            Changed();
        };
        _watcher.EnumerationCompleted += (_, _) =>
        {
            _enumerated = true;
            Changed();   // 启动时已经连着的设备
        };
    }

    /// <summary>设备增加或减少（UI 线程，防抖 1 秒）。</summary>
    public event EventHandler? DevicesChanged;

    /// <summary>某个设备接口被移除（UI 线程，立即）。参数是接口 ID。</summary>
    public event EventHandler<string>? DeviceRemoved;

    public void Start()
    {
        if (_watcher.Status is DeviceWatcherStatus.Created or DeviceWatcherStatus.Stopped or DeviceWatcherStatus.Aborted)
            _watcher.Start();
    }

    private void Changed()
    {
        if (!_enumerated) return;   // 初次枚举期间的 Added 等 EnumerationCompleted 一起报
        _dispatcher.TryEnqueue(() =>
        {
            _debounce.Stop();
            _debounce.Start();
        });
    }

    public void Dispose()
    {
        if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            _watcher.Stop();
    }
}
