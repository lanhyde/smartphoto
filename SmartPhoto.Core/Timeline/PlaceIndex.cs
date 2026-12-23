using SmartPhoto.Core.Geo;

namespace SmartPhoto.Core.Timeline;

/// <summary>
/// 按地名搜索（docs/design/place-names.md）：只看时间线里出现过的地点，每个地点比它自己和各级上级的各种写法
/// （简繁、日文、假名、英文；归一以后比，<see cref="PlaceSearch.Fold"/>）。
///   · 搜索词包含在某个写法里就算匹配（「东京」匹配「东京都」）。
///   · 搜索词只有一个字时，只有和某个写法完全一样才算（不然搜「日」会把在日本拍的全部算进来）；
///     显示名里包含这个字的照旧算（和以前一样）。
///   · 和某个写法完全一样时，这个词就是地名（<see cref="Match"/> 的 Exact），只按地名找、不按内容找。
/// 地名表不是 <see cref="IPlaceAliases"/>（测试、旧数据）时只比显示名。建好以后只读。
/// </summary>
public sealed class PlaceIndex
{
    private readonly IReadOnlyList<string> _names;
    private readonly IPlaceAliases? _aliases;
    private readonly int[] _used;

    /// <param name="names">地名表（<see cref="TimelineIndex.PlaceNames"/>）。</param>
    /// <param name="used">时间线里出现过的地点下标；null 时看全部（测试用的小地名表）。</param>
    public PlaceIndex(IReadOnlyList<string> names, IEnumerable<int>? used = null)
    {
        _names = names;
        _aliases = names as IPlaceAliases;
        _used = used is null ? [.. Enumerable.Range(0, names.Count)] : [.. used.Where(i => i >= 0 && i < names.Count).Distinct()];
    }

    /// <summary>匹配这个词的地点下标；Exact：这个词和某个地点的某个写法完全一样。</summary>
    public (IReadOnlySet<int> Places, bool Exact) Match(string term)
    {
        var places = new HashSet<int>();
        bool exact = false;
        if (string.IsNullOrWhiteSpace(term)) return (places, false);
        var folded = PlaceSearch.Fold(term);
        bool single = folded.Length <= 1;
        foreach (int i in _used)
        {
            var name = _names[i];
            bool hit = name.Contains(term, StringComparison.OrdinalIgnoreCase);
            bool isExact = PhotoSearch.IsExactPlace(name, term);
            if (folded.Length > 0)
            {
                var aliases = _aliases?.FoldedAliases(i) ?? [PlaceSearch.Fold(name)];
                foreach (var a in aliases)
                {
                    if (a.Length == folded.Length && a == folded) { hit = isExact = true; break; }
                    if (!single && a.Contains(folded, StringComparison.Ordinal)) hit = true;
                }
            }
            if (hit) places.Add(i);
            exact |= isExact;
        }
        return (places, exact);
    }
}
