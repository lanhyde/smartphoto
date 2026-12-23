using System.Text;
using SmartPhoto.Core;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>年度回顾（docs/design/year-review.md）：哪些年有、章节、名额、字幕、结尾卡、长放映、去掉拍文件的。</summary>
public sealed class YearReviewTests
{
    private static long s_id;

    private static MemoryPhoto P(DateTime t, bool real = true, bool video = false, bool shot = false) =>
        new(Interlocked.Increment(ref s_id), t, real, IsScreenshot: shot, IsVideo: video);

    /// <summary>一年里 <paramref name="months"/> 个月，每月 <paramref name="perMonth"/> 张（每天中午、隔一小时一张）。</summary>
    private static List<MemoryPhoto> Year(int year, int[] months, int perMonth) =>
        [.. months.SelectMany(m => Enumerable.Range(0, perMonth).Select(i => P(new DateTime(year, m, 1 + i % 28, 9 + i / 28 % 10, i / 280, 0))))];

    private static Memory Trip(string id, string? place, IEnumerable<MemoryPhoto> ps)
    {
        var list = ps.OrderBy(p => p.TakenAt).ToList();
        return new Memory(id, MemoryKind.Trip, list[0].TakenAt, list[^1].TakenAt, id, place, [.. list.Select(p => p.Id)]);
    }

    private static Memory Event(string id, string? place, IEnumerable<MemoryPhoto> ps)
    {
        var list = ps.OrderBy(p => p.TakenAt).ToList();
        return new Memory(id, MemoryKind.Event, list[0].TakenAt, list[^1].TakenAt, id, place, [.. list.Select(p => p.Id)]);
    }

    // ---------------- 哪些年有 ----------------

    [Fact]
    public void Years_NeedEnoughPhotosAndMonths()
    {
        var today = new DateTime(2026, 6, 1);
        var photos = new List<MemoryPhoto>();
        photos.AddRange(Year(2018, [1, 5, 9], 34));          // 102 张、3 个月：有
        photos.AddRange(Year(2019, [1, 5, 9], 33));          // 99 张：没有
        photos.AddRange(Year(2020, [3, 4], 60));             // 120 张、2 个月：没有
        photos.AddRange(Year(2021, [1, 5, 9], 30));          // 90 张 + 下面的
        photos.AddRange(Enumerable.Range(0, 20).Select(i => P(new DateTime(2021, 2, 1).AddHours(i), real: false)));    // 时间不可靠的不算
        photos.AddRange(Enumerable.Range(0, 20).Select(i => P(new DateTime(2021, 2, 2).AddHours(i), video: true)));
        photos.AddRange(Enumerable.Range(0, 20).Select(i => P(new DateTime(2021, 2, 3).AddHours(i), shot: true)));
        Assert.Equal([2018], YearReview.Years(photos, today));
    }

    [Fact]
    public void Years_ThisYearOnlyFromDecember_FutureNever()
    {
        var photos = Year(2026, [1, 5, 9], 40).Concat(Year(2025, [2, 3, 4], 40)).Concat(Year(2027, [1, 2, 3], 40)).ToList();
        Assert.Equal([2025], YearReview.Years(photos, new DateTime(2026, 11, 30)));
        Assert.Equal([2026, 2025], YearReview.Years(photos, new DateTime(2026, 12, 1)));
        Assert.Equal([2026, 2025], YearReview.Years(photos, new DateTime(2027, 1, 15)));   // 1 月：去年的照样有
    }

    [Fact]
    public void Years_DocumentsDoNotCount()
    {
        var photos = Year(2018, [1, 5, 9], 34);
        var docs = photos.Take(5).Select(p => p.Id).ToHashSet();
        Assert.Empty(YearReview.Years(photos, new DateTime(2026, 1, 1), docs.Contains));
    }

    // ---------------- 章节 ----------------

