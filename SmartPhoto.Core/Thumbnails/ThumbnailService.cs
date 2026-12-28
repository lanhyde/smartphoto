using System.Collections.Concurrent;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Thumbnails;

public sealed record ThumbnailStats(
    int GeneratedThisSession,
    int FailedThisSession,
    int InteractiveQueued,
    int BackgroundRemaining,
    bool IsBackgroundRunning,
    double AverageMilliseconds,
    string? LastError);

/// <summary>
/// 缩略图服务：
///  - 磁盘缓存：{cache}/{id 低 8 位}/{id}_{版本戳}_{尺寸}.jpg，文件存在就是有效的。
///    键变了留下的旧文件由 <see cref="CleanCacheAsync"/> 清理。
///  - 两级优先级：界面请求（可见的格子）永远先于后台补全；界面请求后进先出，
///    快速滚动时最新滚到的位置最先出图。
///  - 去重：同一张照片同时只会生成一次，多个请求共享结果。
///  - 取消：请求方取消、且没人再等时，还没开始的任务直接丢弃。
///  - 重复分析：生成完一张照片的缩略图，顺手从它算 pHash（缩略图刚写完还在系统缓存里，几毫秒），
///    不用再等后台分析去补。式样书 docs/design/duplicates.md 5.2。
/// </summary>
public sealed class ThumbnailService : IAsyncDisposable
{
    public const int TargetShortSide = 320;
    public const int MaxLongSide = 1280;
    private const int BackgroundPageSize = 200;

    private readonly LibraryDatabase _db;
    private readonly IThumbnailEncoder _encoder;
    private readonly Duplicates.IImageHasher? _hasher;
    private readonly string _cacheDir;

    private readonly object _lock = new();
    private readonly Dictionary<long, Job> _jobs = new();          // 排队中或正在做的
    private readonly List<Job> _interactive = new();               // 当栈用：末尾是最新请求
    private readonly Queue<Job> _background = new();
    private readonly SemaphoreSlim _workAvailable = new(0);        // 许可数 >= 待办数
    private readonly ConcurrentQueue<(long, ThumbnailState)> _stateUpdates = new();
    private readonly ConcurrentQueue<(ThumbnailKey, PhashState, Duplicates.PerceptualHashResult)> _hashUpdates = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _workers;
    private readonly Task _stateFlusher;

    // 后台补全的状态（都在 _lock 里读写）
    private bool _fillActive;
    private bool _fillRefilling;
    private int _fillGeneration;
    private (long TakenAtTicks, long Id)? _fillCursor;
    private int _backgroundRemaining;
    private int _backgroundInFlight;

    // 统计
    private int _generated, _failed;
    private long _totalEncodeTicks;
    private string? _lastError;

    private sealed class Job(ThumbnailKey key, bool background)
    {
        public ThumbnailKey Key { get; } = key;
        public bool Background { get; } = background;
        public TaskCompletionSource<string?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters;
        public bool Started;
        public bool Abandoned;
        /// <summary>从后台队列取出来执行的（占后台名额）。被界面请求提前的后台任务不算。</summary>
        public bool RanAsBackground;
    }

    /// <param name="hasher">算 pHash 用；null 时不算（测试、或者不需要重复分析时）。</param>
    public ThumbnailService(LibraryDatabase db, IThumbnailEncoder encoder, string cacheDirectory, int? workerCount = null,
        Duplicates.IImageHasher? hasher = null)
    {
        _db = db;
        _encoder = encoder;
        _hasher = hasher;
        _cacheDir = cacheDirectory;
        Directory.CreateDirectory(_cacheDir);

        var n = workerCount ?? Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
        _workers = Enumerable.Range(0, n).Select(_ => Task.Run(WorkerLoopAsync)).ToArray();
        _stateFlusher = Task.Run(StateFlushLoopAsync);
    }

    public string CacheDirectory => _cacheDir;

    /// <summary>缓存文件名里的版本戳：原图大小和修改时间（UTC ticks）变了，文件名就变了。和 id 无关（私密相册按它找旧缩略图）。</summary>
    public static ulong CacheStamp(long fileSize, long mtimeTicks) =>
        unchecked((ulong)mtimeTicks ^ ((ulong)fileSize * 0x9E3779B97F4A7C15UL));

