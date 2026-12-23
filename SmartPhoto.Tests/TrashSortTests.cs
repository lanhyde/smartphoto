using SmartPhoto.Core;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.Tests;

/// <summary>「最近删除」的排序：拍摄日期 / 删除日期 + 新的在前 / 旧的在前。只用内存里的照片，不碰照片库。</summary>
public sealed class TrashSortTests
{
    /// <summary>东京 UTC+9，不随本机时区变。</summary>
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.CreateCustomTimeZone("test+9", TimeSpan.FromHours(9), "test+9", "test+9");

    private static TimelinePhoto P(long id, DateTime taken, DateTime trashedUtc, bool video = false) => new(
        Id: id, FolderIndex: 0, RelativePath: $"IMG_{id}.JPG", FileSize: 1, MTimeTicks: 0,
        TakenAtTicks: taken.Ticks, Width: 4, Height: 3, Orientation: 1,
        MediaType: video ? MediaType.Video : MediaType.Photo,
        TrashedAtTicks: DateTime.SpecifyKind(trashedUtc, DateTimeKind.Utc).Ticks);

    /// <summary>和数据库一样按拍摄时间倒序。删除顺序和拍摄顺序故意不同。</summary>
    private static TimelineIndex Trash()
    {
        var photos = new List<TimelinePhoto>
        {
            P(4, new(2025, 8, 3, 10, 0, 0), new(2026, 11, 20, 1, 0, 0)),
            P(3, new(2025, 8, 3, 9, 0, 0), new(2026, 11, 2, 1, 0, 0)),
            P(2, new(2019, 1, 1, 12, 0, 0), new(2026, 11, 20, 1, 0, 0), video: true),
            P(1, new(2018, 5, 5, 12, 0, 0), new(2026, 11, 1, 20, 0, 0)),   // 东京已经是 11 月 2 日早上
        };
        return TimelineIndex.FromPhotos([new LibraryFolder(1, @"C:\lib", DateTime.MinValue, null)], photos);
    }

    private static string Ids(TimelineIndex t) => string.Join(",", t.Photos.Select(p => p.Id));

    [Fact]
    public void TakenDescending_IsTheDatabaseOrder_Unchanged()
    {
        var t = Trash();
        Assert.Same(t, t.Sort(TimelineDateKey.TakenAt, ascending: false));
        Assert.Equal("4,3,2,1", Ids(t));
        Assert.Equal(TimelineDateKey.TakenAt, t.DateKey);
        Assert.Equal(new DateTime(2025, 8, 3, 10, 0, 0), t.DateAt(0));
    }

    [Fact]
    public void TakenAscending_ReversesTakenOrder()
    {
        var t = Trash().Sort(TimelineDateKey.TakenAt, ascending: true);
        Assert.Equal("1,2,3,4", Ids(t));
        Assert.True(t.Ascending);
        Assert.Equal(new DateTime(2018, 5, 5, 12, 0, 0), t.DateAt(0));
    }

    [Fact]
    public void TrashedDescending_NewestDeletionFirst_TiesByTakenThenId()
    {
        var t = Trash().Sort(TimelineDateKey.TrashedAt, ascending: false, Tokyo);
        // 4 和 2 同一刻删除：拍摄时间新的（4）在前
        Assert.Equal("4,2,3,1", Ids(t));
        Assert.Equal(TimelineDateKey.TrashedAt, t.DateKey);
        // 分组日期是删除时间的本地墙上时间，不是拍摄时间
        Assert.Equal(new DateTime(2026, 11, 20, 10, 0, 0), t.DateAt(0));
        Assert.Equal(new DateTime(2026, 11, 2, 5, 0, 0), t.DateAt(3));
        // 照片本身的拍摄时间不变（大图信息里还是拍摄日期）
        Assert.Equal(new DateTime(2025, 8, 3, 10, 0, 0), t.Photos[0].TakenAt);
    }

    [Fact]
    public void TrashedAscending_OldestDeletionFirst()
    {
        var t = Trash().Sort(TimelineDateKey.TrashedAt, ascending: true, Tokyo);
        Assert.Equal("1,3,2,4", Ids(t));
    }

    [Fact]
    public void ByTrashedDate_GroupsAndHeadersUseDeletionDay()
    {
        var t = Trash().Sort(TimelineDateKey.TrashedAt, ascending: false, Tokyo);
        var model = TimelineModel.Build(t, TimelineGrouping.Day, 10);
        var headers = model.Rows.Where(r => r.Kind == TimelineRowKind.Header).ToList();
        // 11 月 20 日两张（一个视频）；11 月 2 日两张（1 号在东京也算 2 日）
        Assert.Equal(2, headers.Count);
        Assert.Equal(new DateTime(2026, 11, 20), headers[0].GroupDate.Date);
        Assert.Equal(2, headers[0].Count);
        Assert.Equal(1, headers[0].VideoCount);
        Assert.Equal(new DateTime(2026, 11, 2), headers[1].GroupDate.Date);
        Assert.Equal(2, headers[1].Count);
        Assert.Equal(2, headers[1].StartIndex);
    }

    [Fact]
    public void Ascending_GroupsStartFromOldest()
    {
        var t = Trash().Sort(TimelineDateKey.TakenAt, ascending: true);
        var years = TimelineModel.Build(t, TimelineGrouping.Year, 10).Rows
            .Where(r => r.Kind == TimelineRowKind.Header).Select(r => r.GroupDate.Year).ToList();
        Assert.Equal([2018, 2019, 2025], years);
    }

    [Fact]
    public void IndexOf_And_Filter_FollowTheNewOrder()
    {
        var t = Trash().Sort(TimelineDateKey.TrashedAt, ascending: true, Tokyo);
        for (int i = 0; i < t.Count; i++) Assert.Equal(i, t.IndexOf(t.Photos[i].Id));

        // 恢复一张之后（快照里少了它）顺序和分组日期不变
        var rest = t.Filter(p => p.Id != 3);
        Assert.Equal("1,2,4", Ids(rest));
        Assert.Equal(TimelineDateKey.TrashedAt, rest.DateKey);
        Assert.True(rest.Ascending);
        Assert.Equal(new DateTime(2026, 11, 2, 5, 0, 0), rest.DateAt(0));
    }

    [Fact]
    public void SortingBackToDefault_RestoresDatabaseOrder()
    {
        var t = Trash().Sort(TimelineDateKey.TrashedAt, ascending: true, Tokyo).Sort(TimelineDateKey.TakenAt, ascending: false);
        Assert.Equal("4,3,2,1", Ids(t));
        Assert.Equal(new DateTime(2019, 1, 1, 12, 0, 0), t.DateAt(2));
    }

    [Fact]
    public void Empty_SortsToEmpty()
    {
        var t = TimelineIndex.Empty.Sort(TimelineDateKey.TrashedAt, ascending: true);
        Assert.Equal(0, t.Count);
    }
}
