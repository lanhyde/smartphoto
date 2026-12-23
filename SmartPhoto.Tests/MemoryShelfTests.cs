using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Tests;

/// <summary>回忆页的排法（docs/design/memories.md 第 2 节）：为你推荐、分区、卡片文字。</summary>
public sealed class MemoryShelfTests
{
    private static readonly DateTime s_today = new(2026, 12, 2);

    private static StoredMemory M(string id, MemoryKind kind, DateTime start, string title = "t", int photos = 20, bool hidden = false) =>
        new(id, kind, start, start.AddHours(3), title, null, 1, Enumerable.Range(1, photos).Select(i => (long)i).ToList(),
            photos * 3, MusicMood.Warm, "carefree", "h", DateTime.UtcNow, Hidden: hidden);

    private static List<StoredMemory> Library() =>
    [
        M("onthisday:2018-12-02", MemoryKind.OnThisDay, new(2018, 12, 2)),
        M("onthisday:2016-12-01", MemoryKind.OnThisDay, new(2016, 12, 1)),
        M("onthisday:2015-12-03", MemoryKind.OnThisDay, new(2015, 12, 3)),
        M("event:2026-11-20", MemoryKind.Event, new(2026, 11, 20, 10, 0, 0)),
        M("event:2026-10-01", MemoryKind.Event, new(2026, 10, 1, 10, 0, 0)),     // 两个月前：不算「最近」
        M("event:2019-05-04", MemoryKind.Event, new(2019, 5, 4, 14, 0, 0)),
        M("event:2019-03-09", MemoryKind.Event, new(2019, 3, 9, 12, 0, 0)),
        M("trip:2019-04-05", MemoryKind.Trip, new(2019, 4, 5)),
        M("trip:2018-11-03", MemoryKind.Trip, new(2018, 11, 3)),
        M("month:2019-04", MemoryKind.Month, new(2019, 4, 1)),
        M("event:2018-06-16", MemoryKind.Event, new(2018, 6, 16), hidden: true),
    ];

    [Fact]
    public void Recommend_OnThisDayThenRecentEventThenATrip_SameAllDay()
    {
        var rec = MemoryShelf.Recommend(Library(), s_today);
        Assert.InRange(rec.Count, MemoryShelf.RecommendMin, MemoryShelf.RecommendMax);
        Assert.Equal("onthisday:2018-12-02", rec[0].Id);              // 那年今天，年份近的先，最多 2 个
        Assert.Equal("onthisday:2016-12-01", rec[1].Id);
        Assert.Equal("event:2026-11-20", rec[2].Id);                  // 最近 30 天的事件
        Assert.Equal(MemoryKind.Trip, rec[3].Kind);
        Assert.Equal(4, rec.Count);
        Assert.DoesNotContain(rec, m => m.Hidden);
        Assert.Equal(rec.Select(m => m.Id), MemoryShelf.Recommend(Library(), s_today.AddHours(20)).Select(m => m.Id));   // 同一天一样

        // 换一天：旅行可能换一个，但规则一样
        var trips = Enumerable.Range(0, 30).Select(d => MemoryShelf.Recommend(Library(), s_today.AddDays(d))
            .FirstOrDefault(m => m.Kind == MemoryKind.Trip)?.Id).ToHashSet();
        Assert.Equal(2, trips.Count);

        // 藏掉一个推荐的：别的推荐还在（不会整批换掉）
        var lib = Library();
        lib[lib.FindIndex(m => m.Id == "event:2026-11-20")] = lib.Single(m => m.Id == "event:2026-11-20") with { Hidden = true };
        var after = MemoryShelf.Recommend(lib, s_today);
        Assert.DoesNotContain(after, m => m.Id == "event:2026-11-20");
        Assert.All(rec.Where(m => m.Id != "event:2026-11-20"), m => Assert.Contains(after, a => a.Id == m.Id));
    }

    [Fact]
    public void Recommend_NothingSpecial_FillsFromTheRest_NotMonths()
    {
        var lib = Library().Where(m => m.Kind is not (MemoryKind.OnThisDay or MemoryKind.Trip) && m.Id != "event:2026-11-20").ToList();
        lib.Add(M("month:2019-03", MemoryKind.Month, new(2019, 3, 1)));
        lib.Add(M("month:2018-11", MemoryKind.Month, new(2018, 11, 1)));
        var rec = MemoryShelf.Recommend(lib, s_today);
        Assert.Equal(3, rec.Count);                                   // 至少 3 个（可见的只有 3 个事件 + 3 个月）
        Assert.All(rec, m => Assert.Equal(MemoryKind.Event, m.Kind));
        Assert.Empty(MemoryShelf.Recommend(lib.Take(4).ToList(), s_today));   // 太少：不出推荐
    }

    [Fact]
    public void Sections_ByKind_EventsByYear_NewestFirst_NoHidden()
    {
        var sections = MemoryShelf.Sections(Library());
        Assert.Equal(["那年今天", "旅行", "事件", "事件", "月度回顾"], sections.Select(s => s.Title));   // 2018 年只有藏起来的：没有这一年
        Assert.Equal([2026, 2019], sections.Where(s => s.Year is not null).Select(s => s.Year!.Value));
        Assert.Equal(["event:2019-05-04", "event:2019-03-09"], sections.Single(s => s.Year == 2019).Memories.Select(m => m.Id));
        Assert.Equal(["onthisday:2018-12-02", "onthisday:2016-12-01", "onthisday:2015-12-03"], sections[0].Memories.Select(m => m.Id));
        Assert.DoesNotContain(sections.SelectMany(s => s.Memories), m => m.Hidden);
    }

    [Fact]
    public void CardText_SplitsPlaceAndDate()
    {
        Assert.Equal(("鎌ケ谷", "2026年5月16日 · 11 张"), MemoryShelf.CardText(M("a", MemoryKind.Event, s_today, "鎌ケ谷 · 2026年5月16日", 11)));
        Assert.Equal(("2018年11月", "1,234 张"), MemoryShelf.CardText(M("b", MemoryKind.Month, s_today, "2018年11月", 1234)));
        Assert.Equal(("那年今天", "2018年12月2日 · 19 张"), MemoryShelf.CardText(M("c", MemoryKind.OnThisDay, s_today, "那年今天 · 2018年12月2日", 19)));
    }
}