    public string GetCachePath(in ThumbnailKey key)
    {
        var stamp = CacheStamp(key.FileSize, key.MTimeTicks);
        var bucket = (key.Id & 0xFF).ToString("x2");
        // 编辑过的照片：文件名里加配方哈希（改配方或复原后，旧缩略图不会再被命中）
        return key.RecipeHash is null
            ? Path.Combine(_cacheDir, bucket, $"{key.Id}_{stamp:x16}_{TargetShortSide}.jpg")
            : Path.Combine(_cacheDir, bucket, $"{key.Id}_{stamp:x16}_{key.RecipeHash}_{TargetShortSide}.jpg");
    }

    /// <summary>
    /// 界面请求一张缩略图。返回缓存文件路径；生成失败返回 null；取消时抛 OperationCanceledException。
    /// 已经在缓存里的会同步返回（不排队）。
    /// </summary>
    public Task<string?> RequestAsync(ThumbnailKey key, CancellationToken ct = default)
    {
        var path = GetCachePath(key);
        if (File.Exists(path)) return Task.FromResult<string?>(path);
        return RequestSlowAsync(key, ct);
    }

    private async Task<string?> RequestSlowAsync(ThumbnailKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Job job;
        lock (_lock)
        {
            if (_jobs.TryGetValue(key.Id, out var existing))
            {
                job = existing;
                if (!job.Started)
                {
                    // 已在排队（可能是后台任务）：提到界面栈顶
                    _interactive.Remove(job);
                    _interactive.Add(job);
                    if (job.Background) _workAvailable.Release();
                }
            }
            else
            {
                job = new Job(key, background: false);
                _jobs[key.Id] = job;
                _interactive.Add(job);
                _workAvailable.Release();
            }
            job.Waiters++;
        }

        using var reg = ct.Register(() => Unwait(job));
        try
        {
            return await job.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (!ct.IsCancellationRequested) lock (_lock) job.Waiters--;
        }
    }

    private void Unwait(Job job)
    {
        lock (_lock)
        {
            job.Waiters--;
            if (job.Waiters <= 0 && !job.Started && !job.Background)
            {
                // 没人等了、也还没开始：直接丢掉（快速滚动时大部分请求都走这里）
                job.Abandoned = true;
                _interactive.Remove(job);
                _jobs.Remove(job.Key.Id);
                job.Completion.TrySetCanceled();
            }
        }
    }

    /// <summary>
    /// 有缩略图的「已生成」写进数据库了（后台线程上触发，最多每秒一次）。只分析「缩略图已生成」的照片的功能
    /// （按内容搜索）靠它知道又有照片可以分析了：<see cref="ThumbnailStats.IsBackgroundRunning"/> 变成 false 时，最后几张还没写进数据库。
    /// </summary>
    public event EventHandler? StatesSaved;

    /// <summary>
    /// 从最新的照片开始，在后台把所有待生成的缩略图补齐。扫描结束后调用；重复调用会从头开始。
    /// </summary>
    public void StartBackgroundFill()
    {
        int pending;
        try { pending = _db.CountThumbnailStates().Pending; }
        catch { pending = 0; }

        lock (_lock)
        {
            DropQueuedBackgroundJobs();
            _fillGeneration++;
            _fillCursor = null;
            _fillActive = true;
            _backgroundRemaining = pending;
        }
        MaybeRefill();
    }

    public void StopBackgroundFill()
    {
        lock (_lock)
        {
            DropQueuedBackgroundJobs();
            _fillGeneration++;
            _fillActive = false;
            _backgroundRemaining = 0;
        }
    }

    private void DropQueuedBackgroundJobs()
    {
        while (_background.TryDequeue(out var j))
        {
            if (!j.Started && j.Waiters == 0)
            {
                j.Abandoned = true;
                _jobs.Remove(j.Key.Id);
                j.Completion.TrySetCanceled();
            }
        }
    }