    [Fact]
    public void Chapters_TripsEventsAndMonths_WithCaptions()
    {
        var march = Year(2019, [3], 40);
        var trip = Year(2019, [4], 30).Select(p => p with { TakenAt = p.TakenAt.AddDays(-0) }).ToList();
        var apr = trip.Take(20).ToList();                    // 4 月前 20 张是旅行
        var aprRest = trip.Skip(20).ToList();                // 剩下 10 张是 4 月的日常
        var ev1 = Enumerable.Range(0, 15).Select(i => P(new DateTime(2019, 5, 3, 10, 0, 0).AddMinutes(i))).ToList();
        var ev2 = Enumerable.Range(0, 15).Select(i => P(new DateTime(2019, 5, 20, 10, 0, 0).AddMinutes(i))).ToList();
        var ev3 = Enumerable.Range(0, 15).Select(i => P(new DateTime(2019, 6, 9, 10, 0, 0).AddMinutes(i))).ToList();
        var all = march.Concat(trip).Concat(ev1).Concat(ev2).Concat(ev3).ToList();
        var memories = new[] { Trip("t", "成都", apr), Event("e1", "港区", ev1), Event("e2", null, ev2), Event("e3", null, ev3) };

        var ch = YearReview.Chapters(2019, all, memories);
        Assert.Equal(
            [(YearChapterKind.Daily, "3月", 40), (YearChapterKind.Trip, "4月 · 成都之旅", 20), (YearChapterKind.Daily, "4月", 10),
             (YearChapterKind.Event, "5月 · 港区", 15), (YearChapterKind.Event, null, 15), (YearChapterKind.Event, "6月9日", 15)],
            ch.Select(c => (c.Kind, c.Caption, c.PhotoIds.Count)).ToList());
        // 5 月 20 日只写日期：和 5 月的上一章合用一行；6 月 9 日是 6 月第一章，单出
        Assert.All(ch, c => Assert.Equal(c.PhotoIds.OrderBy(id => all.First(p => p.Id == id).TakenAt), c.PhotoIds));
    }

    [Fact]
    public void Chapters_SmallOnesMergeIntoTheMonth()
    {
        var daily = Year(2019, [7], 20);
        var small = Enumerable.Range(0, 3).Select(i => P(new DateTime(2019, 7, 30, 20, 0, 0).AddMinutes(i))).ToList();
        var tinyAug = Enumerable.Range(0, 4).Select(i => P(new DateTime(2019, 8, 2, 12, 0, 0).AddHours(i))).ToList();
        var ch = YearReview.Chapters(2019, daily.Concat(small).Concat(tinyAug), [Event("small", "某地", small)]);
        var only = Assert.Single(ch);                         // 3 张的事件并到 7 月；8 月只有 4 张，并到 7 月
        Assert.Equal(YearChapterKind.Daily, only.Kind);
        Assert.Equal(27, only.PhotoIds.Count);
    }

    [Fact]
    public void Chapters_TripAcrossNewYearIsSplit()
    {
        var dec = Enumerable.Range(0, 10).Select(i => P(new DateTime(2019, 12, 30, 10, 0, 0).AddHours(i))).ToList();
        var jan = Enumerable.Range(0, 10).Select(i => P(new DateTime(2020, 1, 1, 10, 0, 0).AddHours(i))).ToList();
        var trip = Trip("t", "札幌", dec.Concat(jan));
        Assert.Equal("12月 · 札幌之旅", Assert.Single(YearReview.Chapters(2019, dec.Concat(jan), [trip])).Caption);
        Assert.Equal("1月 · 札幌之旅", Assert.Single(YearReview.Chapters(2020, dec.Concat(jan), [trip])).Caption);
    }

    [Fact]
    public void Chapters_SkipDocumentsVideosAndOtherYears()
    {
        var ps = Year(2019, [3], 20);
        var docs = ps.Take(4).Select(p => p.Id).ToHashSet();
        var extra = new[] { P(new DateTime(2019, 3, 5), video: true), P(new DateTime(2018, 3, 5)) };
        var ch = Assert.Single(YearReview.Chapters(2019, ps.Concat(extra), [], docs.Contains));
        Assert.Equal(16, ch.PhotoIds.Count);
    }

    // ---------------- 名额 ----------------

    [Fact]
    public void Allocate_SqrtWeightsAndMinimums_SumExactly()
    {
        // 旅行 400 张（√400 × 1.5 = 30）、事件 100 张（10）、日常 100 张（6）、日常 4 张（1.2）
        var spec = new List<(double, int, int)>
        {
            (YearReview.Weight(YearChapterKind.Trip, 400), YearReview.MinSlots(YearChapterKind.Trip, 400), 400),
            (YearReview.Weight(YearChapterKind.Event, 100), 1, 100),
            (YearReview.Weight(YearChapterKind.Daily, 100), 1, 100),
            (YearReview.Weight(YearChapterKind.Daily, 4), 1, 4),
        };
        var q = YearReview.Allocate(spec, 60);
        Assert.Equal(60, q.Sum());
        Assert.Equal([38, 13, 8, 1], q);                      // 60 × 30/47.2 = 38.1 …
        Assert.Equal(604, YearReview.Allocate(spec, 1000).Sum());      // 位置比照片多：全给
    }

