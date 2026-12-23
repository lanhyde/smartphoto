using SmartPhoto.Core;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.Tests;

/// <summary>搜索框接上照片里的文字（文字识别第 3 步）：和地名、路径取「或」，多个词取「且」。</summary>
public sealed class OcrSearchTests
{
    private static TimelinePhoto P(long id, string rel, int year = 2026) =>
        new(id, 0, rel, 100, 0, new DateTime(year, 5, 1).Ticks, 100, 100, 1);

    /// <summary>假的文字索引：照片 id → 它的文字。记下被问过哪些词。</summary>
    private sealed class FakeText(Dictionary<long, string> texts)
    {
        public readonly List<string> Asked = [];
        public IReadOnlySet<long> Search(string term)
        {
            Asked.Add(term);
            return texts.Where(kv => kv.Value.Contains(term, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToHashSet();
        }
    }

    private static readonly TimelinePhoto[] s_photos =
    [
        P(1, @"2026\IMG_0001.JPG"),
        P(2, @"Screenshots\Screenshot 1.png"),
        P(3, @"发票\scan.jpg", 2025),
        P(4, @"misc\a.jpg"),
    ];

    private static long[] Run(string query, FakeText text) =>
        PhotoSearch.Parse(query, placeNames: null, text.Search) is { } f ? s_photos.Where(f).Select(p => p.Id).ToArray() : [];

    [Fact]
    public void Text_IsOrWithPath()
    {
        var t = new FakeText(new() { [2] = "电费 合计 1,280 円", [4] = "WiFi 密码 abc123" });
        Assert.Equal([2], Run("电费", t));
        Assert.Equal([4], Run("wifi", t));          // 不分大小写（真索引里由 SearchOcr 处理）
        Assert.Equal([3], Run("发票", t));          // 只在路径里
        Assert.Equal([3], Run("发票 2025", t));     // 路径里的词 + 拍摄年份
    }

    [Fact]
    public void MultipleTerms_AreAnd()
    {
        var t = new FakeText(new() { [2] = "电费 合计", [4] = "电费 明细" });
        Assert.Equal([2, 4], Run("电费", t));
        Assert.Equal([2], Run("电费 合计", t));     // 两个词都要在
        Assert.Empty(Run("电费 2025", t));          // 2025 是拍摄年份：2 和 4 都是 2026 年拍的
    }

    [Fact]
    public void DatesAndKeywords_DoNotQueryText()
    {
        var t = new FakeText(new() { [1] = "2026 视频" });
        Run("2026", t);
        Run("视频", t);
        Run("2026年5月", t);
        Assert.Empty(t.Asked);
        Run("领收书", t);
        Assert.Equal(["领收书"], t.Asked);
    }

    [Fact]
    public void WithoutTextSearch_BehavesAsBefore()
    {
        var f = PhotoSearch.Parse("发票")!;
        Assert.Equal([3L], s_photos.Where(f).Select(p => p.Id));
    }
}
