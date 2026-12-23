using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core;
using SmartPhoto.Core.Duplicates;

namespace SmartPhoto.ViewModels;

/// <summary>重复和相似照片：后台分析的调度和诊断信息（式样书 docs/design/duplicates.md）。</summary>
public sealed partial class MainViewModel
{
    private DuplicateAnalysisStats? _dupStats;
    private DateTime _lastDupStatsRead;
    private bool _readingDupStats;

    private DuplicateAnalyzer? Duplicates => _library.Duplicates;
    private SynchronizationContext? _uiContext;

    /// <summary>最近一次分组的结果（还没分过时为空）。</summary>
    public IReadOnlyList<DuplicateGroup> DuplicateGroups => Duplicates?.Groups ?? [];

    /// <summary>后台分析的状态（重复项页面的副标题用）。</summary>
    public DuplicateAnalysisStatus? DuplicateAnalysis => Duplicates?.Status;

    /// <summary>分组结果变了（在 UI 线程上触发）。</summary>
    public event EventHandler? DuplicateGroupsChanged;

    /// <summary>侧边栏「重复项」后面的组数；没有重复时为空（入口隐藏）。</summary>
    [ObservableProperty]
    public partial string DuplicateCountText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasDuplicates { get; set; }

    /// <summary>导入页在导入时返回 true（MainWindow 设置）。导入时后台分析让路。</summary>
    public Func<bool> ImportBusy { get; set; } = () => false;

    /// <summary>设置 › 诊断里「重复项」那几行。</summary>
    [ObservableProperty]
    public partial string DuplicateStatus { get; set; } = "";

    /// <summary>启动时调一次：设置暂停条件，开始第一轮分析（升级到 v9 后第一次会补算整个图库）。</summary>
    private void StartDuplicateAnalysis()
    {
        if (Duplicates is not { } d) return;
        _uiContext = SynchronizationContext.Current;
        // 投递到 UI 线程的回调里抛异常，WinUI 会直接结束进程（0xC000027B，crash.log 里什么都没有），所以这里兜住
        d.GroupsChanged += (_, _) => _uiContext?.Post(_ =>
        {
            try { OnDuplicateGroupsChanged(); }
            catch (Exception ex) { App.LogCrash("重复项分组结果", ex); }
        }, null);
        // 扫描、导入、补缩略图时都在读盘：先让它们做完（缩略图生成时自己会顺手算 pHash）
        d.IsPaused = () => IsScanning || ImportBusy() || _vaultBusy || Thumbnails.GetStats().IsBackgroundRunning;
        d.ImportRoot = () => AppSettings.ImportRoot;
        d.Request();
    }

    /// <summary>图库变了（扫描完、合并、恢复）以后再分析一轮。</summary>
    private void RequestDuplicateAnalysis() => Duplicates?.Request();

