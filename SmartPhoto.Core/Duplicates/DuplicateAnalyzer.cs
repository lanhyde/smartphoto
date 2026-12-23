using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;

namespace SmartPhoto.Core.Duplicates;

public enum DuplicateAnalysisPhase
{
    /// <summary>没在做（做完了，或者还没开始）。</summary>
    Idle,
    /// <summary>有活要做，但在等扫描、导入、缩略图补全结束。</summary>
    Waiting,
    /// <summary>给已经有缩略图的旧照片补 pHash。</summary>
    Hashing,
    /// <summary>给大小和别的照片相同的文件算快速指纹。</summary>
    Fingerprinting,
    /// <summary>给「相似」组里的照片算清晰度。</summary>
    Sharpness,
    /// <summary>分组。</summary>
    Grouping,
}

/// <summary>最近一次分组的结果，侧边栏和诊断用。</summary>
public sealed record DuplicateSummary(int IdenticalGroups, int VersionGroups, int SimilarGroups, long IdenticalRemovableBytes)
{
    public int TotalGroups => IdenticalGroups + VersionGroups + SimilarGroups;
}

public sealed record DuplicateAnalysisStatus(DuplicateAnalysisPhase Phase, int Done, int Total, DuplicateSummary? Summary, string? LastError);

/// <summary>
/// 后台重复分析（式样书 docs/design/duplicates.md 5.2）。一个工作线程，按顺序：
///   1. 给已经有缩略图、还没算 pHash 的照片补算（新拍的照片在生成缩略图时就算好了，这里补旧的）；
///   2. 给大小和别的照片相同的文件算快速指纹（机械硬盘上最慢的一步：第 0 步 3,700 个文件 71 秒）；
///   3. 分组；给「相似」组里还没有清晰度的照片算清晰度，算了就再分一次组（清晰度影响推荐保留哪张）。
/// <see cref="IsPaused"/> 为 true 时（正在扫描、导入、补缩略图）在两个文件之间停下来等，不和它们抢硬盘。
/// <see cref="Request"/> 可以随时调；正在做时，做完这一轮再从头做一轮。
/// </summary>
public sealed class DuplicateAnalyzer : IAsyncDisposable
{
    private const int PageSize = 200;
    private const int WriteBatch = 50;
    private static readonly TimeSpan s_pausePoll = TimeSpan.FromSeconds(1);

    private readonly LibraryDatabase _db;
    private readonly ThumbnailService _thumbs;
    private readonly IImageHasher _hasher;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lock = new();
    // 这次运行里读不了的文件（被占用、云盘仅在线等）：不反复重试，下次启动再试
    private readonly HashSet<long> _fingerprintFailed = [];
    private readonly HashSet<long> _sharpnessFailed = [];

    private Task? _loop;
    private bool _rerun;
    private DuplicateAnalysisStatus _status = new(DuplicateAnalysisPhase.Idle, 0, 0, null, null);
    private IReadOnlyList<DuplicateGroup> _groups = [];

    public DuplicateAnalyzer(LibraryDatabase db, ThumbnailService thumbs, IImageHasher hasher)
    {
        _db = db;
        _thumbs = thumbs;
        _hasher = hasher;
    }

    /// <summary>为 true 时暂停（在两个文件之间检查）。界面层设置：扫描中、导入中、补缩略图中。</summary>
    public Func<bool> IsPaused { get; set; } = () => false;

    /// <summary>导入目标根文件夹，推荐保留时用。</summary>
    public Func<string?> ImportRoot { get; set; } = () => null;

    public DuplicateAnalysisStatus Status { get { lock (_lock) return _status; } }

    /// <summary>最近一次分组的结果（还没分过时为空）。</summary>
    public IReadOnlyList<DuplicateGroup> Groups { get { lock (_lock) return _groups; } }

    /// <summary>分组结果变了（在后台线程上触发）。</summary>
    public event EventHandler? GroupsChanged;

