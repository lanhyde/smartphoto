using System.Buffers.Binary;
using System.IO.Compression;

namespace SmartPhoto.Core.Geo;

/// <summary>
/// 离线反向地理编码：GPS 坐标 → 地名（GeoNames 人口 ≥ 1000 的地点，约 16 万个，见 tools/geodata）。
/// 优先取 <see cref="SeatDistanceKm"/> 内最近的行政中心（首都、省/都道府县、市町村/区/县城），
/// 这样东京的照片显示「葛飾区」「中央区」而不是街区名；附近没有行政中心时取最近的任意地点；
/// <see cref="MaxDistanceKm"/> 内什么都没有（海上、荒野）返回 -1。
/// 全部在内存里：按 0.5° 分格子，查询只看附近几个格子，一次几微秒。不可变，可以跨线程共享。
/// 版本 3 的数据每个地点还带搜索用的写法：自己的各种写法、所在的二级 / 一级行政区和国家的各种写法（<see cref="Aliases"/>，
/// docs/design/place-names.md）。
/// 版本 4 + 边界数据（<see cref="PlaceBoundaries"/>，docs/design/place-boundaries.md）：先看照片落在哪个行政区里，
/// 行政区有代表地点（日本没有行政中心的市区町村、东京 23 区）就用它，否则在同一个行政区的地点里取最近的行政中心
/// （没有行政中心取最近的地点）；不在任何边界里、或者行政区里一个地点都没有时照旧。
/// 版本 5（docs/design/place-name-languages.md）：每个地点还带各界面语言的名字，读入时按界面语言挑好，
/// <see cref="Names"/> 就是这种语言的名字（简体中文和以前一样）。
/// </summary>
public sealed class PlaceGeocoder
{
    public const double MaxDistanceKm = 30;
    public const double SeatDistanceKm = 25;
    private const double CellDeg = 0.5;
    private const int LonCells = (int)(360 / CellDeg);
    private const double KmPerDeg = 111.2;

    private readonly float[] _lat;
    private readonly float[] _lon;
    private readonly int[] _name;
    private readonly bool[] _seat;
    // 字符串（显示名和搜索用的写法，42 万个）原样留着 UTF-8，用到时才解码：全部解码要多 0.5 秒、30 多 MB
    private readonly byte[] _blob;
    private readonly int[] _offsets;        // 第 i 个字符串是 _blob[_offsets[i].._ends[i]]
    private readonly int[] _ends;
    private readonly string?[] _decoded;
    private readonly int[]? _placeGroups;   // 每个地点 4 个写法组下标（自己、二级、一级、国家；-1 没有）
    private readonly int[] _groupStart;     // 写法组 g 的字符串下标是 _groupItems[_groupStart[g].._groupStart[g + 1]]
    private readonly int[] _groupItems;
    private readonly Dictionary<int, int[]> _cells;
    private readonly bool[]? _regionOnly;     // 只代表行政区的地点（不参加「最近的地点」）
    private readonly int[]? _placeRegion;     // 每个地点所在的行政区（-1 不在边界里）
    private readonly int[]? _representative;  // 每个行政区的代表地点（-1 没有）
    private readonly Dictionary<int, int[]>? _regionPlaces;   // 行政区 → 里面的地点（不含只代表行政区的）
    private readonly PlaceBoundaries? _boundaries;

    /// <summary>有边界数据，按行政区定地名。</summary>
    public bool HasBoundaries => _boundaries is not null;

    /// <summary>每个地点的显示名。<see cref="Lookup"/> 返回的是这里的下标（不同的地点可能同名，比如几个「中央区」）。</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>每个地点的写法组数（自己、二级行政区、一级行政区、国家）。</summary>
    public const int AliasLevels = 4;

