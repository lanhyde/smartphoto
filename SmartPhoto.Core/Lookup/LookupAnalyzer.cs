using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Lookup;

public enum LookupPhase { Idle, Waiting, Analyzing, Unavailable, Off }

public sealed record LookupAnalysisStatus(LookupPhase Phase, int Done, int Total, InferenceDevice? CropDevice, string? LastError);

/// <summary>
/// 后台给照片记视觉查询的标签（docs/design/visual-lookup.md 第 6 节）：跟在场景分析后面，只拿存好的场景特征和名字表比
/// （全库几秒）。<see cref="CropInBackground"/> 打开时，认成鸟、猫、狗、动物、植物又不到「很像」的照片再从原图找框、
/// 裁出来算一次特征；第 2 步在图库上试过（约 1,000 张要裁、2 分钟，只多 3 个「很像」、2 个是错的），所以默认关着，
/// 裁框只在大图里现查时用（<see cref="LookupNowAsync"/>）。
/// 拍文件的照片不认（<see cref="DocumentPhotos"/>）。场景搜索关着时不做（数据关的时候已经一起删了）。
/// 名字表第一次用到时才读；和场景模型的版本对不上时状态是「不可用」。
/// </summary>
public sealed class LookupAnalyzer : IAsyncDisposable
{
    private const int PageSize = 500;
    private const int NotifyEvery = 500;
    private static readonly TimeSpan s_pausePoll = TimeSpan.FromSeconds(1);

    private readonly LibraryDatabase _db;
    private readonly Func<LabelTable?> _loadTable;
    private readonly Func<int?> _sceneVersion;
    private readonly Func<string, CancellationToken, Task<BgraImage>>? _decode;
    private readonly Func<bool, ILookupCropEngine>? _createCropEngine;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lock = new();
    // 裁框的模型：后台一轮和大图里现查共用，一次只给一个人用
    private readonly SemaphoreSlim _cropGate = new(1, 1);

    private Lazy<(LabelTable? Table, LookupMatcher? Matcher)> _table;
    private Task? _loop;
    private bool _rerun;
    private ILookupCropEngine? _cropEngine;
    private bool _cropUnavailable;
    private LookupAnalysisStatus _status = new(LookupPhase.Idle, 0, 0, null, null);

    /// <param name="loadTable">读名字表（Assets/lookup/labels.bin.gz）；读不了返回 null。</param>
    /// <param name="sceneVersion">场景模型包的版本（没下载时 null）。</param>
    /// <param name="decode">解原图（长边 1280 左右）；null 时不裁框。</param>
    /// <param name="createCropEngine">参数是 preferGpu；null 时不裁框。加载失败抛异常（这次运行不再裁）。</param>
    public LookupAnalyzer(LibraryDatabase db, Func<LabelTable?> loadTable, Func<int?> sceneVersion,
        Func<string, CancellationToken, Task<BgraImage>>? decode = null, Func<bool, ILookupCropEngine>? createCropEngine = null)
    {
        (_db, _loadTable, _sceneVersion, _decode, _createCropEngine) = (db, loadTable, sceneVersion, decode, createCropEngine);
        _table = NewTable();
    }

    private Lazy<(LabelTable?, LookupMatcher?)> NewTable() => new(() =>
    {
        LabelTable? t;
        try { t = _loadTable(); }
        catch { t = null; }
        return (t, t is null ? null : new LookupMatcher(t));
    }, isThreadSafe: true);

    /// <summary>为 true 时暂停（两张之间检查）。</summary>
    public Func<bool> IsPaused { get; set; } = () => false;

    /// <summary>后台也裁框（默认不裁，见类的说明）。</summary>
    public bool CropInBackground { get; set; }

    /// <summary>场景搜索开着没有（关着时不做）。</summary>
    public Func<bool> IsEnabled { get; set; } = () => true;

    /// <summary>场景模型的版本 → 拍文件的词的特征（<see cref="DocumentPhotos.AllPrompts"/>）；没有时 null（不排除拍文件的）。</summary>
    public Func<int, IReadOnlyList<float[]>?>? DocumentPrompts { get; set; }

    public LookupAnalysisStatus Status { get { lock (_lock) return _status; } }

    /// <summary>记了新标签（后台线程上触发）。</summary>
    public event EventHandler? ResultsChanged;

    /// <summary>名字表（第一次访问时读，后台线程上用）；读不了时 null。</summary>
    public LabelTable? Table => _table.Value.Table;

