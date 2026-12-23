using SmartPhoto.Core.Sidecar;

namespace SmartPhoto.Core.Scanning;

/// <summary>
/// 监听图库文件夹（docs/design/folder-watch.md 2.2）：每个文件夹一个 <see cref="FileSystemWatcher"/>（含子文件夹）。
/// 只关心支持的照片 / 视频格式、sidecar 和文件夹本身；有变化后等 <see cref="Debounce"/> 没有新变化再回调一次
/// （一次拷几百张只回调一次）。监听丢了事件（缓冲区满、U 盘拔了）也回调：调用方整个重扫。
/// </summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly object _gate = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Timer _timer;
    private readonly Func<string, bool>? _ignore;
    private bool _disposed;

    /// <param name="ignore">这个路径的变化不算（自己刚写的 sidecar）。</param>
    public FolderWatcher(Func<string, bool>? ignore = null, TimeSpan? debounce = null)
    {
        _ignore = ignore;
        Debounce = debounce ?? TimeSpan.FromSeconds(3);
        _timer = new Timer(_ => Fire(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public TimeSpan Debounce { get; }

    /// <summary>有变化（防抖之后）。在线程池线程上调用。</summary>
    public event Action? Changed;

    /// <summary>正在监听的文件夹（诊断用）。</summary>
    public IReadOnlyList<string> Folders
    {
        get { lock (_gate) return _watchers.Select(w => w.Path).ToList(); }
    }

    /// <summary>换成监听这些文件夹（不存在的跳过：U 盘没插）。</summary>
    public void Watch(IEnumerable<string> folders)
    {
        lock (_gate)
        {
            if (_disposed) return;
            StopAll();
            foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(folder)) continue;
                try
                {
                    var w = new FileSystemWatcher(folder)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                                       | NotifyFilters.Size | NotifyFilters.Attributes,
                        InternalBufferSize = 64 * 1024,
                    };
                    w.Created += OnEvent;
                    w.Changed += OnEvent;
                    w.Deleted += OnEvent;
                    w.Renamed += OnRenamed;
                    w.Error += (_, _) => Kick();   // 丢了事件：整个重扫
                    w.EnableRaisingEvents = true;
                    _watchers.Add(w);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    // 监听不了（网络位置之类）：手动「重新扫描」照样能用
                }
            }
        }
    }

    /// <summary>这个路径的变化要不要管：支持的照片 / 视频、sidecar、没有扩展名的（多半是文件夹）；临时文件不管。</summary>
    public static bool IsRelevant(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Length == 0 || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
        return SupportedFormats.TryGetFormat(name, out _) || SidecarFile.IsSidecarName(name) || Path.GetExtension(name).Length == 0;
    }

    private void OnEvent(object sender, FileSystemEventArgs e)
    {
        if (IsRelevant(e.FullPath) && _ignore?.Invoke(e.FullPath) != true) Kick();
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        // 改名：旧名字或新名字有一个相关就算（「IMG_1.JPG.tmp」改名成「IMG_1.JPG」）
        if ((IsRelevant(e.FullPath) || IsRelevant(e.OldFullPath)) && _ignore?.Invoke(e.FullPath) != true) Kick();
    }

    private void Kick()
    {
        lock (_gate)
        {
            if (!_disposed) _timer.Change(Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire()
    {
        try { Changed?.Invoke(); }
        catch (Exception) { /* 回调自己记日志 */ }
    }

    private void StopAll()
    {
        foreach (var w in _watchers)
        {
            w.EnableRaisingEvents = false;
            w.Dispose();
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopAll();
            _timer.Dispose();
        }
    }
}
