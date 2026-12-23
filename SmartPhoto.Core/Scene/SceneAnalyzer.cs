using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;

namespace SmartPhoto.Core.Scene;

/// <summary>
/// 拿一张照片的缩略图（docs/design/scene-search.md 第 6 节：用缩略图，不解码原图）。Windows 上的实现在应用项目里
/// （<see cref="ThumbnailService.RequestAsync"/> + 解码 JPEG）。
/// 缩略图生成不了返回 null（这次跳过）；读不了文件抛 <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>
/// （这次跳过）；解不了抛别的异常（记为失败）。
/// </summary>
public interface ISceneImageSource
{
    Task<BgraImage?> LoadAsync(ThumbnailKey key, CancellationToken ct);
}

/// <summary>一张图 → 内容特征（真的实现是 <see cref="OnnxSceneEngine"/>；测试用假的）。</summary>
public interface ISceneEngine : IDisposable
{
    InferenceDevice Device { get; }
    float[] Encode(BgraImage image);
}

/// <summary>用 <see cref="SceneImageEncoder"/> 编码。</summary>
public sealed class OnnxSceneEngine(SceneImageEncoder encoder) : ISceneEngine
{
    public InferenceDevice Device => encoder.Device;
    public float[] Encode(BgraImage image) => encoder.Encode(image);
    public void Dispose() => encoder.Dispose();
}

public enum ScenePhase { Idle, Waiting, Loading, Analyzing, Unavailable, Off }

public sealed record SceneAnalysisStatus(ScenePhase Phase, int Done, int Total, InferenceDevice? Device, string? LastError);

/// <summary>
/// 后台按内容分析照片（式样书第 6 节）。一个工作线程，新照片优先；<see cref="IsPaused"/> 为 true 时
/// （扫描、导入、补缩略图、重复分析、文字识别、人物识别、私密相册在移动）在两张之间停下来等。
/// 模型要做的时候才加载，做完一轮就释放。DirectML 出错时换 CPU 再试一次。
/// 模型包没下载（或坏了）时不做，状态是 <see cref="ScenePhase.Unavailable"/>；下载好以后 <see cref="Request"/> 一下就开始。
/// </summary>
public sealed class SceneAnalyzer : IAsyncDisposable
{
    private const int PageSize = 200;
    /// <summary>每分析这么多张通知一次（搜索用的特征重新读）。</summary>
    private const int NotifyEvery = 500;
    private static readonly TimeSpan s_pausePoll = TimeSpan.FromSeconds(1);

    private readonly LibraryDatabase _db;
    private readonly ISceneImageSource _source;
    private readonly Func<int?> _readModelVersion;
    private readonly Func<bool, ISceneEngine> _createEngine;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lock = new();
    // 这次运行里拿不到缩略图、读不了的：不反复重试，下次启动再试
    private readonly HashSet<long> _skipped = [];

    private Task? _loop;
    private CancellationTokenSource? _run;
    private ISceneEngine? _engine;   // 只在工作线程上用：做完一轮释放
    private bool _rerun;
    private bool _enabled = true;
    private int? _modelVersion;
    private SceneAnalysisStatus _status = new(ScenePhase.Idle, 0, 0, null, null);

    /// <param name="readModelVersion">读模型包清单的版本；模型包没有、不完整时返回 null。每轮开始时读一次。</param>
    /// <param name="createEngine">参数是 preferGpu。加载失败抛 <see cref="SceneModelsUnavailableException"/>。</param>
    public SceneAnalyzer(LibraryDatabase db, ISceneImageSource source, Func<int?> readModelVersion, Func<bool, ISceneEngine> createEngine)
    {
        (_db, _source, _readModelVersion, _createEngine) = (db, source, readModelVersion, createEngine);
        _modelVersion = SafeReadVersion();
        if (_modelVersion is null) _status = _status with { Phase = ScenePhase.Unavailable };
    }

    /// <summary>模型包的版本（没有模型包时 null）：特征按它记，搜索也只用这个版本的特征。</summary>
    public int? ModelVersion { get { lock (_lock) return _modelVersion; } }

    /// <summary>为 true 时暂停（在两张之间检查）。</summary>
    public Func<bool> IsPaused { get; set; } = () => false;

    public SceneAnalysisStatus Status { get { lock (_lock) return _status; } }

