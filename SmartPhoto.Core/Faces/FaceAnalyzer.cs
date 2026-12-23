using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Faces;

/// <summary>
/// 读原图、解码到长边 <see cref="FaceDetection.AnalyzeLongSide"/>、转正。Core 不碰解码：Windows 上的实现在应用项目里。
/// 读不了文件（被占用、云盘仅在线）抛 <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>（这次跳过）；
/// 解不了（格式坏了、缺解码器）抛别的异常（记为失败）。
/// </summary>
public interface IFaceImageSource
{
    Task<BgraImage> DecodeAsync(string path, CancellationToken ct);
}

/// <summary>识别一张图（真的实现是 <see cref="OnnxFaceEngine"/>；测试用假的）。</summary>
public interface IFaceEngine : IDisposable
{
    InferenceDevice Device { get; }
    List<RecognizedFace> Recognize(BgraImage image, CancellationToken ct);
}

/// <summary>用 <see cref="FaceModels"/> 识别。</summary>
public sealed class OnnxFaceEngine(FaceModels models) : IFaceEngine
{
    public InferenceDevice Device => models.Device;
    public List<RecognizedFace> Recognize(BgraImage image, CancellationToken ct) => FaceRecognizer.Recognize(models, image, ct);
    public void Dispose() => models.Dispose();
}

public enum FacePhase { Idle, Waiting, Loading, Recognizing, Unavailable, Off, Grouping }

public sealed record FaceAnalysisStatus(FacePhase Phase, int Done, int Total, InferenceDevice? Device, string? LastError);

/// <summary>
/// 后台识别人物和宠物（式样书 docs/design/people-pets.md 8.3 节）。一个工作线程，新照片优先；
/// <see cref="IsPaused"/> 为 true 时（扫描、导入、补缩略图、重复分析、文字识别、私密相册在移动）在两张之间停下来等。
/// 模型要做的时候才加载（几秒、一百多 MB），做完一轮就释放。DirectML 出错时换 CPU 再试一次。
/// </summary>
public sealed class FaceAnalyzer : IAsyncDisposable
{
    private const int PageSize = 100;
    /// <summary>每识别这么多张通知一次（第 3 步：分组、人物页刷新）。</summary>
    private const int NotifyEvery = 100;
    /// <summary>第一次识别整个图库时，每识别这么多张分组一次（人物页先显示一部分）；每轮结束也分一次。</summary>
    private const int GroupEvery = 1000;
    private static readonly TimeSpan s_pausePoll = TimeSpan.FromSeconds(1);

    private readonly LibraryDatabase _db;
    private readonly IFaceImageSource _source;
    private readonly Func<bool, IFaceEngine> _createEngine;
    private readonly int _modelVersion;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lock = new();
    // 这次运行里读不了的文件（被占用、仅在线）：不反复重试，下次启动再试
    private readonly HashSet<long> _skipped = [];

    private Task? _loop;
    private CancellationTokenSource? _run;
    // 只在工作线程上用：做完一轮释放
    private IFaceEngine? _engine;
    private bool _rerun;
    private bool _enabled = true;
    private FaceAnalysisStatus _status = new(FacePhase.Idle, 0, 0, null, null);

    /// <param name="createEngine">参数是 preferGpu。加载失败抛 <see cref="FaceModelsUnavailableException"/>。</param>
    /// <param name="modelVersion">模型清单的版本（models.json 的 version）：识别结果按它记，换了模型就重做。</param>
    public FaceAnalyzer(LibraryDatabase db, IFaceImageSource source, Func<bool, IFaceEngine> createEngine, int modelVersion)
    {
        (_db, _source, _createEngine, _modelVersion) = (db, source, createEngine, modelVersion);
    }

    public int ModelVersion => _modelVersion;

    /// <summary>为 true 时暂停（在两张之间检查）。</summary>
    public Func<bool> IsPaused { get; set; } = () => false;

    public FaceAnalysisStatus Status { get { lock (_lock) return _status; } }

    /// <summary>识别出了新结果（后台线程上触发，每 100 张和每轮结束各一次）。</summary>
    public event EventHandler? ResultsChanged;

    /// <summary>设置里的「识别人物和宠物」。关掉用 <see cref="DisableAndDeleteAllAsync"/>。</summary>
    public bool Enabled
    {
        get { lock (_lock) return _enabled; }
    }