    [Fact]
    public void Allocate_CapsAndTooManyChapters()
    {
        var q = YearReview.Allocate([(10, 1, 2), (1, 1, 50)], 20);
        Assert.Equal([2, 18], q);                             // 第一章只有 2 张
        var many = Enumerable.Range(0, 10).Select(i => ((double)(10 - i), 1, 10)).ToList();
        var few = YearReview.Allocate(many, 4);               // 10 章、4 个位置：权重大的 4 章各 1 张
        Assert.Equal([1, 1, 1, 1, 0, 0, 0, 0, 0, 0], few);
        Assert.Equal(3, YearReview.MinSlots(YearChapterKind.Trip, 50));
        Assert.Equal(2, YearReview.MinSlots(YearChapterKind.Trip, 2));
    }

    [Fact]
    public void Pick_ShortChaptersGiveTheirSlotsAway()
    {
        var chapters = new[]
        {
            new YearChapter(YearChapterKind.Event, new DateTime(2019, 1, 1), new DateTime(2019, 1, 1), "a", [.. Enumerable.Range(1, 100).Select(i => (long)i)]),
            new YearChapter(YearChapterKind.Event, new DateTime(2019, 2, 1), new DateTime(2019, 2, 1), "b", [.. Enumerable.Range(101, 100).Select(i => (long)i)]),
        };
        // 第二章是连拍：最多只挑得出 3 张
        var picks = YearReview.Pick(chapters, 40, (i, quota) => [.. chapters[i].PhotoIds.Take(i == 1 ? Math.Min(3, quota) : quota)]);
        Assert.Equal(37, picks[0].Count);
        Assert.Equal(3, picks[1].Count);
    }

    // ---------------- 字幕、结尾卡 ----------------

    [Fact]
    public void CaptionsFor_FirstShownPhotoOfEachChapter()
    {
        var caps = new[] { new YearCaption(new DateTime(2019, 1, 1), "1月"), new YearCaption(new DateTime(2019, 4, 2), "4月 · 成都之旅"),
            new YearCaption(new DateTime(2019, 5, 1), "5月") };
        var shown = new[] { new DateTime(2019, 1, 3), new DateTime(2019, 2, 3), new DateTime(2019, 4, 5), new DateTime(2019, 4, 6), new DateTime(2019, 6, 1) };
        // 5 月那章的照片都没放：「5月」放在 6 月 1 日那张上（在下一行开始之前的第一张）
        Assert.Equal(new string?[] { "1月", null, "4月 · 成都之旅", null, "5月" }, YearReview.CaptionsFor(shown, caps));
        Assert.Equal(new string?[] { null, null }, YearReview.CaptionsFor([new DateTime(2018, 1, 1), new DateTime(2018, 2, 1)], caps));
    }

    [Fact]
    public void EndCard_OmitsZeros_DetailsRoundTrip()
    {
        var d = new YearDetails(2019, 3552, 1, 10, [new YearCaption(new DateTime(2019, 4, 2, 10, 0, 0), "4月 · 成都之旅")]);
        Assert.Equal("2019年 · 3,552 张照片 · 1 次旅行 · 10 个事件", YearReview.EndCard(d));
        Assert.Equal("2015年 · 117 张照片", YearReview.EndCard(d with { Year = 2015, Photos = 117, Trips = 0, Events = 0 }));
        var back = YearDetails.FromJson(d.ToJson())!;
        Assert.Equal(d.Photos, back.Photos);
        Assert.Equal(d.Captions, back.Captions);
        Assert.Null(YearDetails.FromJson(""));
        Assert.Null(YearDetails.FromJson("{broken"));
    }

    // ---------------- 放映、配乐 ----------------

    private static MusicTrack Track(string id, double bpm, double duration, MusicMood mood = MusicMood.Warm) => new()
    {
        Id = id, Title = id, Artist = "a", Mood = mood, File = id + ".m4a", Bpm = bpm, DurationSec = duration, FirstBeatSec = 0.5,
        Source = "s", License = "CC BY 4.0", LicenseUrl = "u", Credit = id,
    };