    /// <summary>后台队列快空时，从数据库再取一页。</summary>
    private void MaybeRefill()
    {
        int gen;
        (long, long)? cursor;
        lock (_lock)
        {
            if (!_fillActive || _fillRefilling || _background.Count >= _workers.Length * 4) return;
            _fillRefilling = true;
            gen = _fillGeneration;
            cursor = _fillCursor;
        }

        _ = Task.Run(() =>
        {
            IReadOnlyList<(ThumbnailKey Key, long TakenAtTicks)> page;
            try
            {
                page = _db.GetPendingThumbnails(cursor, BackgroundPageSize);
            }
            catch (Exception ex)
            {
                lock (_lock) { _fillRefilling = false; _fillActive = false; _lastError = ex.Message; }
                return;
            }

            bool again = false;
            lock (_lock)
            {
                _fillRefilling = false;
                if (gen != _fillGeneration) { again = _fillActive; }
                else if (page.Count == 0) { _fillActive = false; _backgroundRemaining = 0; }
                else
                {
                    var last = page[^1];
                    _fillCursor = (last.TakenAtTicks, last.Key.Id);
                    int added = 0;
                    foreach (var (key, _) in page)
                    {
                        if (_jobs.ContainsKey(key.Id)) continue;   // 界面已经在要了
                        var job = new Job(key, background: true);
                        _jobs[key.Id] = job;
                        _background.Enqueue(job);
                        added++;
                    }
                    if (added > 0) _workAvailable.Release(added);
                    else again = true;  // 整页都被界面请求覆盖了，接着取下一页
                }
            }
            if (again) MaybeRefill();
        });
    }

    private bool TryTake(out Job job)
    {
        lock (_lock)
        {
            while (_interactive.Count > 0)
            {
                var j = _interactive[^1];
                _interactive.RemoveAt(_interactive.Count - 1);
                if (j.Started || j.Abandoned) continue;
                j.Started = true;
                job = j;
                return true;
            }
            // 后台任务最多占 N-1 个工作线程，永远留一个给界面请求：
            // 滚到还没有缩略图的地方时，不用等一张后台图（约 0.5 秒）做完才开始
            int backgroundLimit = Math.Max(1, _workers.Length - 1);
            if (_backgroundInFlight < backgroundLimit)
            {
                while (_background.TryDequeue(out var j))
                {
                    if (j.Started || j.Abandoned) continue;
                    j.Started = true;
                    j.RanAsBackground = true;
                    _backgroundInFlight++;
                    job = j;
                    return true;
                }
            }
        }
        job = null!;
        return false;
    }

    private async Task WorkerLoopAsync()
    {
        var token = _shutdown.Token;
        try
        {
            while (true)
            {
                await _workAvailable.WaitAsync(token).ConfigureAwait(false);
                if (!TryTake(out var job)) continue;   // 多余的许可，正常

                await ProcessAsync(job, token).ConfigureAwait(false);
                if (job.RanAsBackground)
                {
                    lock (_lock) _backgroundInFlight--;
                    // 有工作线程可能因为后台名额满而空手回去了（吃掉了许可），补一个许可让它重新看看
                    _workAvailable.Release();
                }
                if (job.Background) MaybeRefill();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ProcessAsync(Job job, CancellationToken token)
    {
        var dest = GetCachePath(job.Key);
        string? result = null;
        ThumbnailState state;
        bool generated = false;

        try
        {
            if (!File.Exists(dest))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var tmp = $"{dest}.{Guid.NewGuid():N}.tmp";
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    // 按配方渲染。配方读不了（版本比程序新）时抛异常，算生成失败
                    var recipe = job.Key.RecipeHash is null ? null : _db.GetEdit(job.Key.Id);
                    var live = recipe?.UsesLiveVideo != true ? null : _db.FindLiveVideo(job.Key.Id);
                    await _encoder.CreateThumbnailAsync(job.Key.FullPath, tmp, TargetShortSide, MaxLongSide, recipe, live, token)
                        .ConfigureAwait(false);
                    File.Move(tmp, dest, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmp)) TryDelete(tmp);
                }
                Interlocked.Add(ref _totalEncodeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
                Interlocked.Increment(ref _generated);
                generated = true;
            }
            result = dest;
            state = ThumbnailState.Ready;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            job.Completion.TrySetCanceled();
            lock (_lock) _jobs.Remove(job.Key.Id);
            return;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failed);
            _lastError = $"{Path.GetFileName(job.Key.FullPath)}: {ex.Message}";
            state = ThumbnailState.Failed;
        }

        lock (_lock)
        {
            _jobs.Remove(job.Key.Id);
            if (job.Background && _backgroundRemaining > 0) _backgroundRemaining--;
        }
        _stateUpdates.Enqueue((job.Key.Id, state));
        job.Completion.TrySetResult(result);

        // 界面已经拿到缩略图了，再算 pHash（只算照片；视频只参加「完全相同」）
        if (generated && _hasher is not null && !IsVideoPath(job.Key.FullPath))
        {
            try
            {
                var hash = await _hasher.HashThumbnailAsync(dest, token).ConfigureAwait(false);
                _hashUpdates.Enqueue((job.Key, hash.Comparable ? PhashState.Ready : PhashState.NotComparable, hash));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception)
            {
                // 缩略图刚写好却解不了：记为失败，只参加「完全相同」（「重新分析重复项」会再试）
                _hashUpdates.Enqueue((job.Key, PhashState.Failed, default));
            }
        }
    }

