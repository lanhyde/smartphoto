using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Video;

namespace SmartPhoto.Tests;

/// <summary>回忆里的视频片段（docs/design/memory-clips.md）：按位置排时间表、挑片段、合成放映单、开始时间、导出的片段层。</summary>
public sealed class MemoryClipsTests
{
    private static readonly DateTime s_day = new(2018, 11, 24, 9, 0, 0);

    private static MusicTrack Track(double bpm, double duration = 200, double firstBeat = 0.5) => new()
    {
        Id = "t", Title = "t", Artist = "a", Mood = MusicMood.Warm, File = "t.mp3", Bpm = bpm, DurationSec = duration,
        FirstBeatSec = firstBeat, Source = "", License = "", LicenseUrl = "", Credit = "",
    };

    private static ClipCandidate Video(long id, double hours, double sec, bool favorite = false) => new(id, s_day.AddHours(hours), sec, favorite);

    // ---------------- 回忆时间里的视频 ----------------

    [Fact]
    public void VideosIn_RealTimeInRange_NotForPeople()
    {
        var start = s_day;
        var end = s_day.AddHours(2);
        MemoryPhoto P(long id, double hours, bool video = true, bool real = true, bool screen = false) =>
            new(id, s_day.AddHours(hours), real, IsScreenshot: screen, IsVideo: video);
        var all = new[]
        {
            P(1, 1.5), P(2, 0), P(3, 2), P(4, 2.01), P(5, -0.01),      // 两头都算，外面的不算
            P(6, 1, video: false), P(7, 1, real: false), P(8, 1, screen: true), P(9, 0.5),
        };
        var ev = new Memory("event:x", MemoryKind.Event, start, end, "t", null, []);
        Assert.Equal([2L, 9, 1, 3], MemoryClips.VideosIn(ev, all).Select(p => p.Id));
        Assert.Empty(MemoryClips.VideosIn(ev with { Kind = MemoryKind.Person }, all));
        Assert.Empty(MemoryClips.VideosIn(ev with { Kind = MemoryKind.Pet }, all));
    }

    // ---------------- MusicFitter：按位置排 ----------------

    [Fact]
    public void Fit_ClipTakesTwoSlots_NextStartsTwoSlotsLater()
    {
        var t = Track(96);                     // 1 小节 2.5 秒，每张 1 小节
        double slot = MusicFitter.SlotSec(t);
        Assert.Equal(2.5, slot, 9);
        var tl = MusicFitter.Fit(t, new[] { 1, 2, 1, 1 });
        Assert.Equal(4, tl.PhotoCount);
        double title = tl.TitleSec;
        Assert.Equal(new[] { title, title + 2.5, title + 7.5, title + 10 }, tl.SlideStarts.ToArray());
        Assert.Equal(5.0, tl.DurationOf(1), 9);
    }

    [Fact]
    public void Fit_AllOnesIsSameAsPhotoCount()
    {
        var t = Track(96, duration: 205, firstBeat: 0.42);
        var a = MusicFitter.Fit(t, 20);
        var b = MusicFitter.Fit(t, Enumerable.Repeat(1, 20).ToArray());
        Assert.Equal(a.SlideStarts, b.SlideStarts);
        Assert.Equal(a.EndSec, b.EndSec);
        Assert.Equal(MusicFitter.MaxPhotos(t), MusicFitter.MaxSlots(t));
    }

    [Fact]
    public void Fit_TooManySlots_DropsTrailingItems_StillEndsOnPhraseWithinLimit()
    {
        var t = Track(96, duration: 205, firstBeat: 0.42);
        int max = MusicFitter.MaxSlots(t);
        var slots = Enumerable.Range(0, max).Select(i => i % 4 == 0 ? 2 : 1).ToArray();   // 比放得下的多
        var tl = MusicFitter.Fit(t, slots);
        Assert.True(tl.PhotoCount < max);
        Assert.True(slots.Take(tl.PhotoCount).Sum() <= max);
        Assert.True(tl.EndSec <= 90 + 1e-9);
        double phrase = 16 * 60.0 / 96;
        double k = (tl.EndSec - 0.42) / phrase;
        Assert.Equal(Math.Round(k), k, 6);
    }

