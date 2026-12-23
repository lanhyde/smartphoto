using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;

namespace SmartPhoto.Tests;

/// <summary>配乐：挑曲子、按拍子排时间表（docs/design/memories.md 第 5 节）。</summary>
public sealed class MusicFitterTests
{
    private static MusicTrack Track(string id, MusicMood mood, double bpm, double duration = 200, double firstBeat = 0.5) => new()
    {
        Id = id, Title = id, Artist = "Kevin MacLeod", Mood = mood, File = id + ".mp3", Bpm = bpm, DurationSec = duration,
        FirstBeatSec = firstBeat, Source = "https://incompetech.com/", License = "CC BY 4.0",
        LicenseUrl = "https://creativecommons.org/licenses/by/4.0/", Credit = id + " Kevin MacLeod (incompetech.com)",
    };

    [Theory]
    [InlineData(96, 4)]     // 1 小节 2.5 秒
    [InlineData(129, 8)]    // 1 小节 1.86 秒太快：2 小节
    [InlineData(42, 2)]     // 1 小节 5.7 秒太慢：半小节
    [InlineData(60, 4)]     // 4 秒
    public void BeatsPerSlide_KeepsSlidesBetweenTwoAndFourAndAHalfSeconds(double bpm, int beats)
    {
        var t = Track("a", MusicMood.Warm, bpm);
        Assert.Equal(beats, MusicFitter.BeatsPerSlide(t));
        double sec = beats * 60 / bpm;
        Assert.InRange(sec, 2.0, 4.5);
    }

    [Fact]
    public void Fit_SlidesOnBeats_EndsOnPhraseBoundary_WithinNinetySeconds()
    {
        var t = Track("a", MusicMood.Cheerful, bpm: 96, duration: 205, firstBeat: 0.42);
        int max = MusicFitter.MaxPhotos(t);
        var tl = MusicFitter.Fit(t, photoCount: 100);
        Assert.Equal(max, tl.PhotoCount);                                // 多的不放（MaxPhotos 已经算上了乐句对齐）
        Assert.True(tl.EndSec <= 90 + 1e-9);
        Assert.True(tl.TitleSec >= 2);
        double beat = 60.0 / 96, phrase = 16 * beat;
        foreach (var s in tl.SlideStarts)
        {
            double beats = (s - t.FirstBeatSec) / beat;
            Assert.True(Math.Abs(beats - Math.Round(beats)) < 1e-6, $"{s} 不在拍子上");
        }
        double phrases = (tl.EndSec - t.FirstBeatSec) / phrase;
        Assert.True(Math.Abs(phrases - Math.Round(phrases)) < 1e-6, "结束不在乐句边界上");
        Assert.All(Enumerable.Range(0, tl.PhotoCount), i => Assert.True(tl.DurationOf(i) > 0));
    }

    [Fact]
    public void Fit_FewPhotos_ShortShowEndingAtNextPhrase()
    {
        var t = Track("a", MusicMood.Warm, bpm: 120, firstBeat: 0);
        var tl = MusicFitter.Fit(t, photoCount: 10);   // 1 小节正好 2 秒：每张 1 小节
        Assert.Equal(10, tl.PhotoCount);
        Assert.Equal(2, tl.SlideStarts[1] - tl.SlideStarts[0], 6);
        double photosEnd = tl.SlideStarts[^1] + 2;
        Assert.InRange(tl.EndSec, photosEnd, photosEnd + 8 + 1e-9);   // 下一个乐句（8 秒）以内
        Assert.Equal(0, tl.EndSec % 8, 6);
        Assert.Equal(2, tl.FadeOutSec);
    }

    [Fact]
    public void Fit_ShortTrack_NeverRunsPastTheMusic()
    {
        var t = Track("a", MusicMood.Epic, bpm: 129, duration: 97, firstBeat: 0.2);
        var tl = MusicFitter.Fit(t, photoCount: 40);
        Assert.True(tl.EndSec <= 97);
        Assert.True(tl.SlideStarts[^1] < tl.EndSec);
    }

    [Fact]
    public void Fit_NoBeatInfo_FixedThreeSeconds()
    {
        var tl = MusicFitter.Fit(null, photoCount: 12, musicLengthSec: 30);
        Assert.Equal(8, tl.PhotoCount);                                // (30 秒 - 标题 2 - 淡出 2) / 3 秒 = 8 张
        Assert.Equal(3, tl.DurationOf(0), 6);
        Assert.True(tl.EndSec <= 30);
        Assert.Empty(MusicFitter.Fit(null, 0).SlideStarts);
    }