    [Fact]
    public void Fit_YearReview_WholeTrackWithEndCard()
    {
        var t = Track("long", 120, 200);                      // 1 小节 2 秒，一张 1 小节
        var o = MusicFitter.YearReview;
        int slots = MusicFitter.MaxSlots(t, o);
        Assert.InRange(slots, 80, 100);                       // 比 90 秒的 40 来张多得多
        var tl = MusicFitter.Fit(t, slots, o);
        Assert.Equal(slots, tl.PhotoCount);
        Assert.NotNull(tl.EndCardSec);
        Assert.True(tl.EndSec - tl.EndCardSec >= YearReview.EndCardSec - 1e-6);
        Assert.True(tl.EndSec <= 200 + 1e-6);
        Assert.Equal(0, (tl.EndSec - 0.5) / 8 % 1, 6);        // 在乐句（4 小节 = 8 秒）边界结束
        Assert.Equal(tl.EndCardSec!.Value - tl.SlideStarts[^1], tl.DurationOf(slots - 1), 6);
        Assert.Contains(tl.EndCardSec.Value, Enumerable.Range(0, 400).Select(i => tl.NextEventAfter(i * 0.5) ?? -1));
        Assert.Null(MusicFitter.Fit(t, 10).EndCardSec);       // 别的回忆没有结尾卡

        var fixedTl = MusicFitter.Fit(null, 20, o);           // 不知道节拍：照片放完停 3 秒
        Assert.Equal(fixedTl.SlideStarts[^1] + 3, fixedTl.EndCardSec!.Value, 6);
        Assert.Equal(fixedTl.EndCardSec.Value + 3, fixedTl.EndSec, 6);
        Assert.Equal(68, MusicFitter.Fit(null, int.MaxValue, o).PhotoCount);   // 210 秒：(210 − 标题 2 − 结尾卡 3) ÷ 3 = 68.3
    }

    [Fact]
    public void ChooseFor_YearReview_SkipsShortTracks()
    {
        var tracks = new[] { Track("a-short", 40, 150), Track("b-long", 120, 200), Track("c-calm", 120, 200, MusicMood.Calm) };
        Assert.Equal(50, YearReview.MinTrackSlots);
        Assert.True(MusicFitter.MaxSlots(tracks[0], MusicFitter.YearReview) < 50);   // 很慢的曲子：一张停一小节 6 秒
        for (int y = 2015; y < 2030; y++)
            Assert.Equal("b-long", MusicLibrary.ChooseFor(MemoryKind.Year, tracks, MusicMood.Warm, YearReview.Id(y))!.Id);
        // 这个情绪里没有够长的：照常挑
        Assert.Equal("a-short", MusicLibrary.ChooseFor(MemoryKind.Year, [tracks[0]], MusicMood.Warm, "year:2019")!.Id);
        Assert.Equal(MusicMood.Warm, MusicLibrary.DefaultMood(new Memory("year:2019", MemoryKind.Year, default, default, "", null, []), []));
    }

    // ---------------- 拍文件的照片 ----------------

    [Fact]
    public void DocumentScore_DropsDocumentsFromCuration()
    {
        var day = new DateTime(2019, 3, 1, 10, 0, 0);
        var input = Enumerable.Range(0, 20).Select(i => new CuratePhoto(i, day.AddMinutes(10 * i), Width: 4000, Height: 3000,
            DocumentScore: i < 5 ? 0.95 : i < 8 ? 0.79 : 0)).ToList();
        var c = MemoryCurator.Curate(input, null, new MemoryCurator.Options { TargetCount = 20 });
        Assert.Equal(5, c.Documents);
        Assert.DoesNotContain(c.PhotoIds, id => id < 5);
        Assert.Contains(6L, c.PhotoIds);                     // 0.79 不算
    }

    [Fact]
    public void DocumentProbability_SoftmaxOverPromptGroups()
    {
        int n = DocumentPhotos.AllPrompts.Count;
        int docs = DocumentPhotos.DocumentPrompts.Count;
        // 二维的假特征：文件的词都指向 x，普通的词都指向 y
        var prompts = Enumerable.Range(0, n).Select(i => i < docs ? new float[] { 1, 0 } : new float[] { 0, 1 }).ToList();
        Assert.True(DocumentPhotos.Probability([1, 0], prompts) > 0.99);
        Assert.True(DocumentPhotos.Probability([0, 1], prompts) < 0.01);
        double even = DocumentPhotos.Probability([1, 1], prompts);
        Assert.Equal((double)docs / n, even, 6);             // 一样像时按词的个数
    }

    // ---------------- 回忆页 ----------------

    private static StoredMemory Stored(string id, MemoryKind kind, DateTime start) =>
        new(id, kind, start, start, id, null, null, [1, 2, 3], 3, MusicMood.Warm, null, "", DateTime.UtcNow);

