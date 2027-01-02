using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Ocr;
using SmartPhoto.Core.Ml;
using SmartPhoto.Core.Scene;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.ViewModels;

/// <summary>场景 / 物体搜索：后台分析的调度、开关、诊断里的状态（式样书 docs/design/scene-search.md）。</summary>
public sealed partial class MainViewModel
{
    private SceneStats? _sceneStats;
    private DateTime _lastSceneStatsRead;
    private bool _readingSceneStats;
    private SynchronizationContext? _sceneUiContext;

    private SceneAnalyzer? Scene => _library.Scene;

    /// <summary>设置 › 诊断里的状态行。</summary>
    [ObservableProperty]
    public partial string SceneStatus { get; set; } = "";

    /// <summary>分析出了新结果（UI 线程上触发）。第 3 步搜索用的特征重读。</summary>
    public event EventHandler? SceneResultsChanged;

    /// <summary>「按照片内容搜索」开着没有。</summary>
    public bool SceneSearchEnabled => Scene?.Enabled ?? false;

    /// <summary>
    /// 搜索结果副标题里的一句：还没分析完时「还有 3,200 张照片没有分析完，结果可能不全」；模型包没下载时提示去设置里下载；
    /// 都没有（或者关着）时是空串。
    /// </summary>
    [ObservableProperty]
    public partial string SceneSearchNote { get; set; } = "";

    /// <summary>内容像这个词的照片 id（搜索框用，后台线程调用）；不按内容找时为 null。</summary>
    public System.Collections.Generic.IReadOnlySet<long>? SearchScene(string term) => _library.SceneSearch?.Search(term);

    /// <summary>内容像这一整句的照片 id（「sunset at the beach」；<paramref name="words"/> 是里面的实词）；不按内容找时为 null。</summary>
    public System.Collections.Generic.IReadOnlySet<long>? SearchScenePhrase(string phrase, System.Collections.Generic.IReadOnlyList<string> words) =>
        _library.SceneSearch?.SearchPhrase(phrase, words);

    // ---------------- 模型包：下载、导入、删除（第 13 节「下载来源」） ----------------

    private static readonly HttpClient SceneHttp = new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    private CancellationTokenSource? _sceneDownloadCts;

    /// <summary>模型包在不在（文件齐全）。</summary>
    [ObservableProperty]
    public partial bool SceneModelInstalled { get; set; }

    /// <summary>正在下载或导入模型包。</summary>
    [ObservableProperty]
    public partial bool SceneModelBusy { get; set; }

    /// <summary>下载 / 导入的进度（0–100）。</summary>
    [ObservableProperty]
    public partial double SceneModelProgress { get; set; }

    /// <summary>设置 › 搜索里模型包的一行说明。</summary>
    [ObservableProperty]
    public partial string SceneModelText { get; set; } = "";

    public static string SceneModelSizeText => FormatBytes(SceneModelPackage.TotalBytes);
    public static string SceneModelPageUrl => SceneModelPackage.PageUrl;

    private void RefreshSceneModelState()
    {
        if (SceneModelBusy) return;
        var dir = _library.SceneModelDirectory;
        SceneModelInstalled = SceneModels.TryReadVersion(dir) is not null;
        long partial = SceneModelInstalled ? 0 : SceneModelPackage.PartialBytes(dir);
        SceneModelText = SceneModelInstalled
            ? L($"模型包已下载（{SceneModelSizeText}，保存在本机，搜索时无需联网）。")
            : partial > 0
                ? L($"模型包已下载部分（{FormatBytes(partial)} / {SceneModelSizeText}），点击「下载」继续。")
                : L($"需要先下载模型包（{SceneModelSizeText}，只需从 Hugging Face 下载一次）。下载后将在后台分析照片，之后的搜索均在本机完成。");
    }

    /// <summary>从 Hugging Face 下载模型包（断了接着下）。返回出错信息；成功或取消时为 null。</summary>
    public Task<string?> DownloadSceneModelsAsync() => RunSceneModelJobAsync(L("正在下载模型包"),
        async (dir, progress, ct) =>
        {
            await SceneModelPackage.DownloadAsync(SceneHttp, dir, progress, ct);
            return [];
        });

