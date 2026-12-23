namespace SmartPhoto.Core.Geo;

/// <summary>
/// 时间线的地名表（docs/design/place-override.md 第 3 节）：前面原样是自动地名的表（<see cref="PlaceGeocoder.Names"/>），
/// 后面追加你起的地名（<c>photos.user_place</c>），每个名字一项。
/// 你起的地名搜索用的写法 = 名字本身 + 用了这个名字的照片原来的自动地点（和它各级上级）的写法，
/// 所以改成「上野」的照片搜「台東区」「东京」还能找到。
/// 下游（分组标题、搜索、大图）只看下标，不用知道哪些是你起的。
/// </summary>
public sealed class PlaceNameTable : IReadOnlyList<string>, IPlaceAliases
{
    /// <summary>名字最长多少个字（UI 也按这个限制）。</summary>
    public const int MaxLength = 40;

    private readonly IReadOnlyList<string> _auto;
    private readonly IPlaceAliases? _autoAliases;
    private readonly List<string> _custom = [];
    private readonly List<HashSet<int>> _sources = [];
    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<int, IReadOnlyList<string>> _folded = [];

    public PlaceNameTable(IReadOnlyList<string>? autoNames)
    {
        _auto = autoNames ?? [];
        _autoAliases = _auto as IPlaceAliases;
    }

    /// <summary>自动地名有几个（下标 ≥ 这个的是你起的）。</summary>
    public int AutoCount => _auto.Count;

    /// <summary>你起的地名有几个。</summary>
    public int CustomCount => _custom.Count;

    /// <summary>这个下标是你起的地名。</summary>
    public bool IsCustom(int index) => index >= _auto.Count && index < Count;

    /// <summary>
    /// 你起的地名 <paramref name="name"/> 的下标（同一个名字只加一次）；<paramref name="autoPlace"/> 是这张照片按坐标算出来的地点
    /// （没有为 -1），它的写法加进这个名字的搜索写法里。名字是空的返回 <paramref name="autoPlace"/>。
    /// 只能在建表时（还没给别人用之前）调用。
    /// </summary>
    public int Add(string? name, int autoPlace)
    {
        name = Normalize(name);
        if (name is null) return autoPlace;
        if (!_byName.TryGetValue(name, out int k))
        {
            k = _custom.Count;
            _byName[name] = k;
            _custom.Add(name);
            _sources.Add([]);
        }
        if (autoPlace >= 0 && autoPlace < _auto.Count) _sources[k].Add(autoPlace);
        return _auto.Count + k;
    }

    /// <summary>去掉首尾空白、换行；空的为 null；太长的截断。</summary>
    public static string? Normalize(string? name)
    {
        if (name is null) return null;
        name = string.Join(' ', name.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (name.Length == 0) return null;
        return name.Length > MaxLength ? name[..MaxLength].TrimEnd() : name;
    }

    public string this[int index] => index < _auto.Count ? _auto[index] : _custom[index - _auto.Count];

    public int Count => _auto.Count + _custom.Count;

    public IReadOnlyList<string> FoldedAliases(int place)
    {
        if (place < 0 || place >= Count) return [];
        if (place < _auto.Count) return _autoAliases?.FoldedAliases(place) ?? [PlaceSearch.Fold(_auto[place])];
        lock (_folded)
        {
            if (_folded.TryGetValue(place, out var cached)) return cached;
            int k = place - _auto.Count;
            var set = new List<string>();
            var own = PlaceSearch.Fold(_custom[k]);
            if (own.Length > 0) set.Add(own);
            foreach (int src in _sources[k])
                set.AddRange(_autoAliases?.FoldedAliases(src) ?? [PlaceSearch.Fold(_auto[src])]);
            IReadOnlyList<string> list = [.. set.Where(a => a.Length > 0).Distinct(StringComparer.Ordinal)];
            _folded[place] = list;
            return list;
        }
    }

    public IEnumerator<string> GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