    [Fact]
    public void Shelf_YearSectionFirst_RecommendedInDecemberAndJanuary()
    {
        var list = new List<StoredMemory>
        {
            Stored("year:2025", MemoryKind.Year, new DateTime(2025, 1, 2)),
            Stored("year:2026", MemoryKind.Year, new DateTime(2026, 1, 5)),
            Stored("e1", MemoryKind.Event, new DateTime(2024, 5, 1)),
            Stored("e2", MemoryKind.Event, new DateTime(2023, 5, 1)),
            Stored("t1", MemoryKind.Trip, new DateTime(2022, 5, 1)),
            Stored("e3", MemoryKind.Event, new DateTime(2021, 5, 1)),
        };
        var sections = MemoryShelf.Sections(list);
        Assert.Equal("年度回顾", sections[0].Title);
        Assert.Equal(["year:2026", "year:2025"], sections[0].Memories.Select(m => m.Id));
        Assert.Equal("year:2026", MemoryShelf.Recommend(list, new DateTime(2026, 12, 3))[0].Id);
        Assert.Equal("year:2025", MemoryShelf.Recommend(list, new DateTime(2026, 1, 20))[0].Id);
        var june = MemoryShelf.Recommend(list, new DateTime(2026, 6, 1));
        Assert.DoesNotContain(june, m => m.Kind == MemoryKind.Year);
        Assert.Equal(("2026年回顾", "3 张"), MemoryShelf.CardText(Stored("year:2026", MemoryKind.Year, default) with { Title = MemoryTitles.Year(2026) }));
    }
}

/// <summary>年度回顾在后台分析里（真的数据库）。</summary>
public sealed class YearReviewAnalyzerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    public YearReviewAnalyzerTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    private List<long> Add(IEnumerable<DateTime> times, string prefix)
    {
        var before = _db.GetDuplicateCandidates().Select(c => c.Id).ToHashSet();
        var records = new List<PhotoFileRecord>();
        int i = 0;
        foreach (var t in times)
        {
            var name = $"{prefix}_{i++:D4}.jpg";
            var bytes = Encoding.UTF8.GetBytes(name + new string('x', i));
            _dir.Write(@"lib\" + name, bytes);
            records.Add(new PhotoFileRecord(_folder, name, bytes.Length, s_mtime, "jpg",
                new PhotoMetadata { TakenAt = t, TakenAtSource = TakenAtSource.ExifOriginal, Width = 4000, Height = 3000 }, 1));
        }
        _db.UpsertPhotos(records);
        return [.. _db.GetDuplicateCandidates().Where(c => !before.Contains(c.Id)).OrderBy(c => c.TakenAt).Select(c => c.Id)];
    }

    [Fact]
    public async Task Analyzer_MakesYearReview_WithDetails_AndDropsDocuments()
    {
        // 2019 年：3 月、6 月、9 月各一天 40 张（3 个事件），隔 20 分钟一张
        var ids = new List<long>();
        foreach (int m in new[] { 3, 6, 9 })
            ids.AddRange(Add(Enumerable.Range(0, 40).Select(i => new DateTime(2019, m, 10, 8, 0, 0).AddMinutes(20 * i)), $"m{m}"));
        var docs = ids.Take(3).ToHashSet();
        await using var a = new MemoryAnalyzer(_db, null, () => null)
        {
            Today = () => new DateTime(2026, 12, 8),
            DocumentScores = () => docs.ToDictionary(id => id, _ => 0.9),
        };
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(a.Status.LastError);
        var y = Assert.Single(a.Memories, m => m.Kind == MemoryKind.Year);
        Assert.Equal("year:2019", y.Id);
        Assert.Equal("2019年回顾", y.Title);
        Assert.Equal(117, y.Candidates);                      // 120 − 3 张拍文件的
        Assert.DoesNotContain(y.PhotoIds, docs.Contains);
        Assert.InRange(y.PhotoIds.Count, 30, 70);             // 不知道节拍：每张 3 秒，最长 3.5 分钟
        Assert.Equal(y.PhotoIds.Order(), y.PhotoIds.OrderBy(id => ids.IndexOf(id)).Order());
        var d = YearDetails.FromJson(y.Details)!;
        Assert.Equal(117, d.Photos);
        Assert.Equal(3, d.Events);
        Assert.Equal(["3月10日", "6月10日", "9月10日"], d.Captions.Select(c => c.Text));
        // 三章都有照片
        foreach (int m in new[] { 3, 6, 9 })
            Assert.Contains(y.PhotoIds, id => ids.IndexOf(id) / 40 == m / 3 - 1);
        // 事件本身的回忆里拍文件的也不挑
        foreach (var e in a.Memories.Where(m => m.Kind == MemoryKind.Event)) Assert.DoesNotContain(e.PhotoIds, docs.Contains);

        // 存进数据库再读出来，details 还在
        var back = _db.GetMemories().Single(m => m.Id == "year:2019");
        Assert.Equal(y.Details, back.Details);
        // 再算一遍：输入没变，不重新精选
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(y.ComputedAtUtc, a.Memories.Single(m => m.Id == "year:2019").ComputedAtUtc);
    }

    [Fact]
    public async Task Analyzer_NoYearReviewBeforeDecemberForThisYear()
    {
        foreach (int m in new[] { 3, 6, 9 })
            Add(Enumerable.Range(0, 40).Select(i => new DateTime(2026, m, 10, 8, 0, 0).AddMinutes(20 * i)), $"m{m}");
        await using var a = new MemoryAnalyzer(_db, null, () => null) { Today = () => new DateTime(2026, 11, 30) };
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.DoesNotContain(a.Memories, m => m.Kind == MemoryKind.Year);
    }
}