    private PlaceGeocoder(float[] lat, float[] lon, int[] name, bool[] seat, byte[] blob, int[] offsets, int[] ends,
        int[]? placeGroups = null, int[]? groupStart = null, int[]? groupItems = null,
        bool[]? regionOnly = null, int[]? placeRegion = null, int[]? representative = null, PlaceBoundaries? boundaries = null)
    {
        _lat = lat;
        _lon = lon;
        _name = name;
        _seat = seat;
        _blob = blob;
        _offsets = offsets;
        _ends = ends;
        _decoded = new string?[offsets.Length];
        _placeGroups = placeGroups;
        _groupStart = groupStart ?? [0];
        _groupItems = groupItems ?? [];
        Names = new NameList(this);
        _regionOnly = regionOnly;
        if (boundaries is not null && placeRegion is not null && representative is not null && representative.Length == boundaries.Count)
        {
            _boundaries = boundaries;
            _placeRegion = placeRegion;
            _representative = representative;
            var byRegion = new Dictionary<int, List<int>>();
            for (int i = 0; i < placeRegion.Length; i++)
                if (placeRegion[i] >= 0 && !IsRegionOnly(i))
                {
                    if (!byRegion.TryGetValue(placeRegion[i], out var list)) byRegion[placeRegion[i]] = list = [];
                    list.Add(i);
                }
            _regionPlaces = byRegion.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
        }

        var cells = new Dictionary<int, List<int>>();
        for (int i = 0; i < lat.Length; i++)
        {
            if (IsRegionOnly(i)) continue;
            int key = CellKey(LatCell(lat[i]), LonCell(lon[i]));
            if (!cells.TryGetValue(key, out var list)) cells[key] = list = new List<int>();
            list.Add(i);
        }
        _cells = cells.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
    }