    public void Request()
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested) return;
            if (!_enabled) { _status = _status with { Phase = FacePhase.Off, Done = 0, Total = 0 }; return; }
            if (_loop is { IsCompleted: false }) { _rerun = true; return; }
            _rerun = false;
            _run = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var ct = _run.Token;
            _loop = Task.Run(() => LoopAsync(ct));
        }
    }

    /// <summary>启动时设置是关着的：不识别（不删数据，关掉时已经删过了）。</summary>
    public void StartDisabled()
    {
        lock (_lock)
        {
            _enabled = false;
            _status = _status with { Phase = FacePhase.Off };
        }
    }

    /// <summary>打开「识别人物和宠物」并开始识别。</summary>
    public void Enable()
    {
        lock (_lock)
        {
            _enabled = true;
            _status = _status with { Phase = FacePhase.Idle };
        }
        Request();
    }

    /// <summary>
    /// 关掉「识别人物和宠物」：停下正在做的（等这一张做完），然后删掉全部人脸、宠物数据和名字（第 7 节）。
    /// </summary>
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
            _db.DeleteAllFaceData();
            _db.ScrubFreeSpace();
        }).ConfigureAwait(false);
        lock (_lock)
        {
            _skipped.Clear();
            _status = new FaceAnalysisStatus(FacePhase.Off, 0, 0, null, null);
        }
        ResultsChanged?.Invoke(this, EventArgs.Empty);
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
                Group(ct);
                ResultsChanged?.Invoke(this, EventArgs.Empty);
                lock (_lock)
                {
                    if (!_rerun || !_enabled)
                    {
                        if (_status.Phase != FacePhase.Unavailable)
                            _status = _status with { Phase = _enabled ? FacePhase.Idle : FacePhase.Off, Done = 0, Total = 0 };
                        return;
                    }
                    _rerun = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_lock) _status = _status with { Phase = FacePhase.Idle, Done = 0, Total = 0, LastError = ex.Message };
        }
        finally
        {
            _engine?.Dispose();   // 做完一轮就释放模型（显存、一百多 MB 内存）
            _engine = null;
        }
    }

    /// <summary>做一轮：把待识别的都做完。</summary>
    private async Task RunOnceAsync(CancellationToken ct)
    {
        int total = Pending(int.MaxValue).Count, done = 0, sinceNotify = 0;
        if (total == 0) return;

        while (true)
        {
            var page = Pending(PageSize);
            if (page.Count == 0) return;
            foreach (var item in page)
            {
                await WaitWhilePausedAsync(done, total, ct).ConfigureAwait(false);
                if (_engine is null)
                {
                    SetStatus(FacePhase.Loading, done, total);
                    try { _engine = _createEngine(true); }
                    catch (Exception ex)
                    {
                        // 模型缺了、坏了：人物识别不可用，其余功能照常（第 9 节）
                        lock (_lock) _status = new FaceAnalysisStatus(FacePhase.Unavailable, 0, 0, null, ex.Message);
                        lock (_lock) _rerun = false;
                        return;
                    }
                    lock (_lock) _status = _status with { Device = _engine.Device };
                }
                SetStatus(FacePhase.Recognizing, done, total);
                await RecognizeOneAsync(item, ct).ConfigureAwait(false);
                done++;
                if (done % GroupEvery == 0) Group(ct);
                if (++sinceNotify >= NotifyEvery) { sinceNotify = 0; ResultsChanged?.Invoke(this, EventArgs.Empty); }
            }
        }
    }

    /// <summary>待识别的（去掉这次读不了的），最多 <paramref name="limit"/> 张。</summary>
    private List<(long Id, string FullPath, long FileSize, long MTimeTicks)> Pending(int limit)
    {
        HashSet<long> skipped;
        lock (_lock) skipped = [.. _skipped];
        int fetch = limit == int.MaxValue ? int.MaxValue : limit + skipped.Count;
        return _db.GetFacePending(_modelVersion, fetch).Where(p => !skipped.Contains(p.Id)).Take(limit).ToList();
    }

    private async Task RecognizeOneAsync((long Id, string FullPath, long FileSize, long MTimeTicks) item, CancellationToken ct)
    {
        var engine = _engine!;
        BgraImage image;
        try
        {
            if (IsOnlineOnly(item.FullPath)) { lock (_lock) _skipped.Add(item.Id); return; }
            image = await _source.DecodeAsync(item.FullPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_lock) _skipped.Add(item.Id);   // 被占用、没权限：这次跳过
            return;
        }
        catch (Exception ex)
        {
            Fail(item, ex);   // 解不了：记为失败（换了模型版本时会再试）
            return;
        }

        try
        {
            var faces = engine.Recognize(image, ct);
            _db.SaveFaces(item.Id, item.FileSize, item.MTimeTicks, _modelVersion, FaceScanState.Done, faces, DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (engine.Device == InferenceDevice.DirectML)
        {
            // 显卡出错（驱动重置、显存不够）：整套换 CPU，这一张再试一次；CPU 也加载不了时整轮停下（下次启动再试）
            engine.Dispose();
            _engine = null;
            _engine = _createEngine(false);
            lock (_lock) _status = _status with { Device = _engine.Device, LastError = L("显卡出错，已改用 CPU：") + ex.Message };
            try
            {
                var faces = _engine.Recognize(image, ct);
                _db.SaveFaces(item.Id, item.FileSize, item.MTimeTicks, _modelVersion, FaceScanState.Done, faces, DateTime.UtcNow);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex2) { Fail(item, ex2); }
        }
        catch (Exception ex)
        {
            Fail(item, ex);
        }
    }

    /// <summary>
    /// 分组（第 5 节）：人、猫、狗分开，没分组的脸归进已有的人或聚成新组。不用模型，只读写数据库。
    /// 出错只记下来，不影响识别（下一轮再分）。
    /// </summary>
    private void Group(CancellationToken ct)
    {
        FacePhase before;
        lock (_lock) { before = _status.Phase; _status = _status with { Phase = FacePhase.Grouping }; }
        try
        {
            foreach (var kind in s_kinds)
            {
                ct.ThrowIfCancellationRequested();
                var (unassigned, persons, rejected) = _db.GetClusterInput(kind);
                var plan = FaceClustering.Plan(kind, unassigned, persons, rejected);
                if (plan.Assignments.Count > 0 || plan.NewGroups.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    _db.ApplyClusterPlan(kind, plan, DateTime.UtcNow);
                    (_, persons, _) = _db.GetClusterInput(kind);
                }
                // 同一个人分成了两组（证件照和生活照）：合并
                var (named, forbidden) = _db.GetMergeConstraints(kind);
                var merges = FaceClustering.PlanMerges(persons, FaceClustering.OptionsOf(kind), named, forbidden);
                ct.ThrowIfCancellationRequested();
                _db.ApplyMerges(kind, merges);
                _db.PickMissingCovers(kind);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            lock (_lock) _status = _status with { LastError = L("分组失败：") + ex.Message };
        }
        finally
        {
            lock (_lock) if (_status.Phase == FacePhase.Grouping) _status = _status with { Phase = before };
        }
    }

    private static readonly FaceKind[] s_kinds = [FaceKind.Person, FaceKind.Cat, FaceKind.Dog];

    private void Fail((long Id, string FullPath, long FileSize, long MTimeTicks) item, Exception ex)
    {
        _db.SaveFaces(item.Id, item.FileSize, item.MTimeTicks, _modelVersion, FaceScanState.Failed, [], DateTime.UtcNow);
        // 有的解码错误（比如缺 HEVC 扩展的 HEIC）没有说明文字：写上类型和错误码，诊断里不会只剩一个冒号
        var why = string.IsNullOrWhiteSpace(ex.Message) ? $"{ex.GetType().Name} 0x{ex.HResult:X8}" : ex.Message;
        lock (_lock) _status = _status with { LastError = $"{Path.GetFileName(item.FullPath)}: {why}" };
    }

    private async Task WaitWhilePausedAsync(int done, int total, CancellationToken ct)
    {
        while (IsPaused())
        {
            SetStatus(FacePhase.Waiting, done, total);
            await Task.Delay(s_pausePoll, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    private void SetStatus(FacePhase phase, int done, int total)
    {
        lock (_lock) _status = _status with { Phase = phase, Done = done, Total = Math.Max(total, done) };
    }

    /// <summary>云盘「仅在线」：读内容会触发下载，跳过。</summary>
    private static bool IsOnlineOnly(string path)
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