    private void OnDuplicateGroupsChanged()
    {
        int n = DuplicateGroups.Count;
        HasDuplicates = n > 0;
        DuplicateCountText = n > 0 ? n.ToString("N0", Loc.Culture) : "";
        DuplicateGroupsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 合并一组：<paramref name="removeIds"/> 移到「最近删除」，收藏和相簿转给 <paramref name="keepId"/>。
    /// 不刷新时间线（合并全部时一组一组调，最后调一次 <see cref="AfterDuplicatesChangedAsync"/>）。
    /// </summary>
    public Task<MergeUndo> MergeDuplicatesAsync(long keepId, IReadOnlyCollection<long> removeIds) =>
        Task.Run(() => _library.Database.MergeDuplicates(keepId, removeIds, DateTime.UtcNow));

    /// <summary>撤销几次合并（后合并的先撤销）。返回没能恢复的张数（已经从最近删除彻底删掉了）。</summary>
    public async Task<int> UndoMergesAsync(IReadOnlyList<MergeUndo> undos)
    {
        int lost = await Task.Run(() =>
        {
            int n = 0;
            for (int i = undos.Count - 1; i >= 0; i--) n += _library.Database.UndoMerge(undos[i]);
            return n;
        });
        await AfterDuplicatesChangedAsync();
        return lost;
    }

    /// <summary>「不是重复」：这些照片两两记下来，以后不再分到同一组。返回新记下的对（撤销用）。</summary>
    public async Task<IReadOnlyList<(long A, long B)>> IgnoreDuplicatesAsync(IReadOnlyCollection<long> ids)
    {
        var added = await Task.Run(() => _library.Database.IgnoreDuplicates(ids));
        RequestDuplicateAnalysis();
        return added;
    }

    /// <summary>撤销「不是重复」。</summary>
    public async Task UnignoreDuplicatesAsync(IReadOnlyCollection<(long A, long B)> pairs)
    {
        await Task.Run(() => _library.Database.UnignoreDuplicates(pairs));
        RequestDuplicateAnalysis();
    }

    /// <summary>合并、撤销以后：刷新时间线和最近删除，再分一次组（侧边栏组数跟着变）。</summary>
    public async Task AfterDuplicatesChangedAsync()
    {
        await RefreshPhotosAsync();
        RequestDuplicateAnalysis();
    }

    /// <summary>设置 › 诊断「重新分析重复项」：清掉 pHash、快速指纹、清晰度，从头算。「不是重复」的记录保留。</summary>
    public async Task ReanalyzeDuplicatesAsync()
    {
        await Task.Run(_library.Database.ResetDuplicateAnalysis);
        _lastDupStatsRead = default;
        RequestDuplicateAnalysis();
    }

    /// <summary>设置 › 诊断「清除『不是重复』记录」。</summary>
    public async Task ClearIgnoredDuplicatesAsync()
    {
        await Task.Run(_library.Database.ClearIgnoredDuplicates);
        _lastDupStatsRead = default;
        RequestDuplicateAnalysis();
    }

    /// <summary>由缩略图状态的定时器调用（UI 线程，每 0.5 秒）。数据库统计每 5 秒读一次。</summary>
    private async Task UpdateDuplicateStatusAsync()
    {
        if (Duplicates is not { } d) return;
        if (!_readingDupStats && DateTime.UtcNow - _lastDupStatsRead > TimeSpan.FromSeconds(5))
        {
            _readingDupStats = true;
            _lastDupStatsRead = DateTime.UtcNow;
            try { _dupStats = await Task.Run(_library.Database.GetDuplicateAnalysisStats); }
            catch { }
            finally { _readingDupStats = false; }
        }
        DuplicateStatus = FormatDuplicateStatus(d.Status, _dupStats);
    }

    private static string FormatDuplicateStatus(DuplicateAnalysisStatus s, DuplicateAnalysisStats? stats)
    {
        string Progress(string what) => s.Total > 0 ? string.Create(Loc.Culture, $"{what} {s.Done:N0} / {s.Total:N0}") : what;
        var head = s.Phase switch
        {
            DuplicateAnalysisPhase.Idle => L("重复分析：空闲"),
            DuplicateAnalysisPhase.Waiting => Progress(L("重复分析：等待扫描、导入或缩略图生成完成…")),
            DuplicateAnalysisPhase.Hashing => Progress(L("重复分析：补充计算 pHash")),
            DuplicateAnalysisPhase.Fingerprinting => Progress(L("重复分析：计算快速指纹（大小相同的文件）")),
            DuplicateAnalysisPhase.Sharpness => Progress(L("重复分析：计算清晰度（相似组）")),
            DuplicateAnalysisPhase.Grouping => L("重复分析：分组中"),
            _ => "",
        };
        var lines = head;
        if (s.Summary is { } sum)
            lines += L($"\n分组：完全相同 {sum.IdenticalGroups:N0} 组（可释放 {sum.IdenticalRemovableBytes / 1024.0 / 1024.0 / 1024.0:F1} GB）") +
                     L($" · 不同版本 {sum.VersionGroups:N0} 组 · 相似 {sum.SimilarGroups:N0} 组");
        if (stats is { } t)
            lines += L($"\npHash：{t.PhashReady:N0} / {t.Photos:N0} 张（无法比较 {t.PhashNotComparable:N0}，失败 {t.PhashFailed:N0}，待计算 {t.PhashPending:N0}）") +
                     L($" · 快速指纹 {t.Fingerprints:N0} 个 · 清晰度 {t.SharpnessScores:N0} 张 · 「不是重复」{t.IgnoredPairs:N0} 对");
        if (s.LastError is not null) lines += L($"\n最近一次错误：{s.LastError}");
        return lines;
    }
}