    private static bool IsVideoPath(string path) =>
        SupportedFormats.TryGetFormat(Path.GetFileName(path), out var f) && SupportedFormats.IsVideo(f);

    private async Task StateFlushLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_shutdown.Token).ConfigureAwait(false))
                FlushStates();
        }
        catch (OperationCanceledException) { }
    }

    private void FlushStates()
    {
        if (!_stateUpdates.IsEmpty)
        {
            var batch = new List<(long, ThumbnailState)>();
            while (_stateUpdates.TryDequeue(out var u)) batch.Add(u);
            bool saved = false;
            try { _db.SetThumbnailStates(batch); saved = true; }
            catch (Exception ex) { _lastError = L("写入缩略图状态失败：") + ex.Message; }
            if (saved && batch.Exists(u => u.Item2 == ThumbnailState.Ready)) StatesSaved?.Invoke(this, EventArgs.Empty);
        }
        if (!_hashUpdates.IsEmpty)
        {
            var batch = new List<(ThumbnailKey, PhashState, Duplicates.PerceptualHashResult)>();
            while (_hashUpdates.TryDequeue(out var u)) batch.Add(u);
            try { _db.SetPerceptualHashesForKeys(batch); }
            catch (Exception ex) { _lastError = L("写入 pHash 失败：") + ex.Message; }
        }
    }

    public ThumbnailStats GetStats()
    {
        lock (_lock)
        {
            var gen = Volatile.Read(ref _generated);
            var ms = gen == 0 ? 0 :
                Volatile.Read(ref _totalEncodeTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / gen;
            return new ThumbnailStats(
                gen,
                Volatile.Read(ref _failed),
                _interactive.Count,
                _backgroundRemaining,
                _fillActive || _background.Count > 0,
                ms,
                _lastError);
        }
    }

    /// <summary>估算缓存占用（遍历目录，别频繁调用）。</summary>
    public (int Files, long Bytes) MeasureCache()
    {
        int files = 0;
        long bytes = 0;
        if (!Directory.Exists(_cacheDir)) return (0, 0);
        foreach (var f in new DirectoryInfo(_cacheDir).EnumerateFiles("*.jpg", SearchOption.AllDirectories))
        {
            files++;
            bytes += f.Length;
        }
        return (files, bytes);
    }

    /// <summary>
    /// 删掉不会再被命中的旧缓存文件（旧版本戳、旧配方、已删除的照片记录、tmp 残留），见 <see cref="ThumbnailCacheCleaner"/>。
    /// <paramref name="isPaused"/> 为 true 时停下来等。正在排队或生成的照片跳过。
    /// </summary>
    public async Task<ThumbnailCleanupResult> CleanCacheAsync(Func<bool>? isPaused = null, CancellationToken ct = default)
    {
        var cleaner = new ThumbnailCacheCleaner(_cacheDir, k => GetCachePath(k), _db.GetAllThumbnailKeys, IsJobActive);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        return await Task.Run(() => cleaner.RunAsync(isPaused, linked.Token), linked.Token).ConfigureAwait(false);
    }

    private bool IsJobActive(long id)
    {
        lock (_lock) return _jobs.ContainsKey(id);
    }

    /// <summary>删掉全部缓存并把状态重置为待生成，用于测试生成速度。</summary>
    public async Task ClearCacheAsync()
    {
        StopBackgroundFill();
        FlushStates();
        await Task.Run(() =>
        {
            foreach (var dir in Directory.EnumerateDirectories(_cacheDir))
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            _db.ResetThumbnailStates();
        }).ConfigureAwait(false);
        Interlocked.Exchange(ref _generated, 0);
        Interlocked.Exchange(ref _failed, 0);
        Interlocked.Exchange(ref _totalEncodeTicks, 0);
        _lastError = null;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        try { await Task.WhenAll(_workers.Append(_stateFlusher)).ConfigureAwait(false); } catch { }
        FlushStates();
        _shutdown.Dispose();
    }
}
