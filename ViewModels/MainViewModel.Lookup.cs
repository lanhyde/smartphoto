using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Lookup;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Scene;

namespace SmartPhoto.ViewModels;

/// <summary>视觉查询（docs/design/visual-lookup.md）：后台记标签的调度、搜索接标签、诊断里的一行。</summary>
public sealed partial class MainViewModel
{
    private LookupAnalyzer? Lookup => _library.Lookup;
    private (int Scanned, int Tagged)? _lookupStats;
    private readonly object _documentPromptsLock = new();

    /// <summary>启动时（场景分析之后）调一次。</summary>
    private void StartLookup()
    {
        if (Lookup is not { } l) return;
        var ui = SynchronizationContext.Current;
        l.ResultsChanged += (_, _) => ui?.Post(_ =>
        {
            try { _lookupStats = null; SceneResultsChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { App.LogCrash("视觉查询结果", ex); }
        }, null);
        // 场景分析在做（或者等别的做完）时也等着：认东西要它的特征
        l.IsPaused = () => AppPurpose.IsSimple || Scene is { } s && (s.IsPaused() || s.Status.Phase is ScenePhase.Loading or ScenePhase.Analyzing or ScenePhase.Waiting);
        l.DocumentPrompts = DocumentPromptsFor;
        if (Scene is { } scene) scene.ResultsChanged += (_, _) => l.Request();
        l.Request();
    }

    private void RequestLookup() => Lookup?.Request();

    /// <summary>拍文件的词的特征（回忆那边也用，算一次记着）。在后台线程上调。</summary>
    private IReadOnlyList<float[]> DocumentPromptsFor(int version)
    {
        lock (_documentPromptsLock)
        {
            if (_documentPrompts is not { } p || p.Version != version)
                _documentPrompts = p = (version, DocumentPhotos.EncodePrompts(_library.SceneModelDirectory));
            return p.Prompts;
        }
    }

    /// <summary>记了这个名字的标签的照片（搜索框用，后台线程调用）；名字表里没有这个名字时 null。</summary>
    public IReadOnlySet<long>? SearchLookup(string term)
    {
        if (Lookup is not { } l || !SceneSearchEnabled || l.Table is not { } table) return null;
        try
        {
            var ids = LookupTags.Search(table, _library.Database, term);
            return ids.Count == 0 ? null : ids.ToHashSet();
        }
        catch (Exception ex) { App.LogCrash("按标签搜索", ex); return null; }
    }

    /// <summary>诊断里场景搜索那几行后面接的一行（数据库统计跟着场景的一起每 5 秒读）。</summary>
    private async Task<string> FormatLookupStatusAsync()
    {
        if (Lookup is not { } l) return "";
        var s = l.Status;
        if (s.Phase == LookupPhase.Off) return "";
        if (s.Phase != LookupPhase.Unavailable && l.Matcher is { } m && _lookupStats is null)
        {
            try { _lookupStats = await Task.Run(() => _library.Database.GetLookupStats(m.TagVersion)); }
            catch { }
        }
        var head = s.Phase switch
        {
            LookupPhase.Analyzing => L($"正在识别 {s.Done:N0} / {s.Total:N0}"),
            LookupPhase.Waiting when AppPurpose.IsSimple => L("已暂停（当前用途为「简单看图和调色」）"),
            LookupPhase.Waiting => L($"等待内容分析完成后继续（{s.Done:N0} / {s.Total:N0}）"),
            LookupPhase.Unavailable => s.LastError ?? L("需要先下载按内容搜索的模型包"),
            _ => L("空闲"),
        };
        var line = L($"\n视觉查询：{head}");
        if (s.CropDevice is { } d) line += d == Core.Faces.InferenceDevice.DirectML ? L(" · 裁切框使用显卡") : L(" · 裁切框使用 CPU");
        if (_lookupStats is { } t) line += L($"\n已识别 {t.Scanned:N0} 张，已记录标签 {t.Tagged:N0} 张");
        if (s.LastError is not null && s.Phase != LookupPhase.Unavailable) line += L($"\n视觉查询最近一次错误：{s.LastError}");
        return line;
    }
    // ---------------- 大图（第 3 步） ----------------

    /// <summary>大图里现查的结果：认不了时 <see cref="Message"/> 说为什么。</summary>
    public sealed record ViewerLookup(LookupResult? Result, string? Message);

    /// <summary>大图里点「查询」：现查这一张（要裁的类从原图裁）。</summary>
    public async Task<ViewerLookup> LookupForViewerAsync(long photoId, CancellationToken ct)
    {
        if (Lookup is not { } l || !SceneSearchEnabled)
            return new(null, L("请先在设置 › 搜索中开启「按内容搜索」。"));
        if (await Task.Run(() => l.Matcher, ct) is null || l.Status.Phase == LookupPhase.Unavailable)
            return new(null, l.Status.LastError ?? L("请先在设置 › 搜索中下载按内容搜索的模型包。"));
        var r = await l.LookupNowAsync(photoId, ct);
        return r is null ? new(null, L("此照片尚未完成内容分析，请稍后再试。")) : new(r, null);
    }

    /// <summary>大图信息里「认出：××」：这张记下的标签（名字表里还有的）。</summary>
    public async Task<IReadOnlyList<LabelEntry>> GetLookupLabelsAsync(long photoId)
    {
        if (Lookup is not { } l || !SceneSearchEnabled) return [];
        return await Task.Run(() =>
        {
            if (l.Table is not { } table) return (IReadOnlyList<LabelEntry>)[];
            return _library.Database.GetLookupTags(photoId).Select(t => table[t.LabelId]).OfType<LabelEntry>().ToList();
        });
    }

    /// <summary>「不是这个」：记下来、删掉这个标签，后台重认这一张。</summary>
    public async Task RejectLookupAsync(long photoId, string labelId)
    {
        await Task.Run(() => _library.Database.RejectLookupLabel(photoId, labelId, DateTime.UtcNow));
        _lookupStats = null;
        RequestLookup();
    }

    /// <summary>撤销「不是这个」。</summary>
    public async Task UndoLookupRejectAsync(long photoId, string labelId)
    {
        await Task.Run(() => _library.Database.UndoLookupReject(photoId, labelId));
        _lookupStats = null;
        RequestLookup();
    }
}