    /// <summary>要求分析一遍。正在做时，做完这一轮再来一轮。</summary>
    public void Request()
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested) return;
            if (_loop is { IsCompleted: false }) { _rerun = true; return; }
            _rerun = false;
            _loop = Task.Run(() => LoopAsync(_shutdown.Token));
        }
    }

    /// <summary>等当前这一轮做完（测试用）。</summary>
    public Task WhenIdleAsync()
    {
        lock (_lock) return _loop ?? Task.CompletedTask;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await RunOnceAsync(ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (!_rerun) { _status = _status with { Phase = DuplicateAnalysisPhase.Idle, Done = 0, Total = 0 }; return; }
                    _rerun = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_lock) _status = _status with { Phase = DuplicateAnalysisPhase.Idle, Done = 0, Total = 0, LastError = ex.Message };
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await HashPendingAsync(ct).ConfigureAwait(false);
        await FingerprintPendingAsync(ct).ConfigureAwait(false);

        var groups = Group();
        if (await SharpnessAsync(groups, ct).ConfigureAwait(false)) groups = Group();
        Publish(groups);
    }

    /// <summary>
    /// 这些照片已经不在图库里了（移进了私密相册，docs/design/private-album.md 3.3）：马上去掉含有它们的组
    /// （不等下一轮分析；组里剩下的几张下一轮重新分组），再要求分析一遍。
    /// </summary>
    public void Forget(IReadOnlyCollection<long> photoIds)
    {
        if (photoIds.Count == 0) return;
        var gone = photoIds.ToHashSet();
        IReadOnlyList<DuplicateGroup> current;
        lock (_lock) current = _groups;
        var kept = current.Where(g => !g.Members.Any(m => gone.Contains(m.Id))).ToList();
        if (kept.Count != current.Count) Publish(kept);
        Request();
    }

    private void Publish(IReadOnlyList<DuplicateGroup> groups)
    {
        lock (_lock)
        {
            _groups = groups;
            _status = _status with
            {
                Summary = new DuplicateSummary(
                    groups.Count(g => g.Kind == DuplicateKind.Identical),
                    groups.Count(g => g.Kind == DuplicateKind.Version),
                    groups.Count(g => g.Kind == DuplicateKind.Similar),
                    groups.Where(g => g.Kind == DuplicateKind.Identical).Sum(g => g.RemovableBytes)),
            };
        }
        GroupsChanged?.Invoke(this, EventArgs.Empty);
    }

    private IReadOnlyList<DuplicateGroup> Group()
    {
        SetStatus(DuplicateAnalysisPhase.Grouping, 0, 0);
        return DuplicateFinder.Find(_db.GetDuplicateCandidates(), _db.GetIgnoredDuplicatePairs(), ImportRoot());
    }

    private async Task HashPendingAsync(CancellationToken ct)
    {
        int total = _db.GetDuplicateAnalysisStats().PhashPending, done = 0;
        if (total == 0) return;
        var batch = new List<(ThumbnailKey, PhashState, PerceptualHashResult)>();
        (long, long)? cursor = null;
        while (true)
        {
            var page = _db.GetPhashPending(cursor, PageSize);
            if (page.Count == 0) break;
            cursor = (page[^1].TakenAtTicks, page[^1].Key.Id);
            foreach (var (key, _) in page)
            {
                await WaitWhilePausedAsync(done, total, ct).ConfigureAwait(false);
                SetStatus(DuplicateAnalysisPhase.Hashing, done, total);
                // 缩略图文件被删了（比如手动清了缓存目录）时这里会重新生成，生成时缩略图服务自己会算 pHash
                var path = await _thumbs.RequestAsync(key, ct).ConfigureAwait(false);
                if (path is not null)
                {
                    try
                    {
                        var h = await _hasher.HashThumbnailAsync(path, ct).ConfigureAwait(false);
                        batch.Add((key, h.Comparable ? PhashState.Ready : PhashState.NotComparable, h));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception) { batch.Add((key, PhashState.Failed, default)); }
                }
                done++;
                if (batch.Count >= WriteBatch) { _db.SetPerceptualHashesForKeys(batch); batch.Clear(); }
            }
        }
        _db.SetPerceptualHashesForKeys(batch);
    }

    private async Task FingerprintPendingAsync(CancellationToken ct)
    {
        var pending = _db.GetFingerprintPending().Where(p => !_fingerprintFailed.Contains(p.Id)).ToList();
        var batch = new List<(long, byte[])>();
        for (int i = 0; i < pending.Count; i++)
        {
            await WaitWhilePausedAsync(i, pending.Count, ct).ConfigureAwait(false);
            SetStatus(DuplicateAnalysisPhase.Fingerprinting, i, pending.Count);
            var (id, path, size) = pending[i];
            try
            {
                if (IsOnlineOnly(path)) { _fingerprintFailed.Add(id); continue; }
                var fp = await ContentFingerprint.ComputeAsync(path, ct).ConfigureAwait(false);
                if (new FileInfo(path).Length == size) batch.Add((id, fp));   // 算的时候文件变了：等下次扫描
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { _fingerprintFailed.Add(id); }
            if (batch.Count >= WriteBatch) { _db.SetContentFingerprints(batch); batch.Clear(); }
        }
        _db.SetContentFingerprints(batch);
    }

    /// <summary>给「相似」组里还没有清晰度的照片算清晰度。算了至少一张时返回 true。</summary>
    private async Task<bool> SharpnessAsync(IReadOnlyList<DuplicateGroup> groups, CancellationToken ct)
    {
        var targets = groups.Where(g => g.Kind == DuplicateKind.Similar)
            .SelectMany(g => g.Members)
            .Where(m => m.Sharpness is null && !_sharpnessFailed.Contains(m.Id))
            .DistinctBy(m => m.Id)
            .ToList();
        var batch = new List<(long, double)>();
        int measured = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            await WaitWhilePausedAsync(i, targets.Count, ct).ConfigureAwait(false);
            SetStatus(DuplicateAnalysisPhase.Sharpness, i, targets.Count);
            var m = targets[i];
            try
            {
                if (IsOnlineOnly(m.FullPath)) { _sharpnessFailed.Add(m.Id); continue; }
                batch.Add((m.Id, await _hasher.MeasureSharpnessAsync(m.FullPath, ct).ConfigureAwait(false)));
                measured++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { _sharpnessFailed.Add(m.Id); }
            if (batch.Count >= WriteBatch) { _db.SetSharpness(batch); batch.Clear(); }
        }
        _db.SetSharpness(batch);
        return measured > 0;
    }

    private async Task WaitWhilePausedAsync(int done, int total, CancellationToken ct)
    {
        while (IsPaused())
        {
            SetStatus(DuplicateAnalysisPhase.Waiting, done, total);
            await Task.Delay(s_pausePoll, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    private void SetStatus(DuplicateAnalysisPhase phase, int done, int total)
    {
        lock (_lock) _status = _status with { Phase = phase, Done = done, Total = total };
    }

    /// <summary>
    /// 云盘「仅在线」的文件（OneDrive、Google Drive 等）：读内容会触发下载，跳过（式样书 5.2）。
    /// FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x400000，.NET 的 FileAttributes 里没有这个名字。
    /// </summary>
    public static bool IsOnlineOnly(string path)
    {
        const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
        try { return (File.GetAttributes(path) & (RecallOnDataAccess | FileAttributes.Offline)) != 0; }
        catch { return false; }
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
