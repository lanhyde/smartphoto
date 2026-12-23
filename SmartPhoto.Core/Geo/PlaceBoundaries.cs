using System.Buffers.Binary;
using System.IO.Compression;

namespace SmartPhoto.Core.Geo;

/// <summary>
/// 行政区的边界（tools/geodata/boundaries.py 生成的 boundaries.bin.gz；docs/design/place-boundaries.md）：
/// 日本的市区町村（国土数値情報 N03）、中国的区县（geoBoundaries）。<see cref="RegionOf"/> 返回点所在的行政区下标，
/// 和 places.bin.gz 版本 4 里的行政区下标一致。
/// 坐标存成 1e-5° 的整数；按格子（小的行政区 0.1°，大的 1°）记下外框碰到每格的行政区；判断时一个行政区的所有环一起按奇偶规则
/// （多块的、有洞的都对）。不可变，可以跨线程共享。
/// </summary>
public sealed class PlaceBoundaries
{
    private const double Scale = 1e5;

    private readonly int[] _xy;            // 所有环的点：经度、纬度交替（1e-5°）
    private readonly int[] _ringStart;     // 第 k 个环的点是 _xy[2*_ringStart[k] .. 2*_ringStart[k+1]]
    private readonly int[] _regionRing;    // 第 r 个行政区的环是 [_regionRing[r], _regionRing[r+1])
    private readonly int[] _bbox;          // 每个行政区 4 个：minX, minY, maxX, maxY
    private readonly Dictionary<long, int[]> _fine, _coarse;

    /// <summary>行政区的个数。</summary>
    public int Count => _regionRing.Length - 1;

    private PlaceBoundaries(int[] xy, int[] ringStart, int[] regionRing)
    {
        _xy = xy;
        _ringStart = ringStart;
        _regionRing = regionRing;
        int n = regionRing.Length - 1;
        _bbox = new int[n * 4];
        // 两层格子：外框小的行政区记在 0.1° 的格子里，大的（中国西部的县，外框好几度）记在 1° 的格子里，
        // 不然一个县要占几千个小格子，载入要多花几百毫秒
        var fine = new Dictionary<long, List<int>>();
        var coarse = new Dictionary<long, List<int>>();
        for (int r = 0; r < n; r++)
        {
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
            for (int p = 2 * ringStart[regionRing[r]]; p < 2 * ringStart[regionRing[r + 1]]; p += 2)
            {
                int px = xy[p], py = xy[p + 1];
                if (px < x0) x0 = px;
                if (px > x1) x1 = px;
                if (py < y0) y0 = py;
                if (py > y1) y1 = py;
            }
            _bbox[r * 4] = x0; _bbox[r * 4 + 1] = y0; _bbox[r * 4 + 2] = x1; _bbox[r * 4 + 3] = y1;
            if (x0 > x1) continue;   // 没有点
            bool small = (Cell(x1, FineUnits) - Cell(x0, FineUnits) + 1) * (Cell(y1, FineUnits) - Cell(y0, FineUnits) + 1) <= MaxFineCells;
            int units = small ? FineUnits : CoarseUnits;
            var cells = small ? fine : coarse;
            for (int cx = Cell(x0, units); cx <= Cell(x1, units); cx++)
                for (int cy = Cell(y0, units); cy <= Cell(y1, units); cy++)
                {
                    long key = Key(cx, cy);
                    if (!cells.TryGetValue(key, out var list)) cells[key] = list = [];
                    list.Add(r);
                }
        }
        _fine = fine.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
        _coarse = coarse.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
    }

    private const int FineUnits = 10_000;      // 0.1° = 10000 × 1e-5°
    private const int CoarseUnits = 100_000;   // 1°
    private const int MaxFineCells = 64;
    private static int Cell(int v, int units) => v >= 0 ? v / units : -((-v + units - 1) / units);
    private static long Key(int cx, int cy) => ((long)cx << 32) ^ (uint)cy;

