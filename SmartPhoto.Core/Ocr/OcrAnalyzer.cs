using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Ocr;

/// <summary>
/// 识别一张照片：读原图、解码、用几种语言各识别一遍。Core 不碰解码和 OCR：Windows 上的实现在应用项目里。
/// 读不了文件（被占用、云盘仅在线）抛 <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>（这次跳过）；
/// 解不了（格式坏了、缺解码器）抛别的异常（记为失败）。太小的图返回空结果。
/// </summary>
public interface IOcrRecognizer
{
    Task<IReadOnlyList<OcrLanguageResult>> RecognizeAsync(string path, IReadOnlyList<string> languages, CancellationToken ct);
}

public enum OcrPhase { Idle, Waiting, Recognizing }

public sealed record OcrAnalysisStatus(OcrPhase Phase, int Done, int Total, string? LastError);

/// <summary>
/// 后台文字识别（式样书 docs/design/ocr.md 3.6）。一个工作线程，没有相机信息的图片先识别，然后新照片优先；
/// <see cref="IsPaused"/> 为 true 时（扫描、导入、补缩略图、重复分析）在两张之间停下来等。
/// <see cref="Request"/> 随时可以调；正在做时，做完这一轮再来一轮（新扫进来的、改了语言的）。
/// </summary>
public sealed class OcrAnalyzer : IAsyncDisposable
{
    private const int PageSize = 100;
    /// <summary>每识别这么多张通知一次（搜索结果可以刷新了）。</summary>
    private const int NotifyEvery = 50;
    private static readonly TimeSpan s_pausePoll = TimeSpan.FromSeconds(1);

    private readonly LibraryDatabase _db;
    private readonly IOcrRecognizer _recognizer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lock = new();
    // 这次运行里读不了的文件（被占用、仅在线）：不反复重试，下次启动再试
    private readonly HashSet<long> _skipped = [];
    private readonly LinkedList<long> _priority = [];

    private Task? _loop;
    private bool _rerun;
    private OcrAnalysisStatus _status = new(OcrPhase.Idle, 0, 0, null);

    public OcrAnalyzer(LibraryDatabase db, IOcrRecognizer recognizer)
    {
        _db = db;
        _recognizer = recognizer;
    }

    /// <summary>为 true 时暂停（在两张之间检查）。</summary>
    public Func<bool> IsPaused { get; set; } = () => false;

    /// <summary>用哪几种语言识别（如 ["zh-Hans-CN", "ja"]）。为空时不识别。</summary>
    public Func<IReadOnlyList<string>> Languages { get; set; } = () => [];

    public OcrAnalysisStatus Status { get { lock (_lock) return _status; } }

    /// <summary>识别出了新结果（后台线程上触发，每 50 张和每轮结束各一次）。</summary>
    public event EventHandler? ResultsChanged;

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

    /// <summary>大图里点了「文字」、这张还没识别：排到队首（不管有没有暂停）。</summary>
    public void Prioritize(long photoId)
    {
        lock (_lock)
        {
            _priority.Remove(photoId);
            _priority.AddFirst(photoId);
            _skipped.Remove(photoId);
        }
        Request();
    }

    /// <summary>等当前这一轮做完（测试用）。</summary>
    public Task WhenIdleAsync()
    {
        lock (_lock) return _loop ?? Task.CompletedTask;
    }

    /// <summary>语言列表的存法（"zh-Hans-CN,ja"），和数据库里 ocr.langs 一致。</summary>
    public static string LanguageKey(IReadOnlyList<string> languages) => string.Join(",", languages);

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await RunOnceAsync(ct).ConfigureAwait(false);
                ResultsChanged?.Invoke(this, EventArgs.Empty);
                lock (_lock)
                {
                    if (!_rerun && _priority.Count == 0) { _status = _status with { Phase = OcrPhase.Idle, Done = 0, Total = 0 }; return; }
                    _rerun = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_lock) _status = _status with { Phase = OcrPhase.Idle, Done = 0, Total = 0, LastError = ex.Message };
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var languages = Languages();
        if (languages.Count == 0) return;
        var key = LanguageKey(languages);
        int total = Pending(key, int.MaxValue).Count, done = 0, sinceNotify = 0;

        while (true)
        {
            // 先做插队的（大图里正在看的那张），再按顺序取一页
            long? first;
            lock (_lock)
            {
                first = _priority.First?.Value;
                if (first is not null) _priority.RemoveFirst();
            }
            var page = first is { } pid
                ? _db.GetOcrPending(key, int.MaxValue).Where(p => p.Id == pid).ToList()
                : Pending(key, PageSize);
            if (first is null && page.Count == 0) return;

            foreach (var item in page)
            {
                // 等的时候有插队的：这一张先不做，回去先做插队的
                if (first is null && await WaitWhilePausedAsync(done, total, ct).ConfigureAwait(false)) break;
                SetStatus(OcrPhase.Recognizing, done, total);
                await RecognizeOneAsync(item, languages, key, ct).ConfigureAwait(false);
                done++;
                if (++sinceNotify >= NotifyEvery) { sinceNotify = 0; ResultsChanged?.Invoke(this, EventArgs.Empty); }
                // 识别途中有插队的：先去做它
                bool jump;
                lock (_lock) jump = _priority.Count > 0;
                if (jump && first is null) break;
            }
        }
    }

    /// <summary>待识别的（去掉这次读不了的），最多 <paramref name="limit"/> 张。</summary>
    private List<(long Id, string FullPath, long FileSize, long MTimeTicks)> Pending(string key, int limit)
    {
        HashSet<long> skipped;
        lock (_lock) skipped = [.. _skipped];
        int fetch = limit == int.MaxValue ? int.MaxValue : limit + skipped.Count;
        return _db.GetOcrPending(key, fetch).Where(p => !skipped.Contains(p.Id)).Take(limit).ToList();
    }

    private async Task RecognizeOneAsync((long Id, string FullPath, long FileSize, long MTimeTicks) item,
        IReadOnlyList<string> languages, string key, CancellationToken ct)
    {
        try
        {
            if (IsOnlineOnly(item.FullPath)) { lock (_lock) _skipped.Add(item.Id); return; }
            var results = await _recognizer.RecognizeAsync(item.FullPath, languages, ct).ConfigureAwait(false);
            var (text, display, lines) = OcrText.Combine(results);
            _db.SaveOcr(item.Id, item.FileSize, item.MTimeTicks, key, OcrState.Done, text, display, lines, DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_lock) _skipped.Add(item.Id);   // 被占用、没权限：这次跳过
        }
        catch (Exception ex)
        {
            // 解不了：记为失败，「重新识别全部」会再试
            _db.SaveOcr(item.Id, item.FileSize, item.MTimeTicks, key, OcrState.Failed, "", null, [], DateTime.UtcNow);
            lock (_lock) _status = _status with { LastError = $"{Path.GetFileName(item.FullPath)}: {ex.Message}" };
        }
    }

    /// <summary>暂停时等着；等的过程中有插队的就返回 true（调用方先去做插队的）。</summary>
    private async Task<bool> WaitWhilePausedAsync(int done, int total, CancellationToken ct)
    {
        while (IsPaused())
        {
            lock (_lock) if (_priority.Count > 0) return true;
            SetStatus(OcrPhase.Waiting, done, total);
            await Task.Delay(s_pausePoll, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        return false;
    }

    private void SetStatus(OcrPhase phase, int done, int total)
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