    /// <summary>从 tools/geodata/build_places.py 生成的 places.bin.gz 读入。</summary>
    /// <param name="boundaries">行政区的边界；数据是版本 4 起才用。</param>
    /// <param name="language">显示名用哪种界面语言（版本 5 起）；null = 当前界面语言（<see cref="Loc.Language"/>）。</param>
    public static PlaceGeocoder Load(Stream gzipped, PlaceBoundaries? boundaries = null, string? language = null)
    {
        // 整个解压进内存再按位置读（比 BinaryReader 一个个读快几倍）；字符串直接指向这块内存，不另外复制
        byte[] data;
        using (var gz = new GZipStream(gzipped, CompressionMode.Decompress))
        using (var ms = new MemoryStream())
        {
            gz.CopyTo(ms);
            data = ms.ToArray();
        }
        int pos = 0;
        int I32() { int v = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos)); pos += 4; return v; }
        int version = I32();
        if (version is not (2 or 3 or 4 or 5)) throw new InvalidDataException(L($"不支持地名数据版本 {version}"));
        int n = I32();
        var lat = new float[n];
        var lon = new float[n];
        var name = new int[n];
        var seat = new bool[n];
        var placeGroups = version >= 3 ? new int[n * AliasLevels] : null;
        var regionOnly = version >= 4 ? new bool[n] : null;
        var placeRegion = version >= 4 ? new int[n] : null;
        for (int i = 0; i < n; i++)
        {
            lat[i] = BitConverter.Int32BitsToSingle(I32());
            lon[i] = BitConverter.Int32BitsToSingle(I32());
            name[i] = I32();
            byte flags = data[pos++];
            seat[i] = (flags & 1) != 0;
            if (placeGroups is not null)
                for (int k = 0; k < AliasLevels; k++) placeGroups[i * AliasLevels + k] = I32();
            if (placeRegion is not null)
            {
                regionOnly![i] = (flags & 2) != 0;
                placeRegion[i] = I32();
            }
        }
        int m = I32();
        var offsets = new int[m];
        var ends = new int[m];
        for (int i = 0; i < m; i++)
        {
            int len = 0, shift = 0;
            byte b;
            do { b = data[pos++]; len |= (b & 0x7F) << shift; shift += 7; } while (b >= 0x80);
            offsets[i] = pos;
            pos += len;
            ends[i] = pos;
        }
        int[]? groupStart = null, groupItems = null;
        if (version >= 3)
        {
            int g = I32();
            groupStart = new int[g + 1];
            var items = new List<int>(g * 3);
            for (int k = 0; k < g; k++)
            {
                groupStart[k] = items.Count;
                int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos));
                pos += 2;
                for (int j = 0; j < count; j++) items.Add(I32());
            }
            groupStart[g] = items.Count;
            groupItems = [.. items];
        }
        int[]? representative = null;
        if (version >= 4)
        {
            representative = new int[I32()];
            for (int r = 0; r < representative.Length; r++) representative[r] = I32();
        }
        if (version >= 5)
        {
            // 罗马字名，然后每种语言里和基准不同的名字（基准：繁中、日语是显示名，其余是罗马字名，没有时是显示名）
            var romanized = new int[n];
            for (int i = 0; i < n; i++) romanized[i] = I32();
            language ??= Loc.Language;
            bool latinBase = language is not (Loc.Source or Loc.PseudoLanguage or "zh-Hant" or "ja");
            if (latinBase)
                for (int i = 0; i < n; i++)
                    if (romanized[i] >= 0) name[i] = romanized[i];
            int languages = I32();
            for (int l = 0; l < languages; l++)
            {
                int len = 0, shift = 0;
                byte b;
                do { b = data[pos++]; len |= (b & 0x7F) << shift; shift += 7; } while (b >= 0x80);
                bool mine = System.Text.Encoding.UTF8.GetString(data, pos, len) == language;
                pos += len;
                int count = I32();
                if (!mine) { pos += count * 8; continue; }
                for (int k = 0, i = 0; k < count; k++)
                {
                    i += I32();
                    name[i] = I32();
                }
            }
        }
        return new PlaceGeocoder(lat, lon, name, seat, data, offsets, ends, placeGroups, groupStart, groupItems,
            regionOnly, placeRegion, representative, boundaries);
    }

    /// <summary>
    /// 文件不存在或读不了时返回 null（地名只是锦上添花，不能影响启动）。同一个文件夹里有 boundaries.bin.gz 时一起读
    /// （读不了就不按边界）。
    /// </summary>
    public static PlaceGeocoder? TryLoad(string path, string? language = null)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            var boundaries = dir is null ? null : PlaceBoundaries.TryLoad(Path.Combine(dir, "boundaries.bin.gz"));
            using var f = File.OpenRead(path);
            return Load(f, boundaries, language);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>测试用。</summary>
    public static PlaceGeocoder FromPlaces(IEnumerable<(double Lat, double Lon, string Name, bool IsSeat)> places) =>
        FromPlaces(places.Select(p => (p.Lat, p.Lon, p.Name, p.IsSeat, (string[][]?)null)));

    /// <summary>测试用：<c>Aliases</c> 是写法组（自己、二级、一级、国家；可以少给，null 的组当作没有）。</summary>
    public static PlaceGeocoder FromPlaces(IEnumerable<(double Lat, double Lon, string Name, bool IsSeat, string[][]? Aliases)> places) =>
        FromPlaces(places.Select(p => (p.Lat, p.Lon, p.Name, p.IsSeat, p.Aliases, -1, false)), null, null);

    /// <summary>测试用：带行政区。<c>Region</c> 是所在的行政区，<c>RegionOnly</c> 是只代表行政区的地点，
    /// <paramref name="representative"/> 是每个行政区的代表地点（-1 没有）。</summary>
    public static PlaceGeocoder FromPlaces(
        IEnumerable<(double Lat, double Lon, string Name, bool IsSeat, string[][]? Aliases, int Region, bool RegionOnly)> places,
        PlaceBoundaries? boundaries, int[]? representative)
    {
        var list = places.ToList();
        var strings = new List<string>();
        var stringIndex = new Dictionary<string, int>();
        int Sid(string s)
        {
            if (!stringIndex.TryGetValue(s, out var i)) { stringIndex[s] = i = strings.Count; strings.Add(s); }
            return i;
        }
        var name = list.Select(p => Sid(p.Name)).ToArray();
        var groups = new List<int[]>();
        var placeGroups = new int[list.Count * AliasLevels];
        Array.Fill(placeGroups, -1);
        for (int i = 0; i < list.Count; i++)
            for (int k = 0; k < Math.Min(AliasLevels, list[i].Aliases?.Length ?? 0); k++)
                if (list[i].Aliases![k] is { Length: > 0 } g)
                {
                    placeGroups[i * AliasLevels + k] = groups.Count;
                    groups.Add([.. g.Select(Sid)]);
                }
        var bytes = new List<byte>();
        var offsets = new int[strings.Count];
        var ends = new int[strings.Count];
        for (int i = 0; i < strings.Count; i++)
        {
            offsets[i] = bytes.Count;
            bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(strings[i]));
            ends[i] = bytes.Count;
        }
        var groupStart = new int[groups.Count + 1];
        for (int g = 0; g < groups.Count; g++) groupStart[g + 1] = groupStart[g] + groups[g].Length;
        return new PlaceGeocoder(
            list.Select(p => (float)p.Lat).ToArray(),
            list.Select(p => (float)p.Lon).ToArray(),
            name,
            list.Select(p => p.IsSeat).ToArray(),
            [.. bytes], offsets, ends, placeGroups, groupStart, [.. groups.SelectMany(g => g)],
            [.. list.Select(p => p.RegionOnly)], [.. list.Select(p => p.Region)], representative, boundaries);
    }

    private bool IsRegionOnly(int i) => _regionOnly is not null && _regionOnly[i];

    /// <summary>第 i 个字符串（第一次用到时解码，之后缓存；多线程同时解码同一个也没关系）。</summary>
    private string Str(int i) =>
        _decoded[i] ??= System.Text.Encoding.UTF8.GetString(_blob, _offsets[i], _ends[i] - _offsets[i]);

    /// <summary>地点的数目（<see cref="Names"/> 的长度）。</summary>
    public int Count => _lat.Length;

    /// <summary>
    /// 搜索用的写法：显示名，加上这个地点自己、二级行政区、一级行政区、国家的各种写法（原样，去重）。
    /// 版本 2 的数据只有显示名。
    /// </summary>
    public IReadOnlyList<string> Aliases(int place)
    {
        if (place < 0 || place >= _lat.Length) return [];
        var seen = new HashSet<int> { _name[place] };
        var result = new List<string> { Str(_name[place]) };
        if (_placeGroups is not null)
            for (int k = 0; k < AliasLevels; k++)
                if (_placeGroups[place * AliasLevels + k] is >= 0 and var g)
                    for (int j = _groupStart[g]; j < _groupStart[g + 1]; j++)
                        if (seen.Add(_groupItems[j])) result.Add(Str(_groupItems[j]));
        return result;
    }

    private string[]?[]? _folded;

    /// <summary><see cref="Aliases"/> 归一以后（<see cref="PlaceSearch.Fold"/>）、去重；第一次用到时算，之后缓存。</summary>
    public IReadOnlyList<string> FoldedAliases(int place)
    {
        if (place < 0 || place >= _lat.Length) return [];
        var cache = _folded ??= new string[]?[_lat.Length];
        return cache[place] ??= [.. Aliases(place).Select(PlaceSearch.Fold).Where(f => f.Length > 0).Distinct()];
    }

    private sealed class NameList(PlaceGeocoder owner) : IReadOnlyList<string>, IPlaceAliases
    {
        public IReadOnlyList<string> FoldedAliases(int index) => owner.FoldedAliases(index);
        public string this[int index] => owner.Str(owner._name[index]);
        public int Count => owner._lat.Length;
        public IEnumerator<string> GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>最近地点的下标（<see cref="Names"/>、<see cref="Aliases"/> 用）；附近 <see cref="MaxDistanceKm"/> 内没有地点、或坐标无效时返回 -1。</summary>
    public int Lookup(double lat, double lon)
    {
        if (_boundaries is not null && !double.IsNaN(lat) && !double.IsNaN(lon) && !(lat == 0 && lon == 0)
            && _boundaries.RegionOf(lat, lon) is >= 0 and var region)
        {
            if (_representative![region] is >= 0 and var rep) return rep;
            if (_regionPlaces!.TryGetValue(region, out var inside))
            {
                // 同一个行政区里最近的行政中心，没有就最近的地点
                double cos = Math.Max(0.05, Math.Cos(lat * Math.PI / 180));
                int best = -1, bestSeat = -1;
                double bestD2 = double.MaxValue, seatD2 = double.MaxValue;
                foreach (int i in inside)
                {
                    double dLat = _lat[i] - lat, dLon = WrapLon(_lon[i] - lon) * cos;
                    double d2 = dLat * dLat + dLon * dLon;
                    if (d2 < bestD2) { bestD2 = d2; best = i; }
                    if (_seat[i] && d2 < seatD2) { seatD2 = d2; bestSeat = i; }
                }
                return bestSeat >= 0 ? bestSeat : best;
            }
        }
        return Lookup(lat, lon, MaxDistanceKm, SeatDistanceKm);
    }

    private static readonly double[] NearbyRings = [0, 0.5, 1, 2, 3, 5, 7, 10, 15, 20];

    /// <summary>
    /// 改地名面板的「附近的地名」（docs/design/place-override.md 第 4 节）：在 <paramref name="maxKm"/> 内一圈圈取点
    /// （每圈 16 个方向）用 <see cref="Lookup(double, double)"/> 查，查到的地点按第一次出现的距离排（离这个地点的地盘有多近），
    /// 同名的只留一个，最多 <paramref name="max"/> 个。第一个通常就是这个位置自己的地名。
    /// </summary>
    public IReadOnlyList<(int Place, double Km)> Nearby(double lat, double lon, double maxKm = 10, int max = 8)
    {
        var result = new List<(int, double)>();
        if (double.IsNaN(lat) || double.IsNaN(lon) || lat is < -90 or > 90 || lon is < -180 or > 180 || max <= 0) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        double cos = Math.Max(0.05, Math.Cos(lat * Math.PI / 180));
        foreach (double km in NearbyRings)
        {
            if (km > maxKm) break;
            int dirs = km == 0 ? 1 : 16;
            for (int d = 0; d < dirs; d++)
            {
                double a = 2 * Math.PI * d / dirs;
                double pLat = lat + km * Math.Cos(a) / KmPerDeg;
                double pLon = WrapLon(lon + km * Math.Sin(a) / (KmPerDeg * cos));
                if (pLat is < -90 or > 90) continue;
                int place = Lookup(pLat, pLon);
                if (place < 0 || !seen.Add(Names[place])) continue;
                result.Add((place, km));
                if (result.Count >= max) return result;
            }
        }
        return result;
    }

    /// <summary>点所在的行政区（没有边界数据、或不在任何边界里为 -1；测试、诊断用）。</summary>
    public int RegionOf(double lat, double lon) => _boundaries?.RegionOf(lat, lon) ?? -1;

    /// <summary>
    /// 范围更大的查找（回忆的标题「成都附近」用，docs/design/memories.md）：<paramref name="maxKm"/> 内优先取城市（行政中心），
    /// 没有城市取最近的地点；都没有返回 -1。
    /// </summary>
    public int LookupNear(double lat, double lon, double maxKm) => Lookup(lat, lon, maxKm, maxKm);

    private int Lookup(double lat, double lon, double maxKm, double seatKm)
    {
        if (double.IsNaN(lat) || double.IsNaN(lon) || lat is < -90 or > 90 || lon is < -180 or > 180) return -1;
        // (0, 0) 几乎都是没定位成功写进去的默认值
        if (lat == 0 && lon == 0) return -1;

        double cos = Math.Max(0.05, Math.Cos(lat * Math.PI / 180));
        int latSpan = (int)Math.Ceiling(maxKm / KmPerDeg / CellDeg);
        int lonSpan = Math.Min(LonCells / 2, (int)Math.Ceiling(maxKm / (KmPerDeg * cos) / CellDeg));
        int lc = LatCell(lat), oc = LonCell(lon);

        double bestD2 = double.MaxValue, seatD2 = double.MaxValue;
        int best = -1, bestSeat = -1;
        for (int dy = -latSpan; dy <= latSpan; dy++)
        {
            for (int dx = -lonSpan; dx <= lonSpan; dx++)
            {
                if (!_cells.TryGetValue(CellKey(lc + dy, oc + dx), out var cell)) continue;
                foreach (int i in cell)
                {
                    // 小范围内用等距矩形近似就够了
                    double dLat = (_lat[i] - lat) * KmPerDeg;
                    double dLon = WrapLon(_lon[i] - lon) * KmPerDeg * cos;
                    double d2 = dLat * dLat + dLon * dLon;
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        best = i;
                    }
                    if (_seat[i] && d2 < seatD2)
                    {
                        seatD2 = d2;
                        bestSeat = i;
                    }
                }
            }
        }
        if (bestSeat >= 0 && seatD2 <= seatKm * seatKm) return bestSeat;
        return best >= 0 && bestD2 <= maxKm * maxKm ? best : -1;
    }

    private static int LatCell(double lat) => (int)Math.Floor((lat + 90) / CellDeg);
    private static int LonCell(double lon) => (int)Math.Floor((lon + 180) / CellDeg);

    /// <summary>经度方向首尾相接（跨 180° 经线也能查到）。</summary>
    private static int CellKey(int latCell, int lonCell) => latCell * LonCells + ((lonCell % LonCells) + LonCells) % LonCells;

    private static double WrapLon(double d) => d > 180 ? d - 360 : d < -180 ? d + 360 : d;
}

/// <summary>
/// 地名表（<see cref="PlaceGeocoder.Names"/>）同时能给出每个地点搜索用的写法（归一过的）。
/// 时间线把地名表原样传来传去，搜索时看它是不是这个接口就知道有没有别的写法。
/// </summary>
public interface IPlaceAliases
{
    /// <summary>这个地点和它各级上级的各种写法，归一过（<see cref="PlaceSearch.Fold"/>）。</summary>
    IReadOnlyList<string> FoldedAliases(int place);
}