    [Fact]
    public void Fit_UnreliableBeat_FallsBackToFixedSlides()
    {
        var rubato = Track("piano", MusicMood.Nostalgic, bpm: 79, duration: 189) with { BeatConfidence = 1.9 };
        Assert.False(MusicFitter.HasReliableBeat(rubato));
        var tl = MusicFitter.Fit(rubato, 20);
        Assert.Equal(20, tl.PhotoCount);
        Assert.Equal(3, tl.DurationOf(0), 6);                          // 固定 3 秒，不踩拍子
        Assert.Equal(29, MusicFitter.MaxPhotos(rubato));               // (90 − 标题 2) / 3，淡出叠在最后一张上
        Assert.True(MusicFitter.HasReliableBeat(rubato with { BeatConfidence = 4 }));
        Assert.True(MusicFitter.HasReliableBeat(rubato with { BeatConfidence = 0 }));   // 不知道：当作可信
    }

    [Fact]
    public void Choose_IsStablePerMemory_AndAvoidsNeighbour()
    {
        var tracks = new[] { Track("w1", MusicMood.Warm, 90), Track("w2", MusicMood.Warm, 90), Track("w3", MusicMood.Warm, 90), Track("c1", MusicMood.Calm, 70) };
        var a = MusicLibrary.Choose(tracks, MusicMood.Warm, "month:2018-11")!;
        Assert.Equal(a.Id, MusicLibrary.Choose(tracks, MusicMood.Warm, "month:2018-11")!.Id);
        Assert.NotEqual(a.Id, MusicLibrary.Choose(tracks, MusicMood.Warm, "month:2018-11", avoid: a.Id)!.Id);
        Assert.Equal("c1", MusicLibrary.Choose(tracks, MusicMood.Calm, "x", avoid: "c1")!.Id);   // 只有一首时照用
        Assert.Null(MusicLibrary.Choose(tracks, MusicMood.Epic, "x"));
    }

    [Fact]
    public void DefaultMood_ByKind()
    {
        static Memory M(MemoryKind k, int n) => new("id", k, DateTime.Today, DateTime.Today, "t", null, Enumerable.Range(0, n).Select(i => (long)i).ToList());
        var day = new DateTime(2019, 4, 5);
        Assert.Equal(MusicMood.Nostalgic, MusicLibrary.DefaultMood(M(MemoryKind.OnThisDay, 10), []));
        Assert.Equal(MusicMood.Warm, MusicLibrary.DefaultMood(M(MemoryKind.Month, 50), []));
        Assert.Equal(MusicMood.Cheerful, MusicLibrary.DefaultMood(M(MemoryKind.Trip, 40), []));
        Assert.Equal(MusicMood.Epic, MusicLibrary.DefaultMood(M(MemoryKind.Trip, 60), []));
        Assert.Equal(MusicMood.Calm, MusicLibrary.DefaultMood(M(MemoryKind.Event, 3), [day.AddHours(19), day.AddHours(20), day.AddHours(10)]));
        Assert.Equal(MusicMood.Cheerful, MusicLibrary.DefaultMood(M(MemoryKind.Event, 2), [day.AddHours(19), day.AddHours(10)]));
    }

    [Fact]
    public void Manifest_RoundTrips()
    {
        var tracks = new[] { Track("carefree", MusicMood.Warm, 96) };
        var json = MusicLibrary.Serialize(tracks);
        Assert.Contains("\"mood\": \"Warm\"", json);
        Assert.Equal(tracks[0], MusicLibrary.Parse(json).Single());
    }

    [Fact]
    public void Timeline_SlotAtAndNextEvent_DriveTheShowFromTheMusicClock()
    {
        var t = Track("a", MusicMood.Warm, bpm: 120, firstBeat: 0);   // 标题 2 秒，每张 2 秒
        var tl = MusicFitter.Fit(t, photoCount: 10);
        Assert.Equal(-1, tl.SlotAt(0));
        Assert.Equal(-1, tl.SlotAt(1.99));
        Assert.Equal(0, tl.SlotAt(2));
        Assert.Equal(3, tl.SlotAt(9.5));
        Assert.Equal(9, tl.SlotAt(500));
        Assert.Equal(2, tl.NextEventAfter(0));
        Assert.Equal(10, tl.NextEventAfter(9.5));
        Assert.Equal(tl.FadeStartSec, tl.NextEventAfter(tl.SlideStarts[^1]));
        Assert.Equal(tl.EndSec, tl.NextEventAfter(tl.FadeStartSec));
        Assert.Null(tl.NextEventAfter(tl.EndSec));
    }
}
