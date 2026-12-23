using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Duplicates;

namespace SmartPhoto.ViewModels;

public enum DuplicateTab { All, Identical, Version, Similar }

/// <summary>重复项页面上的一张照片。勾上 = 合并时移走。</summary>
public sealed partial class DuplicateMemberItem : ObservableObject
{
    public DuplicateMemberItem(DuplicateGroupItem group, DuplicateCandidate photo, bool isChecked, string line1, string line2)
    {
        Group = group;
        Photo = photo;
        IsChecked = isChecked;
        Line1 = line1;
        Line2 = line2;
        _ready = true;   // 构造时设 IsChecked 不能触发重算：那时组的 Members 还没赋值
    }

    private readonly bool _ready;

    public DuplicateGroupItem Group { get; }
    public DuplicateCandidate Photo { get; }
    public string Line1 { get; }
    public string Line2 { get; }
    public string FullPath => Photo.FullPath;

    /// <summary>合并时移走。</summary>
    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    /// <summary>合并时保留的那张（第一张没勾的）。</summary>
    [ObservableProperty]
    public partial bool IsKeep { get; set; }

    partial void OnIsCheckedChanged(bool value)
    {
        if (_ready) Group.Recompute(userChange: true);
    }
}

/// <summary>重复项页面上的一组。成员按推荐顺序排，第一张没勾的就是合并时保留的那张。</summary>
public sealed partial class DuplicateGroupItem : ObservableObject
{
    public DuplicateGroupItem(DuplicateGroup group, Action onUserChange)
    {
        Group = group;
        _onUserChange = onUserChange;
        var kindName = group.Kind switch
        {
            DuplicateKind.Identical => L("完全相同"),
            DuplicateKind.Version => L("不同版本"),
            _ => L("相似"),
        };
        var when = group.Kind == DuplicateKind.Similar ? group.FirstTakenAt.ToString(L("yyyy年M月d日 HH:mm")) : group.FirstTakenAt.ToString(L("yyyy年M月d日"));
        Title = L($"{kindName} · {when} · {group.Members.Count} 张");

        // 相似组：清晰度排名（没算出来的不排）
        var sharpRank = group.Members.Where(m => m.Sharpness is not null)
            .OrderByDescending(m => m.Sharpness).Select((m, i) => (m.Id, Rank: i + 1)).ToDictionary(x => x.Id, x => x.Rank);
        var folders = group.Kind == DuplicateKind.Identical ? DistinctFolders(group.Members.Select(m => m.FullPath).ToList()) : null;
        Members = group.Members.Select((m, i) =>
        {
            var (l1, l2) = group.Kind switch
            {
                // 完全相同：能分开它们的是放在哪里。只显示这一组里各不相同的那段路径（完整路径在提示里）
                DuplicateKind.Identical => (folders![i], $"{Path.GetFileName(m.FullPath)} · {FormatSize(m.FileSize)}"),
                DuplicateKind.Version => ($"{m.Width}×{m.Height} · {m.Format.ToUpperInvariant()}", FormatSize(m.FileSize)),
                _ => (m.TakenAt.ToString("HH:mm:ss"), sharpRank.TryGetValue(m.Id, out var r) ? L($"清晰度第 {r}") : ""),
            };
            return new DuplicateMemberItem(this, m, group.DefaultCheckedIds.Contains(m.Id), l1, l2);
        }).ToList();
        Recompute(userChange: false);
    }

    private readonly Action _onUserChange;

    public DuplicateGroup Group { get; }
    public DuplicateKind Kind => Group.Kind;
    public string Title { get; }
    public IReadOnlyList<DuplicateMemberItem> Members { get; }

    /// <summary>有两张以上照片（不算视频）才能对比。</summary>
    public bool CanCompare => Members.Count(m => !m.Photo.IsVideo) >= 2;

    /// <summary>用来判断后台新算出的分组和页面上的是不是同一组（成员一样就算一样）。</summary>
    public string Signature => Signature_(Group);

    internal static string Signature_(DuplicateGroup g) => $"{g.Kind}:{string.Join(",", g.Members.Select(m => m.Id).Order())}";