    [Fact]
    public void Fit_OwnMusic_FixedSlots_ClipIsSixSeconds()
    {
        Assert.Equal(3.0, MusicFitter.SlotSec(null), 9);
        var tl = MusicFitter.Fit(null, new[] { 1, 2, 1 });
        Assert.Equal(new[] { 2.0, 5.0, 11.0 }, tl.SlideStarts.ToArray());
        Assert.Equal(14.0, tl.EndSec, 9);
        Assert.Equal(6.0, tl.DurationOf(1), 9);   // 第 10 节：自己的音乐每张 3 秒，片段 6 秒
    }

    [Fact]
    public void Fit_OwnMusic_LimitIsInSlots()
    {
        var tl = MusicFitter.Fit(null, Enumerable.Repeat(2, 40).ToArray());   // 每个都占 2 个位置
        Assert.Equal(14, tl.PhotoCount);        // 29 个位置 → 14 段
        Assert.Equal(2.0 + 28 * 3.0, tl.EndSec, 9);
    }

    // ---------------- 占几个位置 ----------------

    [Theory]
    [InlineData(60, 3.0, 2)]
    [InlineData(6.45, 3.0, 2)]      // 正好 2 个位置 + 淡出
    [InlineData(6.4, 3.0, 1)]
    [InlineData(3.45, 3.0, 1)]
    [InlineData(3.4, 3.0, 0)]       // 不够 1 个位置：不用
    [InlineData(1.0, 2.5, 0)]
    public void SlotsFor_TwoIfLongEnough_OneIfShorter_NoneIfTooShort(double sec, double slot, int expected) =>
        Assert.Equal(expected, MemoryClips.SlotsFor(sec, slot));

    [Theory]
    [InlineData(29, 7)]
    [InlineData(12, 3)]
    [InlineData(3, 0)]
    public void SlotBudget_IsAQuarter(int total, int budget) => Assert.Equal(budget, MemoryClips.SlotBudget(total));

    // ---------------- 挑片段 ----------------

    [Fact]
    public void Pick_NinetySecondShow_ThreeClipsSpreadOverTime()
    {
        // 早中晚各有几段视频，29 个位置（90 秒、每张 3 秒）→ 预算 7 个位置 → 3 段，每段 2 个位置
        var videos = new[]
        {
            Video(1, 0.0, 20), Video(2, 0.2, 30), Video(3, 0.4, 40),
            Video(4, 4.0, 25), Video(5, 4.1, 15),
            Video(6, 8.0, 12), Video(7, 8.5, 50),
        };
        var picked = MemoryClips.Pick(videos, 3.0, 29);
        Assert.Equal(3, picked.Count);
        Assert.All(picked, c => { Assert.True(c.IsClip); Assert.Equal(2, c.Slots); });
        var ids = picked.Select(c => c.Id).ToList();
        Assert.Contains(ids, id => id <= 3);
        Assert.Contains(ids, id => id is 4 or 5);
        Assert.Contains(ids, id => id >= 6);
        Assert.Equal(ids.Order(), ids);           // 按时间排
    }

    [Fact]
    public void Pick_AtMostFourClips_AndAQuarterOfSlots()
    {
        var videos = Enumerable.Range(0, 20).Select(i => Video(i, i, 30)).ToArray();
        var picked = MemoryClips.Pick(videos, 2.5, 60);
        Assert.Equal(4, picked.Count);
        Assert.True(picked.Sum(c => c.Slots) <= 15);
        foreach (int total in new[] { 4, 9, 13, 21, 29, 36 })
        {
            var p = MemoryClips.Pick(videos, 2.5, total);
            Assert.True(p.Sum(c => c.Slots) <= MemoryClips.SlotBudget(total), $"{total} 个位置");
            Assert.True(p.Count <= MemoryClips.MaxClips);
        }
    }

    [Fact]
    public void Pick_OddBudget_LastClipTakesOneSlot_ShortestFirst()
    {
        // 预算 5（20 个位置）→ 2 段（2 + 2 = 4 ≤ 5）；预算 1 → 1 段只占 1 个位置
        var videos = new[] { Video(1, 0, 30), Video(2, 5, 8) };
        var p = MemoryClips.Pick(videos, 3.0, 20);
        Assert.Equal(new[] { 2, 2 }, p.Select(c => c.Slots).ToArray());
        var one = MemoryClips.Pick(videos, 3.0, 4);
        Assert.Single(one);
        Assert.Equal(1, one[0].Slots);
    }

