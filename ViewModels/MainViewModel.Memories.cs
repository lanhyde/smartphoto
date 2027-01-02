using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Ocr;
using SmartPhoto.Core.Storage;
using SmartPhoto.Imaging;

namespace SmartPhoto.ViewModels;

/// <summary>回忆 / 精选：后台计算的调度（docs/design/memories.md 第 6 节）。页面在第 5 步。</summary>
public sealed partial class MainViewModel
{
    /// <summary>图库变了以后等这么久再算（连续改收藏、调日期时只算一次；反正还要等后台别的活做完）。</summary>
    private static readonly TimeSpan s_memoryDebounce = TimeSpan.FromMinutes(2);

    private MemoryAnalyzer Memories => _library.Memories;
    private SynchronizationContext? _memoryUiContext;
    private int _memoryRequestPending;

    /// <summary>配乐清单（Assets/music/tracks.json）；读不了时为空（按固定 3 秒一张）。</summary>
    private static readonly Lazy<IReadOnlyList<MusicTrack>> s_tracks = new(() =>
    {
        try { return MusicLibrary.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "music", "tracks.json"))); }
        catch (Exception ex) { App.LogCrash("读配乐清单", ex); return []; }
    }, isThreadSafe: true);

    public static IReadOnlyList<MusicTrack> MusicTracks => s_tracks.Value;

    /// <summary>算好的回忆（含「不再推荐」的），按开始时间倒序。</summary>
    public IReadOnlyList<StoredMemory> StoredMemories => Memories.Memories;

    /// <summary>后台计算的状态（回忆页的进度用）。</summary>
    public MemoryAnalysisStatus MemoryAnalysis => Memories.Status;

    /// <summary>回忆变了（UI 线程上触发）。</summary>
    public event EventHandler? MemoriesChanged;

    /// <summary>设置 › 诊断里「回忆」那一行。</summary>
    [ObservableProperty]
    public partial string MemoryStatus { get; set; } = "";

    /// <summary>启动时调一次。先出上次算好的；扫描、导入、补缩略图、重复分析、文字识别都闲下来以后再算。</summary>
    private void StartMemoryAnalysis()
    {
        var m = Memories;
        _memoryUiContext = SynchronizationContext.Current;
        // 投递到 UI 线程的回调里抛异常会直接结束进程（0xC000027B），所以兜住
        m.MemoriesChanged += (_, _) => _memoryUiContext?.Post(_ =>
        {
            try { MemoriesChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { App.LogCrash("回忆结果", ex); }
        }, null);
        m.IsPaused = () => AppPurpose.IsSimple || IsScanning || ImportBusy() || _vaultBusy || Thumbnails.GetStats().IsBackgroundRunning
                           || Duplicates?.Status.Phase is not (null or DuplicateAnalysisPhase.Idle)
                           || Ocr?.Status.Phase is not (null or OcrPhase.Idle);
        m.Tracks = () => s_tracks.Value;
        // 看视频挑掉误拍和太暗的（docs/design/clip-quality.md）：场景搜索的模型下载了、开着时认误拍，不然只认太暗的
        m.ClipFrames = _clipFrameReader;
        m.ClipModelAvailable = () => Scene is { Enabled: true } && Core.Scene.SceneModels.TryReadVersion(_library.SceneModelDirectory) is not null;
        m.CreateClipModel = () => SceneClipModel.Load(_library.SceneModelDirectory);
        m.DocumentScores = DocumentScores;
        m.Request();
    }

    private (int Version, float[][] Prompts)? _documentPrompts;   // 视觉查询也用（DocumentPromptsFor）

    /// <summary>
    /// 每张照片拍文件的概率（docs/design/year-review.md 第 10 节第 5 条）：场景搜索的模型下载了、开着时按照片的场景特征算，
    /// 不然为空（照旧只按认出的字数）。词的特征算一次记着，模型换了再算。在后台线程上调。
    /// </summary>
    private IReadOnlyDictionary<long, double> DocumentScores()
    {
        var dir = _library.SceneModelDirectory;
        if (Scene is not { Enabled: true } || Core.Scene.SceneModels.TryReadVersion(dir) is not { } version) return new Dictionary<long, double>();
        return DocumentPhotos.Score(_library.Database, version, DocumentPromptsFor(version));
    }

    private readonly MfClipFrameReader _clipFrameReader = new();

    /// <summary>放映、导出回忆时用：视频看过的结果（能用的时长、从第几秒开始剪）。读一下数据库，表很小。</summary>
    public ClipQualityMap LoadClipQuality()
    {
        try { return ClipQualityMap.Load(_library.Database); }
        catch (Exception ex) { App.LogCrash("读视频看过的结果", ex); return ClipQualityMap.Empty; }
    }

    /// <summary>图库变了（扫描完、时间线刷新）：过一会儿再算一轮。</summary>
    private void RequestMemoriesSoon()
    {
        if (Interlocked.Exchange(ref _memoryRequestPending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(s_memoryDebounce);
            Interlocked.Exchange(ref _memoryRequestPending, 0);
            Memories.Request();
        });
    }

    /// <summary>「不再推荐」/ 恢复。</summary>
    public Task SetMemoryHiddenAsync(string id, bool hidden) => Task.Run(() => Memories.SetHidden(id, hidden));

    /// <summary>放映里换了情绪（null = 回到默认）。</summary>
    public Task SetMemoryMoodAsync(string id, MusicMood? mood) => Task.Run(() => Memories.SetUserMood(id, mood));

    /// <summary>放映里「不要这张」。</summary>
    public Task RemoveMemoryPhotoAsync(string id, long photoId) => Task.Run(() => Memories.RemovePhoto(id, photoId));

    /// <summary>由缩略图状态的定时器调用（UI 线程，每 0.5 秒）。</summary>
    private void UpdateMemoryStatus()
    {
        var m = Memories;
        m.RequestIfDayChanged();
        var s = m.Status;
        string Progress(string what) => s.Total > 0 ? string.Create(Loc.Culture, $"{what} {s.Done:N0} / {s.Total:N0}") : what;
        var head = s.Phase switch
        {
            MemoryAnalysisPhase.Waiting when AppPurpose.IsSimple => L("已暂停（当前用途为「简单看图和调色」）"),
            MemoryAnalysisPhase.Waiting => Progress(L("等待其他后台任务完成")),
            MemoryAnalysisPhase.Finding => Progress(L("正在整理")),
            MemoryAnalysisPhase.Sharpness => Progress(L("补充计算清晰度")),
            MemoryAnalysisPhase.Clips => Progress(L("分析视频片段")),
            _ => L("空闲"),
        };
        var line = L($"回忆：{head} · {s.Count:N0} 个");
        if (s.LastError is not null) line += L($" · 最近一次错误：{s.LastError}");
        MemoryStatus = line;
    }
}