    public DuplicateMemberItem? Keep => Members.FirstOrDefault(m => !m.IsChecked);
    public IReadOnlyList<DuplicateMemberItem> Checked => Members.Where(m => m.IsChecked).ToList();

    [ObservableProperty]
    public partial bool CanMerge { get; set; }

    [ObservableProperty]
    public partial string MergeText { get; set; } = L("合并");

    [ObservableProperty]
    public partial string Hint { get; set; } = "";

    internal void Recompute(bool userChange)
    {
        var keep = Keep;
        foreach (var m in Members) m.IsKeep = m == keep;
        int n = Members.Count(m => m.IsChecked);
        CanMerge = n > 0 && keep is not null;
        MergeText = n > 0 ? L($"合并（移除 {n} 张）") : L("合并");
        Hint = keep is null ? L("至少保留一张") : n == 0 ? L("请勾选要移除的照片") : "";
        if (userChange) _onUserChange();
    }

    /// <summary>
    /// 一组文件各自所在的文件夹，去掉大家共同的开头（「C:\Users\me\Pictures\」），留下不同的那段：
    /// 「…\SmartPhoto\2026\03」和「…\备份\2026\03」。卡片窄、末尾会被截掉，不同的部分要在前面。
    /// 都在同一个文件夹时显示那个文件夹的名字（文件名在第二行）。
    /// </summary>
    internal static IReadOnlyList<string> DistinctFolders(IReadOnlyList<string> fullPaths)
    {
        var sep = Path.DirectorySeparatorChar;
        var dirs = fullPaths.Select(p => (Path.GetDirectoryName(p) ?? "").Split(sep, StringSplitOptions.RemoveEmptyEntries)).ToList();
        int common = 0;
        while (dirs.All(d => d.Length > common) && dirs.All(d => string.Equals(d[common], dirs[0][common], StringComparison.OrdinalIgnoreCase)))
            common++;
        return dirs.Select(d =>
            d.Length == 0 ? ""
            : common >= d.Length ? d[^1]                                   // 同一个文件夹
            : common == 0 ? string.Join(sep, d)                            // 连盘符都不同
            : "…" + sep + string.Join(sep, d[common..])).ToList();         // 共同的开头换成「…」
    }

    internal static string FormatSize(long bytes) =>
        bytes >= 1 << 30 ? $"{bytes / (double)(1 << 30):F1} GB"
        : bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):F1} MB"
        : $"{Math.Max(1, bytes / 1024):N0} KB";
}