    [Fact]
    public void Pick_SkipsTooShort_PrefersFullLengthAndFavorites()
    {
        var videos = new[] { Video(1, 0, 2), Video(2, 0.1, 4), Video(3, 0.2, 20), Video(4, 0.3, 20, favorite: true) };
        // 预算 3 → 1 段：同一个时间段里挑收藏的那段（够 2 个位置）
        var p = MemoryClips.Pick(videos, 3.0, 12);
        Assert.Equal(4, Assert.Single(p).Id);
        // 只有太短的：不挑
        Assert.Empty(MemoryClips.Pick([Video(1, 0, 2)], 3.0, 29));
        // 位置太少（不到 4 个）：不挑
        Assert.Empty(MemoryClips.Pick([Video(1, 0, 30)], 3.0, 3));
        // 没有视频
        Assert.Empty(MemoryClips.Pick([], 3.0, 29));
    }

    [Fact]
    public void Pick_OnePerBurst()
    {
        // 同一处的夕阳：7 秒、4 秒、4.5 秒，隔 107 秒、36 秒（3 分钟以内）→ 只挑一段，挑最长的（4 秒的只够 1 个位置）
        ClipCandidate At(long id, double minutes, double sec, bool favorite = false) => new(id, s_day.AddMinutes(minutes), sec, favorite);
        var sunset = new[] { At(1, 0, 6.67), At(2, 1.78, 4.02), At(3, 2.38, 4.45) };
        Assert.Equal(1, Assert.Single(MemoryClips.Pick(sunset, 2.0, 43)).Id);
        // 一样够 2 个位置时收藏的优先，再按长短
        var fav = new[] { At(1, 0, 20), At(2, 1, 30), At(3, 2, 25, favorite: true) };
        Assert.Equal(3, Assert.Single(MemoryClips.Pick(fav, 3.0, 43)).Id);
        Assert.Equal(2, Assert.Single(MemoryClips.Pick(fav.Take(2).ToArray(), 3.0, 43)).Id);
        // 从一组的第一段算 3 分钟，不是相邻两段：每隔 2 分钟一段、一共 10 段 → 每两段一组、5 组（不是整晚一组），最多 4 段按时间铺开
        var evening = Enumerable.Range(0, 10).Select(i => At(i, 2 * i, 20)).ToArray();
        var p = MemoryClips.Pick(evening, 3.0, 43);
        Assert.Equal(4, p.Count);
        Assert.Equal(new long[] { 0, 2, 4, 6 }, p.Select(c => c.Id).ToArray());
        // 隔 3 分钟以上的不算一组
        Assert.Equal(2, MemoryClips.Pick([At(1, 0, 20), At(2, 3.5, 20)], 3.0, 43).Count);
    }

    [Fact]
    public void Pick_FewVideos_TakesAll_AndIsDeterministic()
    {
        var videos = new[] { Video(9, 2, 10), Video(3, 1, 10) };
        var a = MemoryClips.Pick(videos, 2.5, 29);
        Assert.Equal(new long[] { 3, 9 }, a.Select(c => c.Id).ToArray());
        Assert.Equal(a, MemoryClips.Pick(videos.Reverse().ToArray(), 2.5, 29));
    }

    // ---------------- 合成放映单 ----------------

    [Fact]
    public void Merge_OrdersByTime_AndClipsFollowPhotoCount()
    {
        var photos = Enumerable.Range(0, 9).Select(i => ((long)(100 + i), s_day.AddHours(i))).ToList();
        var clips = new List<(ShowItem, DateTime, double)>
        {
            (new ShowItem(1, true, 2), s_day.AddHours(2.5), 30),
            (new ShowItem(2, true, 2), s_day.AddHours(6.5), 20),
        };
        // 9 张照片 → 片段最多 3 个位置：短的那段改成 1 个位置
        var show = MemoryClips.Merge(photos, clips);
        Assert.Equal(11, show.Count);
        Assert.Equal(new ShowItem(1, true, 2), show[3]);
        Assert.Equal(new ShowItem(2, true, 1), show[8]);
        Assert.Equal(3, show.Where(i => i.IsClip).Sum(i => i.Slots));

        // 照片太少：片段去掉
        var few = MemoryClips.Merge(photos.Take(2).ToList(), clips);
        Assert.DoesNotContain(few, i => i.IsClip);
        Assert.Equal(2, few.Count);
    }

