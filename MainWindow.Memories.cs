using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using SmartPhoto.Core.Storage;

namespace SmartPhoto;

/// <summary>
/// 精选回忆（docs/design/memories.md）：回忆页的入口、「看全部照片」（和地图点开一组照片一样：主区域换成这些照片的网格，
/// 标题上方「← 精选回忆」，侧边栏仍然选着「精选回忆」）、放映。
/// </summary>
public sealed partial class MainWindow
{
    private StoredMemory? _memoryShown;
    private HashSet<long> _memoryPhotoIds = [];

    private void InitializeMemories()
    {
        MemoriesPageView.Initialize(Vm);
        MemoriesPageView.PlayRequested += (_, m) => PlayMemory(m);
        MemoriesPageView.ShowAllRequested += (_, m) => ShowMemoryPhotos(m);
        Slideshow.MemoryMoodChanged += (_, e) => _ = Vm.SetMemoryMoodAsync(e.MemoryId, e.Mood);
        Slideshow.MemoryPhotoRemoved += (_, e) => _ = Vm.RemoveMemoryPhotoAsync(e.MemoryId, e.PhotoId);
        InitializeMemoryVideo();
    }

    /// <summary>
    /// 放映一个回忆（回忆模式：标题卡、自带配乐、按拍子换片）。曲子用后台挑好的；那首不在了按情绪重新挑。
    /// </summary>
    private void PlayMemory(StoredMemory m)
    {
        var (title, detail, index, track) = MemoryParts(m);
        var show = new Controls.Slideshow.MemoryShow(m.Id, title, detail, index, m.CoverId, track, m.Mood, ViewModels.MainViewModel.MusicTracks,
            Vm.LoadClipQuality(), m.Kind, YearDetailsOf(m));
        var bounds = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).OuterBounds;
        Slideshow.OpenMemory(show, bounds.Width, bounds.Height);
    }

    /// <summary>
    /// 放映和导出视频共用：标题卡的字（「 · 」前面——地名、那年今天——做大字，后面的日期做小字；年度回顾大字「2019年」、小字「年度回顾」）、
    /// 精选的照片和视频片段（按时间）、曲子（后台挑好的；那首不在了按情绪重新挑，年度回顾挑够长的）。
    /// </summary>
    private (string Title, string? Detail, Core.Timeline.TimelineIndex Photos, Core.Music.MusicTrack? Track) MemoryParts(StoredMemory m)
    {
        var ids = m.PhotoIds.ToHashSet();
        var index = Vm.Timeline.Filter(p => ids.Contains(p.Id));   // 有视频片段（docs/design/memory-clips.md）
        var tracks = ViewModels.MainViewModel.MusicTracks;
        var track = tracks.FirstOrDefault(t => t.Id == m.Track) ?? Core.Music.MusicLibrary.ChooseFor(m.Kind, tracks, m.Mood, m.Id);
        if (m.Kind == Core.Memories.MemoryKind.Year && YearDetailsOf(m) is { } year) return (L($"{year.Year}年"), L("年度回顾"), index, track);
        int dot = m.Title.IndexOf(" · ", System.StringComparison.Ordinal);
        var (title, detail) = dot < 0 ? (m.Title, (string?)null) : (m.Title[..dot], m.Title[(dot + 3)..]);
        return (title, detail, index, track);
    }

    /// <summary>年度回顾的字幕和结尾卡的数（别的回忆、读不了时为 null：没有字幕和结尾卡）。</summary>
    private static Core.Memories.YearDetails? YearDetailsOf(StoredMemory m) =>
        m.Kind == Core.Memories.MemoryKind.Year ? Core.Memories.YearDetails.FromJson(m.Details) : null;

    /// <summary>右键「看全部照片」：全部候选（升级前算的没有候选时只有精选的）。</summary>
    private void ShowMemoryPhotos(StoredMemory m)
    {
        _memoryShown = m;
        MemoryPicksToggle.IsChecked = false;
        MemoryPicksToggle.IsEnabled = m.CandidateIds.Count > m.PhotoIds.Count;
        _memoryPhotoIds = (m.CandidateIds.Count > 0 ? m.CandidateIds : m.PhotoIds).ToHashSet();
        ShowSection(Section.MemoryPhotos);
    }

    private void MemoryPicksToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_memoryShown is not { } m) return;
        bool picksOnly = MemoryPicksToggle.IsChecked == true;
        _memoryPhotoIds = (picksOnly || m.CandidateIds.Count == 0 ? m.PhotoIds : m.CandidateIds).ToHashSet();
        ShowSection(Section.MemoryPhotos);
    }

    /// <summary>看全部候选时标出精选的；只看精选（或者没有候选）时不标。</summary>
    private IReadOnlySet<long>? MemoryPicksToMark() =>
        _memoryShown is { } m && MemoryPicksToggle.IsChecked != true && m.CandidateIds.Count > m.PhotoIds.Count
            ? m.PhotoIds.ToHashSet() : null;

    /// <summary>「精选 29 张 · 共 126 张」（只数图库里还在的）。</summary>
    private string MemoryPhotosSubtitle()
    {
        if (_memoryShown is not { } m) return "";
        var timeline = Vm.Timeline;
        int picks = m.PhotoIds.Count(id => timeline.IndexOf(id) >= 0);
        int all = (m.CandidateIds.Count > 0 ? m.CandidateIds : m.PhotoIds).Count(id => timeline.IndexOf(id) >= 0);
        return all > picks ? L($"精选 {picks:N0} 张 · 共 {all:N0} 张") : L($"{picks:N0} 张");
    }
}