    /// <summary>认东西用的（名字表读不了时 null）。</summary>
    public LookupMatcher? Matcher => _table.Value.Matcher;

    /// <summary>名字表和场景模型版本对得上（能认）时的版本；不然 null。</summary>
    private int? UsableSceneVersion()
    {
        int? v;
        try { v = _sceneVersion(); }
        catch { v = null; }
        return v is { } x && Table is { } t && t.ModelVersion == x ? x : null;
    }

    public void Request()
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested) return;
            if (_loop is { IsCompleted: false }) { _rerun = true; return; }
            _rerun = false;
            var ct = _shutdown.Token;
            _loop = Task.Run(() => LoopAsync(ct));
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
                bool any = await RunOnceAsync(ct).ConfigureAwait(false);
                if (any) ResultsChanged?.Invoke(this, EventArgs.Empty);
                lock (_lock)
                {
                    if (!_rerun)
                    {
                        if (_status.Phase is not (LookupPhase.Unavailable or LookupPhase.Off))
                            _status = _status with { Phase = LookupPhase.Idle, Done = 0, Total = 0 };
                        return;
                    }
                    _rerun = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_lock) _status = _status with { Phase = LookupPhase.Idle, Done = 0, Total = 0, LastError = ex.Message };
        }
        finally
        {
            await ReleaseCropEngineAsync().ConfigureAwait(false);   // 做完一轮就释放（约 400 MB）
        }
    }

    private async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        if (!IsEnabled())
        {
            lock (_lock) _status = new LookupAnalysisStatus(LookupPhase.Off, 0, 0, null, null);
            return false;
        }
        if (UsableSceneVersion() is not { } sv || Matcher is not { } matcher)
        {
            lock (_lock) _status = new LookupAnalysisStatus(LookupPhase.Unavailable, 0, 0, null,
                Table is null ? L("无法读取名称表") : null);
            return false;
        }
        lock (_lock) if (_status.Phase is LookupPhase.Unavailable or LookupPhase.Off) _status = _status with { Phase = LookupPhase.Idle, LastError = null };

        IReadOnlyList<float[]>? docPrompts = null;
        try { docPrompts = DocumentPrompts?.Invoke(sv); }
        catch { }

        int tv = matcher.TagVersion;
        var first = _db.GetLookupPending(sv, tv, PageSize);
        if (first.Count == 0) return false;
        int total = first.Count < PageSize ? first.Count : _db.GetLookupPending(sv, tv, int.MaxValue).Count;
        int done = 0, sinceNotify = 0;
        bool any = false;
        var seen = new HashSet<long>();   // 这一轮做过的：写不进去（配方刚变）也不反复做
        var page = first;
        while (page.Count > 0)
        {
            bool progressed = false;
            foreach (var p in page)
            {
                if (!seen.Add(p.PhotoId)) continue;
                progressed = true;
                await WaitWhilePausedAsync(done, total, ct).ConfigureAwait(false);
                if (!IsEnabled()) return any;   // 刚关掉
                SetStatus(LookupPhase.Analyzing, done, total);
                bool isDoc = docPrompts is not null && DocumentPhotos.Probability(p.Embedding, docPrompts) >= DocumentPhotos.Threshold;
                var r = await MatchAsync(matcher, p, isDoc, background: true, ct).ConfigureAwait(false);
                any |= _db.SaveLookupResult(p.PhotoId, tv, p.RecipeHash, r.FromCrop, LookupTags.FromResult(r), DateTime.UtcNow);
                done++;
                if (++sinceNotify >= NotifyEvery) { sinceNotify = 0; ResultsChanged?.Invoke(this, EventArgs.Empty); }
            }
            if (!progressed) break;
            page = _db.GetLookupPending(sv, tv, PageSize + seen.Count).Where(x => !seen.Contains(x.PhotoId)).Take(PageSize).ToList();
        }
        return any;
    }

    /// <summary>
    /// 认一张：先整张；后台只在认成要裁的类、又不到「很像」时裁框（<paramref name="background"/> 为 false 时，要裁的类都裁）。
    /// </summary>
    private async Task<LookupResult> MatchAsync(LookupMatcher matcher, LookupPending p, bool isDoc, bool background, CancellationToken ct)
    {
        var r = matcher.Match(p.Embedding, default, p.Location, p.Rejected, isDoc);
        if (!p.CanCrop || r.Category is not { } c || !LookupMatcher.UsesCrop(c)) return r;
        if (background && (!CropInBackground || r.Tier == LookupTier.Strong)) return r;
        var crop = await EncodeCropAsync(p.FullPath, c, ct).ConfigureAwait(false);
        if (crop is not { } x) return r;
        var rc = matcher.Match(p.Embedding, x.Vector, p.Location, p.Rejected, isDoc);
        return rc.FromCrop ? rc with { CropRegion = x.Region } : rc;
    }

    /// <summary>从原图找这一类的框、裁出来算特征；没框、解不了、没有模型时 null。</summary>
    private async Task<(float[] Vector, LookupRegion Region)?> EncodeCropAsync(string path, LookupCategory c, CancellationToken ct)
    {
        if (_decode is null || _createCropEngine is null) return null;
        lock (_lock) if (_cropUnavailable) return null;
        BgraImage image;
        try { image = await _decode(path, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }   // 读不了、解不了：只用整张

        await _cropGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cropEngine is null)
            {
                try { _cropEngine = _createCropEngine(true); }
                catch (Exception ex)
                {
                    lock (_lock) { _cropUnavailable = true; _status = _status with { LastError = L("无法加载裁剪框模型：") + ex.Message }; }
                    return null;
                }
                lock (_lock) _status = _status with { CropDevice = _cropEngine.Device };
            }
            try { return Crop(_cropEngine, image, c); }
            catch (Exception ex) when (_cropEngine.Device == InferenceDevice.DirectML)
            {
                // 显卡出错：换 CPU 再试这一张
                _cropEngine.Dispose();
                _cropEngine = null;
                try { _cropEngine = _createCropEngine(false); }
                catch { lock (_lock) _cropUnavailable = true; return null; }
                lock (_lock) _status = _status with { CropDevice = _cropEngine.Device, LastError = L("显卡出错，已改用 CPU：") + ex.Message };
                try { return Crop(_cropEngine, image, c); }
                catch { return null; }
            }
            catch { return null; }
        }
        finally { _cropGate.Release(); }
    }

    private static (float[] Vector, LookupRegion Region)? Crop(ILookupCropEngine engine, BgraImage image, LookupCategory c)
    {
        var box = LookupCrops.PickBox(engine.Detect(image), c, image.Width, image.Height);
        if (box is null) return null;
        var region = new LookupRegion(box.X / image.Width, box.Y / image.Height, box.W / image.Width, box.H / image.Height);
        return (engine.Encode(LookupCrops.Crop(image, box)), region);
    }

    private async Task ReleaseCropEngineAsync()
    {
        await _cropGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _cropEngine?.Dispose();
            _cropEngine = null;
        }
        finally { _cropGate.Release(); }
    }

    /// <summary>
    /// 大图里现查一张（第 9 节）：用存好的场景特征，要裁的类都从原图裁（约 0.3 秒，第一次要加载模型）。
    /// 不能认（场景搜索关着、模型没下载、这张还没分析）时 null。不写数据库。
    /// </summary>
    public async Task<LookupResult?> LookupNowAsync(long photoId, CancellationToken ct)
    {
        if (!IsEnabled() || UsableSceneVersion() is not { } sv || Matcher is not { } matcher) return null;
        var p = await Task.Run(() => _db.GetLookupInput(photoId, sv), ct).ConfigureAwait(false);
        if (p is null) return null;
        IReadOnlyList<float[]>? docPrompts = null;
        try { docPrompts = DocumentPrompts?.Invoke(sv); }
        catch { }
        bool isDoc = docPrompts is not null && DocumentPhotos.Probability(p.Embedding, docPrompts) >= DocumentPhotos.Threshold;
        try { return await MatchAsync(matcher, p, isDoc, background: false, ct).ConfigureAwait(false); }
        finally
        {
            // 后台没在跑时不留着模型
            bool idle;
            lock (_lock) idle = _loop is null or { IsCompleted: true };
            if (idle) await ReleaseCropEngineAsync().ConfigureAwait(false);
        }
    }

    private async Task WaitWhilePausedAsync(int done, int total, CancellationToken ct)
    {
        while (IsPaused())
        {
            SetStatus(LookupPhase.Waiting, done, total);
            await Task.Delay(s_pausePoll, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    private void SetStatus(LookupPhase phase, int done, int total)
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
        await ReleaseCropEngineAsync().ConfigureAwait(false);
        _shutdown.Dispose();
    }
}