    /// <summary>分析出了新结果（后台线程上触发：每 500 张、每轮结束、删掉全部以后）。</summary>
    public event EventHandler? ResultsChanged;

    /// <summary>设置里的「按照片内容搜索」。关掉用 <see cref="DisableAndDeleteAllAsync"/>。</summary>
    public bool Enabled { get { lock (_lock) return _enabled; } }

    public void Request()
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested) return;
            if (!_enabled) { _status = _status with { Phase = ScenePhase.Off, Done = 0, Total = 0 }; return; }
            if (_loop is { IsCompleted: false }) { _rerun = true; return; }
            _rerun = false;
            _run = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var ct = _run.Token;
            _loop = Task.Run(() => LoopAsync(ct));
        }
    }

    /// <summary>启动时设置是关着的：不分析（不删数据，关掉时已经删过了）。</summary>
    public void StartDisabled()
    {
        lock (_lock)
        {
            _enabled = false;
            _status = _status with { Phase = ScenePhase.Off };
        }
    }

    /// <summary>打开「按照片内容搜索」并开始分析。</summary>
    public void Enable()
    {
        lock (_lock)
        {
            _enabled = true;
            _status = _status with { Phase = _modelVersion is null ? ScenePhase.Unavailable : ScenePhase.Idle };
        }
        Request();
    }

    /// <summary>关掉「按照片内容搜索」：停下正在做的（等这一张做完），然后删掉全部特征（第 7 节）。</summary>
    public async Task DisableAndDeleteAllAsync()
    {
        Task? loop;
        lock (_lock)
        {
            _enabled = false;
            _rerun = false;
            _run?.Cancel();
            loop = _loop;
        }
        if (loop is not null) { try { await loop.ConfigureAwait(false); } catch { } }
        await Task.Run(() =>
        {
            _db.DeleteAllSceneData();
            _db.ScrubFreeSpace();
        }).ConfigureAwait(false);
        lock (_lock)
        {
            _skipped.Clear();
            _status = new SceneAnalysisStatus(ScenePhase.Off, 0, 0, null, null);
        }
        ResultsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>等当前这一轮做完（测试用）。</summary>
    public Task WhenIdleAsync()
    {
        lock (_lock) return _loop ?? Task.CompletedTask;
    }

    private int? SafeReadVersion()
    {
        try { return _readModelVersion(); }
        catch { return null; }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                bool any = await RunOnceAsync(ct).ConfigureAwait(false);
                if (any) ResultsChanged?.Invoke(this, EventArgs.Empty);
                lock (_lock)
                {
                    if (!_rerun || !_enabled)
                    {
                        if (_status.Phase != ScenePhase.Unavailable)
                            _status = _status with { Phase = _enabled ? ScenePhase.Idle : ScenePhase.Off, Done = 0, Total = 0 };
                        return;
                    }
                    _rerun = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_lock) _status = _status with { Phase = ScenePhase.Idle, Done = 0, Total = 0, LastError = ex.Message };
        }
        finally
        {
            _engine?.Dispose();   // 做完一轮就释放模型（显存、约 200 MB 内存）
            _engine = null;
        }
    }

    /// <summary>做一轮：把待分析的都做完。返回有没有写结果。</summary>
    private async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        // 模型包可能刚下载好、刚换了版本，每轮读一次
        int? version = SafeReadVersion();
        lock (_lock)
        {
            if (version != _modelVersion) _skipped.Clear();
            _modelVersion = version;
            if (version is null)
            {
                _status = new SceneAnalysisStatus(ScenePhase.Unavailable, 0, 0, null, _status.LastError);
                return false;
            }
            if (_status.Phase == ScenePhase.Unavailable) _status = _status with { Phase = ScenePhase.Idle, LastError = null };
        }
        int v = version.Value;

        int total = Pending(v, int.MaxValue).Count, done = 0, sinceNotify = 0;
        if (total == 0) return false;

        while (true)
        {
            var page = Pending(v, PageSize);
            if (page.Count == 0) return done > 0;
            foreach (var key in page)
            {
                await WaitWhilePausedAsync(done, total, ct).ConfigureAwait(false);
                if (_engine is null)
                {
                    SetStatus(ScenePhase.Loading, done, total);
                    try { _engine = _createEngine(true); }
                    catch (Exception ex)
                    {
                        // 模型坏了：按内容搜索不可用，其余搜索照常（第 9 节）
                        lock (_lock)
                        {
                            _status = new SceneAnalysisStatus(ScenePhase.Unavailable, 0, 0, null, ex.Message);
                            _rerun = false;
                        }
                        return done > 0;
                    }
                    lock (_lock) _status = _status with { Device = _engine.Device };
                }
                SetStatus(ScenePhase.Analyzing, done, total);
                await AnalyzeOneAsync(key, v, ct).ConfigureAwait(false);
                done++;
                if (++sinceNotify >= NotifyEvery) { sinceNotify = 0; ResultsChanged?.Invoke(this, EventArgs.Empty); }
            }
        }
    }

    /// <summary>待分析的（去掉这次跳过的），最多 <paramref name="limit"/> 张。</summary>
    private List<ThumbnailKey> Pending(int version, int limit)
    {
        HashSet<long> skipped;
        lock (_lock) skipped = [.. _skipped];
        int fetch = limit == int.MaxValue ? int.MaxValue : limit + skipped.Count;
        return _db.GetScenePending(version, fetch).Where(k => !skipped.Contains(k.Id)).Take(limit).ToList();
    }

    private async Task AnalyzeOneAsync(ThumbnailKey key, int version, CancellationToken ct)
    {
        var engine = _engine!;
        BgraImage? image;
        try
        {
            image = await _source.LoadAsync(key, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            image = null;
        }
        catch (Exception ex)
        {
            Fail(key, version, ex);   // 解不了：记为失败（换了模型、编辑以后再试）
            return;
        }
        if (image is null)
        {
            lock (_lock) _skipped.Add(key.Id);   // 缩略图还没有、读不了：这次跳过（第 9 节）
            return;
        }

        try
        {
            _db.SaveSceneEmbedding(key, version, SceneScanState.Done, engine.Encode(image), DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (engine.Device == InferenceDevice.DirectML)
        {
            // 显卡出错（驱动重置、显存不够）：换 CPU，这一张再试一次；CPU 也加载不了时整轮停下（下次再试）
            engine.Dispose();
            _engine = null;
            _engine = _createEngine(false);
            lock (_lock) _status = _status with { Device = _engine.Device, LastError = L("显卡出错，已改用 CPU：") + ex.Message };
            try
            {
                _db.SaveSceneEmbedding(key, version, SceneScanState.Done, _engine.Encode(image), DateTime.UtcNow);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex2) { Fail(key, version, ex2); }
        }
        catch (Exception ex)
        {
            Fail(key, version, ex);
        }
    }

    private void Fail(ThumbnailKey key, int version, Exception ex)
    {
        _db.SaveSceneEmbedding(key, version, SceneScanState.Failed, null, DateTime.UtcNow);
        lock (_lock) _status = _status with { LastError = $"{Path.GetFileName(key.FullPath)}: {ex.Message}" };
    }

    private async Task WaitWhilePausedAsync(int done, int total, CancellationToken ct)
    {
        while (IsPaused())
        {
            SetStatus(ScenePhase.Waiting, done, total);
            await Task.Delay(s_pausePoll, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    private void SetStatus(ScenePhase phase, int done, int total)
    {
        lock (_lock) _status = _status with { Phase = phase, Done = done, Total = Math.Max(total, done) };
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_lock)
        {
            _shutdown.Cancel();
            loop = _loop;
        }
        if (loop is not null) { try { await loop.ConfigureAwait(false); } catch { } }
        _shutdown.Dispose();
    }
}

/// <summary>
/// <see cref="ISceneImageSource"/> 的通常实现：从 <see cref="ThumbnailService"/> 要缩略图（已经在缓存里的直接用），
/// 再用 <paramref name="decode"/> 解码（JPEG → BGRA，Windows 上用 WIC，在应用项目里）。
/// </summary>
public sealed class ThumbnailSceneImageSource(ThumbnailService thumbnails, Func<string, CancellationToken, Task<BgraImage>> decode)
    : ISceneImageSource
{
    public async Task<BgraImage?> LoadAsync(ThumbnailKey key, CancellationToken ct)
    {
        var path = await thumbnails.RequestAsync(key, ct).ConfigureAwait(false);
        return path is null ? null : await decode(path, ct).ConfigureAwait(false);
    }
}
