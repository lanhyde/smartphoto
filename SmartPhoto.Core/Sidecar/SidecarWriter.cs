using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Sidecar;

/// <summary>
/// 后台把「待写」的 sidecar 写出去（docs/design/sidecar.md 3.1）。
/// 每 2 秒看一次有没有待写的：连着拖滑块、批量改几百张时自然合成一次写。
/// 写不进去（只读、U 盘拔了、网盘离线）的保持待写，那张 5 分钟内不再试；扫描完调 <see cref="RetryFailedNow"/> 马上再试。
/// </summary>
public sealed class SidecarWriter : IDisposable
{
    private static readonly TimeSpan s_interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_backoff = TimeSpan.FromMinutes(5);
    private const int BatchSize = 200;

    private readonly LibraryDatabase _db;
    private readonly Dictionary<long, (DateTime Until, string Folder)> _failed = new();
    private readonly object _gate = new();
    /// <summary>最近写过 / 删过的 sidecar（路径 → 时间）：文件夹监听看到它们的变化时不用重扫。</summary>
    private readonly Dictionary<string, DateTime> _recent = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan s_recentWindow = TimeSpan.FromSeconds(10);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public SidecarWriter(LibraryDatabase db, Action<string, Exception?>? log = null)
    {
        _db = db;
        Log = log;
    }

    /// <summary>写不进去、没有覆盖时的日志。</summary>
    public Action<string, Exception?>? Log { get; set; }

    /// <summary>设置里的开关。关着时什么都不写（待写照样累积，打开后一起写）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>暂时写不进去的照片所在的文件夹（诊断用）。</summary>
    public IReadOnlyList<string> FailedFolders
    {
        get { lock (_gate) return _failed.Values.Select(f => f.Folder).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); }
    }

    /// <summary>这个 sidecar 是不是 10 秒内自己写的或删的（文件夹监听用：自己写的不引起重扫）。</summary>
    public bool WroteRecently(string sidecarPath)
    {
        lock (_gate) return _recent.TryGetValue(sidecarPath, out var at) && DateTime.UtcNow - at < s_recentWindow;
    }

    private void Remember(string sidecarPath)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (_recent.Count > 1000)
                foreach (var old in _recent.Where(kv => now - kv.Value >= s_recentWindow).Select(kv => kv.Key).ToList())
                    _recent.Remove(old);
            _recent[sidecarPath] = now;
        }
    }

    public void Start()
    {
        if (_loop is not null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(s_interval);
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    try { FlushOnce(ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { Log?.Invoke("sidecar 写出", ex); }
                }
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    public void RetryFailedNow()
    {
        lock (_gate) _failed.Clear();
    }

    /// <summary>把现在待写的都写一遍（跳过暂时写不进去的），返回写了（或删了）几个文件。</summary>
    public int FlushOnce(CancellationToken ct = default)
    {
        if (!Enabled) return 0;
        int done = 0;
        var now = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            var batch = _db.GetPendingSidecars(BatchSize + FailedCount);
            var todo = batch.Where(p => !IsBackedOff(p.Id, now)).ToList();
            if (todo.Count == 0) break;
            foreach (var p in todo)
            {
                ct.ThrowIfCancellationRequested();
                if (WriteOne(p)) done++;
            }
            if (batch.Count < BatchSize + FailedCount) break;
        }
        return done;
    }

    private int FailedCount { get { lock (_gate) return _failed.Count; } }

    private bool IsBackedOff(long id, DateTime now)
    {
        lock (_gate)
        {
            if (!_failed.TryGetValue(id, out var f)) return false;
            if (f.Until > now) return true;
            _failed.Remove(id);
            return false;
        }
    }

    private bool WriteOne(PendingSidecar p)
    {
        var sidecarPath = SidecarFile.PathFor(p.PhotoPath);
        try
        {
            if (p.Data is null)
            {
                // 数据库里的配方是新版本程序写的，表示不了：不碰文件
                _db.MarkSidecarWritten(p.Id, p.UserDataAtTicks, ExistingMTime(sidecarPath));
                return false;
            }
            if (!File.Exists(p.PhotoPath))
            {
                // 照片不在了（下次扫描会标成已删除）：不在空处留一个孤零零的 sidecar
                MarkFailed(p);
                return false;
            }
            Remember(sidecarPath);   // 先记下：监听的事件可能比 TryWrite 返回还早到
            if (SidecarFile.TryWrite(p.PhotoPath, p.Data, out var mtime))
            {
                _db.MarkSidecarWritten(p.Id, p.UserDataAtTicks, mtime);
                return true;
            }
            // 已有的 sidecar 是新版本写的或者不是我们的：不覆盖，记成看过
            Log?.Invoke($"sidecar 没有覆盖（新版本或不认识的格式）：{sidecarPath}", null);
            _db.MarkSidecarWritten(p.Id, p.UserDataAtTicks, ExistingMTime(sidecarPath));
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MarkFailed(p);
            Log?.Invoke($"sidecar 暂时写不进去：{sidecarPath}", ex);
            return false;
        }
    }

    private void MarkFailed(PendingSidecar p)
    {
        lock (_gate) _failed[p.Id] = (DateTime.UtcNow + s_backoff, Path.GetDirectoryName(p.PhotoPath) ?? "");
    }

    private static long? ExistingMTime(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : null;

    public void Dispose()
    {
        _cts?.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _cts?.Dispose();
    }
}