/// <summary>年度回顾导出 / 放映的每一帧：章节字幕的淡入淡出、结尾卡（docs/design/year-review.md 第 4 节）。</summary>
public sealed class YearReviewFramesTests
{
    // 标题卡 2 秒，三张各 3 秒，结尾卡从 11 秒到 14 秒
    private static readonly ShowTimeline s_tl = new(2, [2.0, 5.0, 8.0], 14, 2) { EndCardSec = 11 };

    [Fact]
    public void Caption_FadesInThenOutAfterHold()
    {
        var f = new SmartPhoto.Core.Video.ShowFrames(s_tl, captions: [true, false, true]);
        Assert.Equal(-1, f.AtTime(1).CaptionSlide);
        Assert.Equal(0, f.AtTime(2.6).CaptionSlide);
        Assert.Equal(1, f.AtTime(2.6).CaptionOpacity, 6);   // 淡入完了
        Assert.Equal(1, f.AtTime(3.9).CaptionOpacity, 6);   // 出现 2 秒后才开始淡出
        Assert.InRange(f.AtTime(4.25).CaptionOpacity, 0.01, 0.99);
        Assert.Equal(0, f.AtTime(5.2).CaptionOpacity, 6);   // 第 2 张没有字幕，第 1 张的淡完了
        Assert.Equal(2, f.AtTime(8.6).CaptionSlide);
    }

    [Fact]
    public void Caption_NoneWithoutFlags()
    {
        var f = new SmartPhoto.Core.Video.ShowFrames(s_tl);
        Assert.Equal(-1, f.AtTime(2.6).CaptionSlide);
        Assert.Equal(0, f.AtTime(2.6).EndCardOpacity == 0 ? 0 : 1);
    }

    [Fact]
    public void EndCard_FadesInAtCardAndLastPhotoKeepsMoving()
    {
        var f = new SmartPhoto.Core.Video.ShowFrames(s_tl);
        Assert.Equal(0, f.AtTime(10.9).EndCardOpacity, 6);
        Assert.Equal(1, f.AtTime(11.6).EndCardOpacity, 6);
        Assert.Equal(1, f.AtTime(13.9).EndCardOpacity, 6);
        Assert.Equal(15, f.TotalSec, 6);
        // 最后一张的推拉按放到结尾卡算（3 秒 + 2 × 淡入），结尾卡上还在动一点，到 EndSec 停住
        double s1 = f.AtTime(11.5).Layers[^1].Scale, s2 = f.AtTime(12.0).Layers[^1].Scale;
        Assert.Equal(s2, f.AtTime(13.5).Layers[^1].Scale, 9);
        Assert.NotEqual(s1, f.AtTime(10.5).Layers[^1].Scale);
    }

    [Fact]
    public void EndCard_HidesCaption()
    {
        var tl = new ShowTimeline(2, [2.0, 5.0, 10.0], 14, 2) { EndCardSec = 11 };
        var f = new SmartPhoto.Core.Video.ShowFrames(tl, captions: [false, false, true]);
        Assert.Equal(1, f.AtTime(10.8).CaptionOpacity, 6);
        Assert.Equal(0, f.AtTime(11.6).CaptionOpacity, 6);
    }
}