    public static PlaceBoundaries Load(Stream gzipped)
    {
        byte[] data;
        using (var gz = new GZipStream(gzipped, CompressionMode.Decompress))
        using (var ms = new MemoryStream())
        {
            gz.CopyTo(ms);
            data = ms.ToArray();
        }
        int pos = 0;
        int I32() { int v = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos)); pos += 4; return v; }
        long Var()
        {
            ulong u = 0;
            int shift = 0;
            byte b;
            do { b = data[pos++]; u |= (ulong)(b & 0x7F) << shift; shift += 7; } while (b >= 0x80);
            return (long)(u >> 1) ^ -(long)(u & 1);   // zigzag
        }
        int version = I32();
        if (version != 1) throw new InvalidDataException(L($"不支持边界数据版本 {version}"));
        int regions = I32();
        int body = pos;

        // 第一遍只数环和点（变长整数按最高位跳过），第二遍直接填数组
        int totalRings = 0, totalPoints = 0;
        for (int r = 0; r < regions; r++)
        {
            int rings = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos));
            pos += 2;
            totalRings += rings;
            for (int k = 0; k < rings; k++)
            {
                int points = I32();
                totalPoints += points;
                for (int v = 2 * points; v > 0; v--)
                    while (data[pos++] >= 0x80) { }
            }
        }

        pos = body;
        var xy = new int[2 * totalPoints];
        var ringStart = new int[totalRings + 1];
        var regionRing = new int[regions + 1];
        int ring = 0, w = 0;
        for (int r = 0; r < regions; r++)
        {
            regionRing[r] = ring;
            int rings = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos));
            pos += 2;
            for (int k = 0; k < rings; k++)
            {
                int points = I32();
                long x = 0, y = 0;
                for (int p = 0; p < points; p++)
                {
                    x += Var();
                    y += Var();
                    xy[w++] = (int)x;
                    xy[w++] = (int)y;
                }
                ringStart[++ring] = w / 2;
            }
        }
        regionRing[regions] = ring;
        return new PlaceBoundaries(xy, ringStart, regionRing);
    }

    /// <summary>文件不存在或读不了时返回 null（没有边界时照旧按最近的行政中心）。</summary>
    public static PlaceBoundaries? TryLoad(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            return Load(f);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>测试用：每个行政区是几个环，每个环是 (经度, 纬度) 的列表。</summary>
    public static PlaceBoundaries FromRegions(IEnumerable<IEnumerable<IEnumerable<(double Lon, double Lat)>>> regions)
    {
        var xy = new List<int>();
        var ringStart = new List<int> { 0 };
        var regionRing = new List<int>();
        foreach (var region in regions)
        {
            regionRing.Add(ringStart.Count - 1);
            foreach (var ring in region)
            {
                foreach (var (lon, lat) in ring)
                {
                    xy.Add((int)Math.Round(lon * Scale));
                    xy.Add((int)Math.Round(lat * Scale));
                }
                ringStart.Add(xy.Count / 2);
            }
        }
        regionRing.Add(ringStart.Count - 1);
        return new PlaceBoundaries([.. xy], [.. ringStart], [.. regionRing]);
    }

    /// <summary>点所在的行政区下标；不在任何边界里返回 -1。</summary>
    public int RegionOf(double lat, double lon)
    {
        if (double.IsNaN(lat) || double.IsNaN(lon)) return -1;
        double x = lon * Scale, y = lat * Scale;
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
        if (_fine.TryGetValue(Key(Cell(ix, FineUnits), Cell(iy, FineUnits)), out var candidates))
            foreach (int r in candidates)
                if (Hit(r, x, y)) return r;
        if (_coarse.TryGetValue(Key(Cell(ix, CoarseUnits), Cell(iy, CoarseUnits)), out candidates))
            foreach (int r in candidates)
                if (Hit(r, x, y)) return r;
        return -1;
    }

    private bool Hit(int r, double x, double y) =>
        x >= _bbox[r * 4] && y >= _bbox[r * 4 + 1] && x <= _bbox[r * 4 + 2] && y <= _bbox[r * 4 + 3] && Inside(r, x, y);

    private bool Inside(int region, double x, double y)
    {
        bool inside = false;
        for (int k = _regionRing[region]; k < _regionRing[region + 1]; k++)
        {
            int start = _ringStart[k], end = _ringStart[k + 1];
            if (end - start < 3) continue;
            int j = end - 1;
            for (int i = start; i < end; i++)
            {
                double xi = _xy[2 * i], yi = _xy[2 * i + 1], xj = _xy[2 * j], yj = _xy[2 * j + 1];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
                j = i;
            }
        }
        return inside;
    }
}
