using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Memories;

/// <summary>回忆页上的一个分区：标题和里面的回忆（新的在前）。<see cref="Year"/> 不为 null 时是「事件」下面按年分的小标题。</summary>
public sealed record MemorySection(string Title, IReadOnlyList<StoredMemory> Memories, int? Year = null);

/// <summary>
/// 回忆页怎么排（docs/design/memories.md 第 2 节）：最上面「为你推荐」，下面按类分区。
/// 「不再推荐」的不出现在这里（页面最下面单独列）。
/// </summary>
public static class MemoryShelf
{
    public const int RecommendMin = 3;
    public const int RecommendMax = 6;

    /// <summary>
    /// 「为你推荐」：12 月、1 月里最近一年的年度回顾（12 月是今年的，1 月是去年的，docs/design/year-review.md 第 5 节）→ 那年今天（最多 2 个，年份近的先）→ 最近 30 天的事件（最多 2 个）→ 一趟旅行 → 一个人物 / 宠物回忆 →
    /// 不够 <see cref="RecommendMin"/> 个时从其余的里补（不补月度回顾、年度回顾和人物回忆：人物回忆每天最多一个）。旅行和补的按日期随机挑：同一天打开看到的一样，每天换一批；藏掉一个，别的不跟着换。
    /// 回忆太少（不到 <see cref="RecommendMin"/> + 2 个）时不出推荐，免得和下面的分区一模一样。
    /// </summary>
    public static IReadOnlyList<StoredMemory> Recommend(IReadOnlyList<StoredMemory> memories, DateTime today)
    {
        var visible = memories.Where(m => !m.Hidden).ToList();
        if (visible.Count < RecommendMin + 2) return [];
        string day = today.ToString("yyyy-MM-dd");
        var picked = new List<StoredMemory>();
        void Add(IEnumerable<StoredMemory> items, int max)
        {
            foreach (var m in items.Where(m => !picked.Contains(m)).Take(max))
                if (picked.Count < RecommendMax) picked.Add(m);
        }

        if (today.Month is 12 or 1)
        {
            int year = today.Month == 12 ? today.Year : today.Year - 1;
            Add(visible.Where(m => m.Id == YearReview.Id(year)), 1);
        }
        Add(visible.Where(m => m.Kind == MemoryKind.OnThisDay).OrderByDescending(m => m.Start), 2);
        Add(visible.Where(m => m.Kind == MemoryKind.Event && m.End >= today.Date.AddDays(-30)).OrderByDescending(m => m.Start), 2);
        Add(Shuffle(visible.Where(m => m.Kind == MemoryKind.Trip), day), 1);
        Add(Shuffle(visible.Where(m => PersonMemoryFinder.IsPersonKind(m.Kind)), day), 1);
        if (picked.Count < RecommendMin + 1)
            Add(Shuffle(visible.Where(m => m.Kind is not (MemoryKind.Month or MemoryKind.Year) && !PersonMemoryFinder.IsPersonKind(m.Kind)), day), RecommendMin + 1 - picked.Count);
        return picked;
    }

    /// <summary>分区：年度回顾（新的年份在前）/ 那年今天 / 旅行 / 人物与宠物（人在前，同类里照片多的在前）/ 事件（按年一个小标题）/ 月度回顾；空的分区不出。</summary>
    public static IReadOnlyList<MemorySection> Sections(IReadOnlyList<StoredMemory> memories)
    {
        var visible = memories.Where(m => !m.Hidden).OrderByDescending(m => m.Start).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
        var result = new List<MemorySection>();
        void Section(string title, MemoryKind kind)
        {
            var items = visible.Where(m => m.Kind == kind).ToList();
            if (items.Count > 0) result.Add(new MemorySection(title, items));
        }
        Section(L("年度回顾"), MemoryKind.Year);
        Section(L("那年今天"), MemoryKind.OnThisDay);
        Section(L("旅行"), MemoryKind.Trip);
        var people = visible.Where(m => PersonMemoryFinder.IsPersonKind(m.Kind))
            .OrderBy(m => m.Kind == MemoryKind.Pet).ThenByDescending(m => m.Candidates).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
        if (people.Count > 0) result.Add(new MemorySection(L("人物与宠物"), people));
        foreach (var year in visible.Where(m => m.Kind == MemoryKind.Event).GroupBy(m => m.Start.Year).OrderByDescending(g => g.Key))
            result.Add(new MemorySection(L("事件"), year.ToList(), year.Key));
        Section(L("月度回顾"), MemoryKind.Month);
        return result;
    }

    /// <summary>卡片上的两行：标题里「 · 」前面的（地名、「那年今天」）做大字，后面的（日期）和张数做小字。</summary>
    public static (string Main, string Detail) CardText(StoredMemory m)
    {
        int count = m.PhotoIds.Count;
        int dot = m.Title.IndexOf(" · ", StringComparison.Ordinal);
        return dot < 0
            ? (m.Title, L($"{count:N0} 张"))
            : (m.Title[..dot], L($"{m.Title[(dot + 3)..]} · {count:N0} 张"));
    }

    /// <summary>
    /// 按「日期 + 回忆 id」的哈希排：每个回忆的位置只看自己，藏掉一个、新算出一个，别的推荐不跟着全换。
    /// </summary>
    private static IEnumerable<StoredMemory> Shuffle(IEnumerable<StoredMemory> items, string day) =>
        items.OrderBy(m => Hash(day + "|" + m.Id)).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();

    /// <summary>FNV-1a：string.GetHashCode 每次运行都不一样，这里要固定。</summary>
    private static uint Hash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) { h ^= c; h *= 16777619; }
        return h;
    }
}