/// <summary>
/// 重复项页面（式样书 docs/design/duplicates.md 第 2 节）。分组来自后台分析的最近一次结果；
/// 合并 = 勾选的移到「最近删除」，收藏和相簿转给保留的那张；「完全相同」合并前逐字节比较。
/// </summary>
public sealed partial class DuplicatesViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private List<DuplicateGroupItem> _all = [];
    private bool _dirty;   // 用户改过勾选：后台出了新结果时不自动替换，只提示
    private CancellationTokenSource? _busyCts;

    public DuplicatesViewModel(MainViewModel main)
    {
        _main = main;
        main.DuplicateGroupsChanged += (_, _) => OnGroupsChanged();
    }

    /// <summary>当前标签页里的组。</summary>
    public ObservableCollection<DuplicateGroupItem> Items { get; } = [];

    [ObservableProperty]
    public partial DuplicateTab Tab { get; set; }

    partial void OnTabChanged(DuplicateTab value) => ApplyFilter();

    [ObservableProperty] public partial string AllText { get; set; } = L("全部");
    [ObservableProperty] public partial string IdenticalText { get; set; } = L("完全相同");
    [ObservableProperty] public partial string VersionText { get; set; } = L("不同版本");
    [ObservableProperty] public partial string SimilarText { get; set; } = L("相似");

    [ObservableProperty] public partial string Subtitle { get; set; } = "";
    [ObservableProperty] public partial string EmptyText { get; set; } = "";
    [ObservableProperty] public partial bool IsEmpty { get; set; }

    [ObservableProperty] public partial string MergeAllText { get; set; } = L("全部合并");
    [ObservableProperty] public partial bool CanMergeAll { get; set; }

    /// <summary>后台分析出了和页面上不一样的结果（用户改过勾选时不自动替换）。</summary>
    [ObservableProperty] public partial bool HasNewResults { get; set; }

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string BusyText { get; set; } = "";
    [ObservableProperty] public partial double BusyPercent { get; set; }

    /// <summary>最近一次合并（单组或全部）的撤销记录。</summary>
    public IReadOnlyList<MergeUndo> LastUndo { get; private set; } = [];

    /// <summary>最近一次「不是重复」：那一组、原来的位置、新记下的照片对（撤销时放回去、删掉这些对）。和合并只留最近的一个。</summary>
    private (DuplicateGroupItem Item, int Index, IReadOnlyList<(long A, long B)> Pairs)? _lastIgnore;

    /// <summary>操作结果：(消息, 能不能撤销)。</summary>
    public event EventHandler<(string Message, bool CanUndo)>? ResultReady;

    /// <summary>页面打开时调用：从后台分析的最近结果重新建列表。</summary>
    public void Load()
    {
        _dirty = false;
        HasNewResults = false;
        _all = _main.DuplicateGroups.Select(g => new DuplicateGroupItem(g, OnUserChange)).ToList();
        ApplyFilter();
    }

    private void OnUserChange()
    {
        _dirty = true;
        UpdateMergeAll();
    }

    private void OnGroupsChanged()
    {
        if (IsBusy) { HasNewResults = true; return; }
        var current = _all.Select(g => g.Signature).ToHashSet();
        var fresh = _main.DuplicateGroups.Select(DuplicateGroupItem.Signature_).ToHashSet();
        if (current.SetEquals(fresh)) { UpdateSubtitle(); return; }
        if (_dirty && _all.Count > 0) HasNewResults = true;
        else Load();
    }

    private void ApplyFilter()
    {
        Items.Clear();
        foreach (var g in _all.Where(g => Tab switch
        {
            DuplicateTab.Identical => g.Kind == DuplicateKind.Identical,
            DuplicateTab.Version => g.Kind == DuplicateKind.Version,
            DuplicateTab.Similar => g.Kind == DuplicateKind.Similar,
            _ => true,
        }))
            Items.Add(g);
        UpdateCounts();
    }

    private void UpdateCounts()
    {
        int i = _all.Count(g => g.Kind == DuplicateKind.Identical);
        int v = _all.Count(g => g.Kind == DuplicateKind.Version);
        int s = _all.Count(g => g.Kind == DuplicateKind.Similar);
        AllText = L($"全部 {_all.Count:N0}");
        IdenticalText = L($"完全相同 {i:N0}");
        VersionText = L($"不同版本 {v:N0}");
        SimilarText = L($"相似 {s:N0}");
        IsEmpty = Items.Count == 0;
        UpdateSubtitle();
        UpdateMergeAll();
    }

    private void UpdateSubtitle()
    {
        var status = _main.DuplicateAnalysis;
        bool analyzing = status is { Phase: not DuplicateAnalysisPhase.Idle };
        string? progress = status is { Phase: not DuplicateAnalysisPhase.Idle } st
            ? st.Phase switch
            {
                DuplicateAnalysisPhase.Waiting => L("将在扫描或缩略图生成完成后继续分析"),
                DuplicateAnalysisPhase.Hashing => L($"正在分析照片 {st.Done:N0} / {st.Total:N0}"),
                DuplicateAnalysisPhase.Fingerprinting => L($"正在比较文件 {st.Done:N0} / {st.Total:N0}"),
                DuplicateAnalysisPhase.Sharpness => L($"正在比较清晰度 {st.Done:N0} / {st.Total:N0}"),
                _ => L("正在分组"),
            }
            : null;
        var identical = _all.Where(g => g.Kind == DuplicateKind.Identical).ToList();
        var removable = identical.Sum(g => g.Group.RemovableBytes);
        // 没有「完全相同」时不写「可释放」（FormatSize 最少显示 1 KB，会写成「可释放 1 KB」）
        var summary = _all.Count == 0 ? ""
            : identical.Count == 0 ? L($"{_all.Count:N0} 组")
            : L($"{_all.Count:N0} 组 · 「完全相同」可释放 {DuplicateGroupItem.FormatSize(removable)}");
        Subtitle = progress is null ? summary : summary.Length == 0 ? progress : $"{summary} · {progress}";
        EmptyText = analyzing && _all.Count == 0 ? L("正在分析图库，找到的重复照片将显示在此处。")
                  : _all.Count == 0 ? L("未找到重复的照片。")
                  : L("此类别中无重复项。");
    }

    private void UpdateMergeAll()
    {
        var groups = _all.Where(g => g.Kind == DuplicateKind.Identical && g.CanMerge).ToList();
        long bytes = groups.Sum(g => g.Checked.Sum(m => m.Photo.FileSize));
        CanMergeAll = groups.Count > 0 && !IsBusy;
        MergeAllText = groups.Count > 0 ? L($"合并全部 {groups.Count:N0} 组 · 释放 {DuplicateGroupItem.FormatSize(bytes)}") : L("全部合并");
    }

    /// <summary>「合并全部」的确认文字：合并几组、移走几张。</summary>
    public (int Groups, int Photos) MergeAllCounts()
    {
        var groups = _all.Where(g => g.Kind == DuplicateKind.Identical && g.CanMerge).ToList();
        return (groups.Count, groups.Sum(g => g.Checked.Count));
    }

    public void CancelBusy() => _busyCts?.Cancel();

    /// <summary>合并一组。</summary>
    public async Task MergeAsync(DuplicateGroupItem item)
    {
        if (IsBusy || !item.CanMerge) return;
        using var cts = BeginBusy(L("正在合并…"));
        try
        {
            var (undo, skipped) = await MergeOneAsync(item, null, cts.Token);
            LastUndo = undo is null ? [] : [undo];
            _lastIgnore = null;
            if (undo is not null)
            {
                Remove(item);
                await _main.AfterDuplicatesChangedAsync();
            }
            if (undo is null)
                ResultReady?.Invoke(this, (skipped ?? L("未合并。"), false));
            else
                ResultReady?.Invoke(this, (L($"已合并 1 组，{undo.TrashedIds.Count:N0} 张已移至「最近删除」") + (skipped is null ? "" : L($"；{skipped}")), true));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ResultReady?.Invoke(this, (L($"合并失败：{ex.Message}"), false)); }
        finally { EndBusy(); }
    }

    /// <summary>「合并全部」：只合并「完全相同」里能合并的组（式样书第 9 节第 2 条）。可以取消，已经合并的保留。</summary>
    public async Task MergeAllAsync()
    {
        if (IsBusy) return;
        var groups = _all.Where(g => g.Kind == DuplicateKind.Identical && g.CanMerge).ToList();
        if (groups.Count == 0) return;
        using var cts = BeginBusy(L("正在逐字节确认…"));
        var undos = new List<MergeUndo>();
        int mismatched = 0;
        long totalBytes = groups.Sum(g => g.Checked.Sum(m => m.Photo.FileSize)), doneBytes = 0;
        try
        {
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                BusyText = L($"正在合并 {i + 1:N0} / {groups.Count:N0} 组（逐字节确认文件相同）");
                var (undo, skipped) = await MergeOneAsync(g, b => { doneBytes += b; BusyPercent = totalBytes == 0 ? 0 : 100.0 * doneBytes / totalBytes; }, cts.Token);
                if (undo is not null) { undos.Add(undo); Remove(g); }
                if (skipped is not null) mismatched++;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ResultReady?.Invoke(this, (L($"合并中断：{ex.Message}"), false)); }
        finally
        {
            LastUndo = undos;
            _lastIgnore = null;
            EndBusy();
        }
        if (undos.Count > 0) await _main.AfterDuplicatesChangedAsync();
        int photos = undos.Sum(u => u.TrashedIds.Count);
        var msg = L($"已合并 {undos.Count:N0} 组，{photos:N0} 张已移至「最近删除」");
        if (cts.IsCancellationRequested) msg += L("（已取消，其余项目未合并）");
        if (mismatched > 0) msg += L($"；{mismatched:N0} 组中的文件内容实际不同，未移除");
        ResultReady?.Invoke(this, (msg, undos.Count > 0));
    }

    /// <summary>
    /// 合并一组的实际工作：检查保留的文件还在；「完全相同」逐字节比较，不一样的不移走。
    /// 返回撤销记录（什么都没移走时为 null）和给用户看的跳过原因。
    /// </summary>
    private async Task<(MergeUndo? Undo, string? Skipped)> MergeOneAsync(DuplicateGroupItem item, Action<long>? progress, CancellationToken ct)
    {
        var keep = item.Keep ?? throw new InvalidOperationException(L("至少保留一张。"));
        var remove = item.Checked;
        if (!await Task.Run(() => File.Exists(keep.FullPath), ct))
            return (null, L($"未找到保留的照片（{Path.GetFileName(keep.FullPath)}），此组未合并"));

        var ids = new List<long>();
        int different = 0;
        foreach (var m in remove)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Kind == DuplicateKind.Identical && File.Exists(m.FullPath))
            {
                bool same;
                try { same = await ContentFingerprint.SameContentAsync(keep.FullPath, m.FullPath, ct); }
                catch (IOException) { same = false; }
                catch (UnauthorizedAccessException) { same = false; }
                progress?.Invoke(m.Photo.FileSize);
                if (!same) { different++; continue; }
            }
            ids.Add(m.Photo.Id);
        }
        string? skipped = different > 0 ? L($"{different:N0} 张与保留的照片内容实际不同，未移除") : null;
        if (ids.Count == 0) return (null, skipped);
        return (await _main.MergeDuplicatesAsync(keep.Photo.Id, ids), skipped);
    }

    /// <summary>「不是重复」：记下来，这一组从页面上拿掉（可以撤销）。</summary>
    public async Task IgnoreAsync(DuplicateGroupItem item)
    {
        if (IsBusy) return;
        int index = _all.IndexOf(item);
        Remove(item);
        var pairs = await _main.IgnoreDuplicatesAsync(item.Members.Select(m => m.Photo.Id).ToList());
        LastUndo = [];
        _lastIgnore = (item, index, pairs);
        ResultReady?.Invoke(this, (L("已标记为「不是重复」，此组将不再出现"), true));
    }

    /// <summary>撤销最近一次合并或「不是重复」。</summary>
    public async Task UndoAsync()
    {
        if (IsBusy) return;
        if (_lastIgnore is { } ignored)
        {
            _lastIgnore = null;
            await _main.UnignoreDuplicatesAsync(ignored.Pairs);
            if (!_all.Contains(ignored.Item)) _all.Insert(Math.Clamp(ignored.Index, 0, _all.Count), ignored.Item);
            ApplyFilter();
            ResultReady?.Invoke(this, (L("已撤销，此组已重新显示"), false));
            return;
        }
        var undo = LastUndo;
        if (undo.Count == 0 || IsBusy) return;
        LastUndo = [];
        int lost = await _main.UndoMergesAsync(undo);
        int restored = undo.Sum(u => u.TrashedIds.Count) - lost;
        ResultReady?.Invoke(this, (lost == 0 ? L($"已撤销，已恢复 {restored:N0} 张") : L($"已恢复 {restored:N0} 张；{lost:N0} 张已被永久删除，无法恢复"), false));
        _dirty = false;   // 撤销后分组会变回来：让新结果直接显示
    }

    private void Remove(DuplicateGroupItem item)
    {
        _all.Remove(item);
        Items.Remove(item);
        UpdateCounts();
    }

    private CancellationTokenSource BeginBusy(string text)
    {
        var cts = new CancellationTokenSource();
        _busyCts = cts;
        IsBusy = true;
        BusyText = text;
        BusyPercent = 0;
        UpdateMergeAll();
        return cts;
    }

    private void EndBusy()
    {
        _busyCts = null;
        IsBusy = false;
        UpdateMergeAll();
        if (HasNewResults && !_dirty) Load();
    }
}