    /// <summary>从文件夹导入模型包。返回出错信息；成功或取消时为 null。</summary>
    public Task<string?> ImportSceneModelsAsync(string folder) => RunSceneModelJobAsync(L("正在导入模型包"),
        (dir, progress, ct) => SceneModelPackage.ImportAsync(folder, dir, progress, ct));

    public void CancelSceneModelJob() => _sceneDownloadCts?.Cancel();

    private async Task<string?> RunSceneModelJobAsync(string verb,
        Func<string, IProgress<ModelDownloadProgress>, CancellationToken, Task<System.Collections.Generic.IReadOnlyList<string>>> job)
    {
        if (SceneModelBusy || Scene is null) return null;
        SceneModelBusy = true;
        SceneModelProgress = 0;
        SceneModelText = $"{verb}…";
        using var cts = _sceneDownloadCts = new CancellationTokenSource();
        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            SceneModelProgress = p.Fraction * 100;
            SceneModelText = L($"{verb}：{FormatBytes(p.Done)} / {FormatBytes(p.Total)}");
        });
        string? error = null;
        try
        {
            var dir = _library.SceneModelDirectory;
            var bad = await Task.Run(() => job(dir, progress, cts.Token));
            if (bad.Count > 0)
                error = L($"以下文件缺失或与应用要求的不一致：{string.Join(L("、"), bad)}。请从 Hugging Face 的模型包页面重新下载。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is SceneModelsUnavailableException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            error = ex.Message;
        }
        finally
        {
            _sceneDownloadCts = null;
            SceneModelBusy = false;
        }
        RefreshSceneModelState();
        if (SceneModelInstalled)
        {
            _library.SceneSearch?.Invalidate();
            _lastSceneStatsRead = default;
            RequestScene();
            RequestMemoriesSoon();   // 只按亮度看过的视频用模型重看（docs/design/clip-quality.md）
        }
        await UpdateSceneStatusAsync();
        return error;
    }

    /// <summary>删掉模型包（只在开关关着时：这时模型没加载）。</summary>
    public async Task<string?> DeleteSceneModelsAsync()
    {
        if (SceneModelBusy || SceneSearchEnabled) return null;
        _library.SceneSearch?.Unload();
        string? error = null;
        try { await Task.Run(() => SceneModelPackage.Delete(_library.SceneModelDirectory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
        RefreshSceneModelState();
        await UpdateSceneStatusAsync();
        return error;
    }

    private static string FormatBytes(long bytes) => bytes >= 1_000_000 ? $"{bytes / 1_000_000.0:N0} MB" : $"{bytes / 1000.0:N0} KB";

    /// <summary>启动时调一次：设置暂停条件，开始分析（模型包没下载时什么都不做）。</summary>
    private void StartScene()
    {
        if (Scene is not { } s) return;
        _sceneUiContext = SynchronizationContext.Current;
        // 投递到 UI 线程的回调里抛异常会直接结束进程（0xC000027B），所以兜住
        s.ResultsChanged += (_, _) => _sceneUiContext?.Post(_ =>
        {
            try { _lastSceneStatsRead = default; _library.SceneSearch?.Invalidate(); SceneResultsChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { App.LogCrash("内容分析结果", ex); }
        }, null);
        // 扫描、导入、补缩略图、重复分析、文字识别、人物识别都闲下来以后做；私密相册在移动时也停（第 6 节）
        s.IsPaused = () => AppPurpose.IsSimple || IsScanning || ImportBusy() || _vaultBusy || Thumbnails.GetStats().IsBackgroundRunning
                           || Duplicates?.Status.Phase is not (null or DuplicateAnalysisPhase.Idle)
                           || Ocr?.Status.Phase is not (null or OcrPhase.Idle)
                           || Faces?.Status.Phase is not (null or FacePhase.Idle or FacePhase.Off or FacePhase.Unavailable);
        if (!AppSettings.SceneSearchEnabled) s.StartDisabled();
        RefreshSceneModelState();
        // 新照片扫描完时缩略图还没生成，那时要分析的是 0 张；缩略图写进数据库后再叫一次，不然要到下次启动才分析
        Thumbnails.StatesSaved += (_, _) => s.Request();
        s.Request();
    }

    private void RequestScene() => Scene?.Request();

    /// <summary>设置里的开关。关掉时停下分析、删掉全部内容特征（调用方先确认）。</summary>
    public async Task SetSceneSearchEnabledAsync(bool enabled)
    {
        if (Scene is not { } s || s.Enabled == enabled) return;
        AppSettings.SceneSearchEnabled = enabled;
        if (enabled) { s.Enable(); RequestMemoriesSoon(); }
        else
        {
            _library.SceneSearch?.Unload();
            await s.DisableAndDeleteAllAsync();
        }
        _library.SceneSearch?.Invalidate();
        _lastSceneStatsRead = default;
        RefreshSceneModelState();
        await UpdateSceneStatusAsync();
        SceneResultsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>由缩略图状态的定时器调用（UI 线程）。数据库统计每 5 秒读一次。</summary>
    private async Task UpdateSceneStatusAsync()
    {
        if (Scene is not { } s) { SceneStatus = L("按内容搜索不可用。"); SceneSearchNote = ""; return; }
        if (!_readingSceneStats && DateTime.UtcNow - _lastSceneStatsRead > TimeSpan.FromSeconds(5) && s.ModelVersion is { } v)
        {
            _readingSceneStats = true;
            _lastSceneStatsRead = DateTime.UtcNow;
            _lookupStats = null;   // 视觉查询的统计跟着一起重读
            try { _sceneStats = await Task.Run(() => _library.Database.GetSceneStats(v)); }
            catch { }
            finally { _readingSceneStats = false; }
        }
        SceneStatus = FormatSceneStatus(s.Status, s.ModelVersion is null ? null : _sceneStats) + await FormatLookupStatusAsync();
        // 没开也说一声（docs/design/i18n-setup-wizard.md 第 10 节第 8 条：不藏，告诉人在哪里打开）
        SceneSearchNote = AppPurpose.IsSimple ? ""
            : !s.Enabled ? L("按内容搜索未开启，可在设置 › 搜索中开启")
            : !SceneModelInstalled ? (SceneModelBusy ? L("按内容搜索的模型包仍在下载") : L("如需按照片内容搜索，请先在设置 › 搜索中下载模型包"))
            : s.ModelVersion is not null && _sceneStats is { Pending: > 0 } st ? L($"仍有 {st.Pending:N0} 张照片未完成分析，结果可能不完整")
            : "";
    }

    private static string FormatSceneStatus(SceneAnalysisStatus s, SceneStats? stats)
    {
        if (s.Phase == ScenePhase.Off) return L("按内容搜索：已关闭（不进行分析，也未保存任何内容特征）。");
        var head = s.Phase switch
        {
            ScenePhase.Loading => L("正在加载模型"),
            ScenePhase.Analyzing => L($"正在分析 {s.Done:N0} / {s.Total:N0}"),
            ScenePhase.Waiting when AppPurpose.IsSimple => L("已暂停（当前用途为「简单看图和调色」）"),
            ScenePhase.Waiting => L($"等待扫描、缩略图、重复分析、文字识别或人物识别完成后继续（{s.Done:N0} / {s.Total:N0}）"),
            ScenePhase.Unavailable => s.LastError is null ? L("模型包尚未下载") : L("不可用"),
            _ => L("空闲"),
        };
        var line = L($"按内容搜索：{head}");
        if (s.Device is { } d) line += d == InferenceDevice.DirectML ? L(" · 使用显卡（DirectML）") : L(" · 使用 CPU");
        if (stats is { } t) line += L($"\n已分析 {t.Done:N0} / {t.Photos:N0} 张；失败 {t.Failed:N0} 张");
        if (s.LastError is not null) line += L($"\n最近一次{(s.Phase == ScenePhase.Unavailable ? L("错误") : L("失败"))}：{s.LastError}");
        return line;
    }
}
