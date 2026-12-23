using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Lookup;

/// <summary>视觉查询的搜索标签（docs/design/visual-lookup.md 第 6 节）。</summary>
public static class LookupTags
{
    /// <summary>认的结果里要记下的标签：只记「很像」的（第 10 节第 6 条）。</summary>
    public static IReadOnlyList<LookupTag> FromResult(LookupResult r) =>
        r is { Tier: LookupTier.Strong, Best: { } best } ? [new LookupTag(best.Label.Id, best.Probability)] : [];

    /// <summary>后台认一张（只用存好的整张特征，不裁框）。</summary>
    public static IReadOnlyList<LookupTag> Analyze(LookupMatcher matcher, LookupPending p) =>
        FromResult(matcher.Match(p.Embedding, default, p.Location, p.Rejected));

    /// <summary>搜索词和名字表里的名字（任何语言、学名、别名）完全一样时，带这些标签的照片（把握高的在前）。</summary>
    public static IReadOnlyList<long> Search(LabelTable table, LibraryDatabase db, string query)
    {
        var labels = table.FindByName(query);
        return labels.Count == 0 ? [] : db.FindPhotosByLookupLabels(labels.Select(l => l.Id).ToList());
    }
}
