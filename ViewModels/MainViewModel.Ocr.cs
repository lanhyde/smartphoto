using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Ocr;

namespace SmartPhoto.ViewModels;

/// <summary>文字识别：后台识别的调度、识别语言、设置页上的状态（式样书 docs/design/ocr.md）。</summary>
public sealed partial class MainViewModel
{
    private OcrStats? _ocrStats;
    private DateTime _lastOcrStatsRead;
    private bool _readingOcrStats;
    private SynchronizationContext? _ocrUiContext;

    private OcrAnalyzer? Ocr => _library.Ocr;

    /// <summary>设置 › 文字识别里的状态行。</summary>
    [ObservableProperty]
    public partial string OcrStatus { get; set; } = "";

    /// <summary>识别出了新结果（UI 线程上触发）。搜索结果可以刷新了。</summary>
    public event EventHandler? OcrResultsChanged;

    /// <summary>
    /// 搜索结果副标题里的一句：还没识别完时是「照片里的文字还在识别（3,214 / 10,846）」，识别完了（或者不识别）是空串。
    /// </summary>
    [ObservableProperty]
    public partial string OcrSearchNote { get; set; } = "";

    /// <summary>照片里的文字包含这个词的照片 id（搜索框用，后台线程调用）。</summary>
    public IReadOnlySet<long> SearchPhotoText(string term) => _library.Database.SearchOcr(term);

    /// <summary>启动时调一次：设置暂停条件和语言，开始识别（升到 v10 后第一次会识别整个图库，约 1.5 小时）。</summary>
    private void StartOcr()
    {
        if (Ocr is not { } o) return;
        _ocrUiContext = SynchronizationContext.Current;
        // 投递到 UI 线程的回调里抛异常会直接结束进程（0xC000027B），所以兜住
        o.ResultsChanged += (_, _) => _ocrUiContext?.Post(_ =>
        {
            try { _lastOcrStatsRead = default; OcrResultsChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { App.LogCrash("文字识别结果", ex); }
        }, null);
        o.IsPaused = () => AppPurpose.IsSimple || IsScanning || ImportBusy() || _vaultBusy || Thumbnails.GetStats().IsBackgroundRunning
                           || Duplicates?.Status.Phase is not (null or DuplicateAnalysisPhase.Idle);
        var languages = AppSettings.OcrLanguages;
        o.Languages = () => languages;
        _ocrLanguages = languages;
        o.Request();
    }

    private IReadOnlyList<string> _ocrLanguages = [];

    private void RequestOcr() => Ocr?.Request();

    /// <summary>当前的识别语言。</summary>
    public IReadOnlyList<string> OcrLanguages => _ocrLanguages;

    /// <summary>设置里改了识别语言：用旧语言识别过的会重新识别。</summary>
    public void SetOcrLanguages(IReadOnlyList<string> languages)
    {
        if (languages.SequenceEqual(_ocrLanguages)) return;
        AppSettings.OcrLanguages = languages;
        _ocrLanguages = languages;
        if (Ocr is { } o)
        {
            o.Languages = () => languages;
            o.Request();
        }
        _lastOcrStatsRead = default;
    }

    /// <summary>「重新识别全部」：清掉所有识别结果，从头来（失败的也会再试）。</summary>
    public async Task ResetOcrAsync()
    {
        await Task.Run(_library.Database.ResetOcr);
        _lastOcrStatsRead = default;
        RequestOcr();
    }

    /// <summary>一张照片的识别结果（大图的文字面板用）；还没识别时为 null。</summary>
    public Task<OcrRecord?> GetOcrAsync(long photoId) => Task.Run(() => _library.Database.GetOcr(photoId));

    /// <summary>照片里认出来的文字的字数（不算空白；还没识别为 0）。后台线程上调。</summary>
    public int OcrTextLength(long photoId) =>
        _library.Database.GetOcr(photoId)?.Text.Count(c => !char.IsWhiteSpace(c)) ?? 0;

    /// <summary>大图里点了「文字」、这张还没识别：排到队首。</summary>
    public void PrioritizeOcr(long photoId) => Ocr?.Prioritize(photoId);

    /// <summary>由缩略图状态的定时器调用（UI 线程）。数据库统计每 5 秒读一次。</summary>
    private async Task UpdateOcrStatusAsync()
    {
        if (Ocr is not { } o) return;
        if (!_readingOcrStats && DateTime.UtcNow - _lastOcrStatsRead > TimeSpan.FromSeconds(5))
        {
            _readingOcrStats = true;
            _lastOcrStatsRead = DateTime.UtcNow;
            try { _ocrStats = await Task.Run(_library.Database.GetOcrStats); }
            catch { }
            finally { _readingOcrStats = false; }
        }
        OcrStatus = FormatOcrStatus(o.Status, _ocrStats, _ocrLanguages);
        OcrSearchNote = AppPurpose.IsFull && _ocrLanguages.Count > 0 && _ocrStats is { Pending: > 0 } st
            ? L($"照片中的文字仍在识别（{st.Done + st.Failed:N0} / {st.Photos:N0}）")
            : "";
    }

    private static string FormatOcrStatus(OcrAnalysisStatus s, OcrStats? stats, IReadOnlyList<string> languages)
    {
        if (languages.Count == 0) return L("未选择识别语言，不进行识别。");
        var head = s.Phase switch
        {
            OcrPhase.Recognizing => L($"正在识别 {s.Done:N0} / {s.Total:N0}"),
            OcrPhase.Waiting when AppPurpose.IsSimple => L("已暂停（当前用途为「简单看图和调色」）"),
            OcrPhase.Waiting => L($"等待扫描、缩略图或重复分析完成后继续（{s.Done:N0} / {s.Total:N0}）"),
            _ => L("空闲"),
        };
        var line = L($"文字识别：{head}");
        if (stats is { } t)
            line += L($"\n已识别 {t.Done:N0} / {t.Photos:N0} 张，其中有文字 {t.WithText:N0} 张；失败 {t.Failed:N0} 张");
        if (s.LastError is not null) line += L($"\n最近一次失败：{s.LastError}");
        return line;
    }
}