    [Fact]
    public void Build_RecomputesSlots_DropsTooShort()
    {
        var durations = new Dictionary<long, double> { [5] = 30, [6] = 5, [7] = 2 };
        var show = MemoryClips.Build([1, 5, 2, 6, 7, 3], id => durations.TryGetValue(id, out var d) ? d : null, slotSec: 3.0);
        Assert.Equal(new[]
        {
            new ShowItem(1), new ShowItem(5, true, 2), new ShowItem(2), new ShowItem(6, true, 1), new ShowItem(3),
        }, show.ToArray());
        // 位置变长（慢的曲子）：4.9 秒的那段不够 4.5 + 0.45 秒了
        var slow = MemoryClips.Build([6], id => 4.9, slotSec: 4.5);
        Assert.Empty(slow);
    }

    // ---------------- 开始时间 ----------------

    [Theory]
    [InlineData(60, 6.45, 20)]          // 1/3 处
    [InlineData(10, 6.45, 3.05)]        // 放不下：往前挪，结尾前 0.5 秒放完
    [InlineData(7.45, 6.45, 0.5)]       // 正好：从 0.5 秒开始
    [InlineData(6.6, 6.45, 0.15)]       // 不够让开头：从 0.15 秒开始，放到结尾
    [InlineData(5, 6.45, 0)]            // 比片段短（不会挑到，保险）：从头
    public void StartSec_OneThird_ShiftedForShortVideos(double video, double clip, double expected) =>
        Assert.Equal(expected, MemoryClips.StartSec(video, clip), 9);

    // ---------------- 导出的片段层 ----------------

    [Fact]
    public void Frames_ClipLayer_NoKenBurns_ClipTimeRunsThroughFadeOut()
    {
        // 标题 2 秒；照片 2–5，片段 5–11（2 个位置），照片 11–14，14 结束
        var tl = new ShowTimeline(2.0, [2.0, 5.0, 11.0], 14.0, 2.0);
        var f = new ShowFrames(tl, clips: [false, true, false]);
        Assert.True(f.IsClip(1));
        Assert.False(f.IsClip(0));
        Assert.False(f.IsClip(-1));

        var during = f.AtTime(8.0);
        var clip = Assert.Single(during.Layers);
        Assert.Equal(1, clip.Slide);
        Assert.True(clip.IsClip);
        Assert.Equal(3.0, clip.ClipSec!.Value, 9);
        Assert.Equal((1.0, 0.0, 0.0), (clip.Scale, clip.OffsetX, clip.OffsetY));

        // 片段淡入时下面是照片（推拉）
        var fadeIn = f.AtTime(5.2);
        Assert.Equal(2, fadeIn.Layers.Count);
        Assert.False(fadeIn.Layers[0].IsClip);
        Assert.Equal(0.2, fadeIn.Layers[1].ClipSec!.Value, 9);

        // 片段淡出时还在接着放
        var fadeOut = f.AtTime(11.3);
        Assert.Equal(2, fadeOut.Layers.Count);
        Assert.Equal(6.3, fadeOut.Layers[0].ClipSec!.Value, 9);
        Assert.False(fadeOut.Layers[1].IsClip);
    }

    [Fact]
    public void Frames_ClipAtEnd_FreezesWhenShowEnds()
    {
        var tl = new ShowTimeline(2.0, [2.0, 5.0], 11.0, 2.0);
        var f = new ShowFrames(tl, clips: [false, true]);
        Assert.Equal(6.0, Assert.Single(f.AtTime(11.0).Layers).ClipSec!.Value, 9);
        Assert.Equal(6.0, Assert.Single(f.AtTime(11.7).Layers).ClipSec!.Value, 9);
        Assert.True(f.AtTime(11.7).Black > 0);
    }

    [Fact]
    public void Frames_WithoutClips_Unchanged()
    {
        var tl = new ShowTimeline(2.0, [2.0, 5.0, 8.0], 11.0, 2.0);
        var a = new ShowFrames(tl);
        var b = new ShowFrames(tl, clips: [false, false, false]);
        for (int i = 0; i < a.FrameCount; i += 7)
            Assert.Equal(a.At(i).Layers, b.At(i).Layers);
        Assert.All(Enumerable.Range(0, a.FrameCount).SelectMany(i => a.At(i).Layers), l => Assert.Null(l.ClipSec));
    }
}
