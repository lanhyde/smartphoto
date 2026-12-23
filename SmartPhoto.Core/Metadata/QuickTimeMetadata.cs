using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Metadata;

/// <summary>从 MOV / MP4 的 moov 里读出来的信息。</summary>
public sealed record QuickTimeInfo
{
    /// <summary>com.apple.quicktime.content.identifier：实况照片的视频和照片共用这个 UUID。</summary>
    public string? ContentId { get; init; }
    /// <summary>com.apple.quicktime.creationdate（iPhone 写的，带时区）。</summary>
    public DateTimeOffset? CreationDate { get; init; }
    /// <summary>mvhd 的创建时间（规范上是 UTC；没写时为 null）。</summary>
    public DateTime? MovieCreatedUtc { get; init; }
    public int? DurationMs { get; init; }
    /// <summary>画面显示尺寸（已按 tkhd 矩阵的旋转转正）。</summary>
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? Make { get; init; }
    public string? Model { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
}

/// <summary>
/// 只读 MOV / MP4 的 moov 盒子里的少量信息，不读视频数据。
///
/// 结构：顶层 ftyp / mdat / moov …，moov 在文件头还是文件尾都有可能（iPhone 在尾部）。
/// 按盒子头逐个 Seek 跳过，只把用得到的小盒子读进内存：
///   moov/mvhd                时长、创建时间
///   moov/trak/tkhd           画面尺寸和旋转矩阵（取第一个有尺寸的轨道，音频轨的宽高是 0）
///   moov/meta → keys + ilst  苹果的键值元数据（content.identifier、creationdate、位置、机型）
///   moov/udta                ©xyz（安卓的位置）、©mak/©mod，以及有的写入器把 meta 放在这里
/// trak 里大块的采样表（stbl）只跳过不读，所以长视频也只读几 KB。
/// </summary>
public static class QuickTimeMetadata
{
    private const string KeyContentId = "com.apple.quicktime.content.identifier";
    private const string KeyCreationDate = "com.apple.quicktime.creationdate";
    private const string KeyLocation = "com.apple.quicktime.location.ISO6709";
    private const string KeyMake = "com.apple.quicktime.make";
    private const string KeyModel = "com.apple.quicktime.model";
    private const int MaxSmallBox = 4 * 1024 * 1024;   // meta / udta 的上限，超过就不读（防坏文件）
    private static readonly DateTime s_epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>读不到（不是 QuickTime、文件损坏、读盘失败）时返回 null，不抛异常。</summary>
    public static QuickTimeInfo? TryRead(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096);
            return Read(fs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>从可 Seek 的流里读。找不到 moov 时返回 null。</summary>
    public static QuickTimeInfo? Read(Stream s)
    {
        if (FindChild(s, 0, s.Length, "moov") is not { } moov) return null;

        var acc = new Accumulator();
        foreach (var box in Children(s, moov.BodyStart, moov.End))
        {
            switch (box.Type)
            {
                case "mvhd":
                    if (ReadBody(s, box, 256) is { } mvhd) ParseMvhd(mvhd, acc);
                    break;
                case "trak":
                    if (acc.Width is null) ReadTrack(s, box, acc);
                    break;
                case "meta":
                    if (ReadBody(s, box, MaxSmallBox) is { } meta) ParseMeta(meta, acc);
                    break;
                case "udta":
                    if (ReadBody(s, box, MaxSmallBox) is { } udta) ParseUdta(udta, acc);
                    break;
            }
        }
        return acc.ToInfo();
    }

    /// <summary>
    /// 画面轨、声音轨各自的起点（秒，docs/design/video-edit.md 第 15 节）：编辑表（elst）说从轨道里的哪个时间开始放，
    /// 减去前面的空白段。iPhone 的声音轨是 2112 个样本（AAC 开头的空样本，44 毫秒）。
    /// 系统读视频（Media Foundation）不管这个，所以读出来的声音比画面晚这么多：剪辑导出时按两轨起点的差把声音挪回来。
    /// 读不到（不是 QuickTime、没有编辑表）的轨是 0。
    /// </summary>
    public static (double Video, double Audio) ReadTrackStarts(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096);
            return ReadTrackStarts(fs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or EndOfStreamException)
        {
            return (0, 0);
        }
    }

    public static (double Video, double Audio) ReadTrackStarts(Stream s)
    {
        double video = 0, audio = 0;
        bool haveVideo = false, haveAudio = false;
        if (FindChild(s, 0, s.Length, "moov") is not { } moov) return (0, 0);
        uint movieScale = 0;
        foreach (var box in Children(s, moov.BodyStart, moov.End).ToList())
        {
            if (box.Type == "mvhd" && ReadBody(s, box, 256) is { Length: >= 24 } mvhd)
                movieScale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(mvhd[0] == 1 ? 20 : 12));
            if (box.Type != "trak") continue;
            string? handler = null;
            uint mediaScale = 0;
            byte[]? elst = null;
            foreach (var c in Children(s, box.BodyStart, box.End).ToList())
            {
                if (c.Type == "edts" && FindChild(s, c.BodyStart, c.End, "elst") is { } e) elst = ReadBody(s, e, 64 * 1024);
                if (c.Type != "mdia") continue;
                foreach (var m in Children(s, c.BodyStart, c.End).ToList())
                {
                    if (m.Type == "mdhd" && ReadBody(s, m, 256) is { Length: >= 24 } mdhd)
                        mediaScale = BinaryPrimitives.ReadUInt32BigEndian(mdhd.AsSpan(mdhd[0] == 1 ? 20 : 12));
                    if (m.Type == "hdlr" && ReadBody(s, m, 256) is { Length: >= 12 } hdlr)
                        handler = Encoding.Latin1.GetString(hdlr, 8, 4);
                }
            }
            if (handler is not ("vide" or "soun")) continue;
            double start = elst is null ? 0 : EditStart(elst, movieScale, mediaScale);
            if (handler == "vide" && !haveVideo) { video = start; haveVideo = true; }
            if (handler == "soun" && !haveAudio) { audio = start; haveAudio = true; }
        }
        return (video, audio);
    }

    /// <summary>编辑表 → 轨道起点（秒）：第一段放的媒体时间 − 前面空白段的长度。只看开头，后面的段不管（手机、相机拍的只有一段）。</summary>
    public static double EditStart(byte[] elst, uint movieScale, uint mediaScale)
    {
        if (elst.Length < 8 || mediaScale == 0) return 0;
        int version = elst[0];
        uint count = BinaryPrimitives.ReadUInt32BigEndian(elst.AsSpan(4));
        int entry = version == 1 ? 20 : 12;
        double empty = 0;
        for (int i = 0, at = 8; i < count && at + entry <= elst.Length; i++, at += entry)
        {
            long duration = version == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(elst.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(elst.AsSpan(at));
            long mediaTime = version == 1 ? BinaryPrimitives.ReadInt64BigEndian(elst.AsSpan(at + 8)) : BinaryPrimitives.ReadInt32BigEndian(elst.AsSpan(at + 4));
            if (mediaTime == -1)
            {
                if (movieScale > 0) empty += duration / (double)movieScale;
                continue;
            }
            return mediaTime / (double)mediaScale - empty;
        }
        return 0;
    }

    private sealed class Accumulator
    {
        public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
        public DateTime? MovieCreatedUtc;
        public int? DurationMs;
        public int? Width, Height;
        public string? UdtaMake, UdtaModel, UdtaLocation;

        public QuickTimeInfo ToInfo()
        {
            Keys.TryGetValue(KeyLocation, out var loc);
            var (lat, lon) = ParseIso6709(loc ?? UdtaLocation);
            return new QuickTimeInfo
            {
                ContentId = Get(KeyContentId),
                CreationDate = ParseCreationDate(Get(KeyCreationDate)),
                MovieCreatedUtc = MovieCreatedUtc,
                DurationMs = DurationMs,
                Width = Width,
                Height = Height,
                Make = Get(KeyMake) ?? UdtaMake,
                Model = Get(KeyModel) ?? UdtaModel,
                Latitude = lat,
                Longitude = lon,
            };
        }

        private string? Get(string key) => Keys.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
    }

    // ---------------- 各个盒子 ----------------

    private static void ParseMvhd(byte[] b, Accumulator acc)
    {
        if (b.Length < 4) return;
        int version = b[0];
        ulong created;
        uint timescale;
        ulong duration;
        if (version == 1)
        {
            if (b.Length < 4 + 28) return;
            created = BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(4));
            timescale = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(20));
            duration = BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(24));
        }
        else
        {
            if (b.Length < 4 + 16) return;
            created = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(4));
            timescale = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(12));
            duration = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(16));
        }

        // 没写创建时间的文件这里是 0（= 1904 年），当作没有
        if (created > 0 && created < 0x1_0000_0000_0UL)
        {
            var t = s_epoch1904.AddSeconds(created);
            if (t.Year >= 1980) acc.MovieCreatedUtc = t;
        }
        if (timescale > 0 && duration > 0 && duration != uint.MaxValue && duration != ulong.MaxValue)
        {
            double ms = duration * 1000.0 / timescale;
            if (ms is > 0 and < int.MaxValue) acc.DurationMs = (int)Math.Round(ms);
        }
    }

    private static void ReadTrack(Stream s, Box trak, Accumulator acc)
    {
        foreach (var box in Children(s, trak.BodyStart, trak.End))
        {
            if (box.Type != "tkhd") continue;
            if (ReadBody(s, box, 256) is not { } b || b.Length < 4) return;
            // 版本 0：创建4 修改4 轨道4 保留4 时长4；版本 1：8 8 4 4 8。之后：保留8 层2 组2 音量2 保留2 矩阵36 宽4 高4
            int off = b[0] == 1 ? 4 + 32 : 4 + 20;
            off += 8 + 8;
            if (b.Length < off + 36 + 8) return;
            int a = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(off));
            int d = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(off + 16));
            int w = (int)(BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(off + 36)) >> 16);
            int h = (int)(BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(off + 40)) >> 16);
            if (w <= 0 || h <= 0) return;   // 音频轨
            // 矩阵 a=d=0 说明转了 90° 或 270°（iPhone 竖拍），显示宽高要对调
            bool rotated = a == 0 && d == 0;
            acc.Width = rotated ? h : w;
            acc.Height = rotated ? w : h;
            return;
        }
    }

    private static void ParseMeta(ReadOnlySpan<byte> meta, Accumulator acc)
    {
        // ISO 的 meta 是 FullBox（前面多 4 字节版本/标志），QuickTime 的不是：看 hdlr 在哪个偏移
        if (meta.Length >= 12 && !meta.Slice(4, 4).SequenceEqual("hdlr"u8) && meta.Slice(8, 4).SequenceEqual("hdlr"u8))
            meta = meta[4..];

        List<string>? keys = null;
        byte[]? ilst = null;
        foreach (var (type, body) in Boxes(meta))
        {
            if (type == "keys") keys = ParseKeys(body);
            else if (type == "ilst") ilst = body;
        }
        if (keys is null || ilst is null) return;

        // ilst 里每一项的"类型"是从 1 开始的键序号，值在 data 子盒里
        foreach (var (type, item) in Boxes(ilst))
        {
            int index = (int)BinaryPrimitives.ReadUInt32BigEndian(Encoding.Latin1.GetBytes(type));
            if (index < 1 || index > keys.Count) continue;
            if (ReadDataString(item) is { } v) acc.Keys.TryAdd(keys[index - 1], v);
        }
    }

    private static void ParseUdta(ReadOnlySpan<byte> udta, Accumulator acc)
    {
        foreach (var (type, body) in Boxes(udta))
        {
            switch (type)
            {
                case "meta":
                    ParseMeta(body, acc);
                    break;
                case "©xyz":
                    acc.UdtaLocation ??= ReadUdtaString(body);
                    break;
                case "©mak":
                    acc.UdtaMake ??= ReadUdtaString(body);
                    break;
                case "©mod":
                    acc.UdtaModel ??= ReadUdtaString(body);
                    break;
            }
        }
    }

    /// <summary>ilst 项里的 data 盒：类型(4) + 语言(4) + 值。只要类型 1（UTF-8）。</summary>
    private static string? ReadDataString(ReadOnlySpan<byte> item)
    {
        foreach (var (t, data) in Boxes(item))
        {
            if (t != "data" || data.Length < 8) continue;
            uint dataType = BinaryPrimitives.ReadUInt32BigEndian(data) & 0x00FFFFFF;
            if (dataType != 1) continue;
            var s = Encoding.UTF8.GetString(data, 8, data.Length - 8).Trim().TrimEnd('\0');
            return s.Length > 0 ? s : null;
        }
        return null;
    }

    /// <summary>udta 里的 © 字符串：长度(2) + 语言(2) + 文本。</summary>
    private static string? ReadUdtaString(byte[] body)
    {
        if (body.Length < 4) return null;
        int len = BinaryPrimitives.ReadUInt16BigEndian(body);
        if (len <= 0 || 4 + len > body.Length) len = body.Length - 4;
        var s = Encoding.UTF8.GetString(body, 4, len).Trim().TrimEnd('\0');
        return s.Length > 0 ? s : null;
    }

    private static List<string> ParseKeys(ReadOnlySpan<byte> keys)
    {
        var list = new List<string>();
        if (keys.Length < 8) return list;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(keys[4..]);   // 前 4 字节是版本/标志
        int pos = 8;
        for (uint i = 0; i < count && pos + 8 <= keys.Length; i++)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(keys[pos..]);
            if (size < 8 || pos + size > keys.Length) break;
            // 键：大小(4) + 命名空间(4, 一般是 mdta) + 键名
            list.Add(Encoding.UTF8.GetString(keys.Slice(pos + 8, (int)size - 8)));
            pos += (int)size;
        }
        return list;
    }

    // ---------------- 值的解析 ----------------

    /// <summary>「2019-06-02T22:12:33+0800」之类。时区写成 +0800 或 +08:00 都认。</summary>
    public static DateTimeOffset? ParseCreationDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        // .NET 的 zzz 要求 +08:00，补上冒号
        var m = Regex.Match(s, @"([+-]\d{2})(\d{2})$");
        if (m.Success) s = s[..m.Index] + m.Groups[1].Value + ":" + m.Groups[2].Value;
        if (s.EndsWith('Z')) s = s[..^1] + "+00:00";
        string[] formats = ["yyyy-MM-ddTHH:mm:sszzz", "yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd HH:mm:sszzz"];
        if (DateTimeOffset.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
            && dto.Year >= 1980)
            return dto;
        return null;
    }

    /// <summary>ISO 6709：「+31.2304+121.4737+010.000/」。</summary>
    public static (double? Lat, double? Lon) ParseIso6709(string? s)
    {
        if (string.IsNullOrEmpty(s)) return (null, null);
        var m = Regex.Match(s, @"^([+-]\d+(?:\.\d+)?)([+-]\d+(?:\.\d+)?)");
        if (!m.Success) return (null, null);
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
            || !double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
            return (null, null);
        if (Math.Abs(lat) > 90 || Math.Abs(lon) > 180 || (lat == 0 && lon == 0)) return (null, null);
        return (lat, lon);
    }

    // ---------------- 盒子遍历 ----------------

    private readonly record struct Box(string Type, long BodyStart, long End);

    private static Box? FindChild(Stream s, long start, long end, string wanted)
    {
        foreach (var b in Children(s, start, end))
            if (b.Type == wanted) return b;
        return null;
    }

    /// <summary>在流的 [start, end) 范围里逐个读盒子头（size=1 是 64 位大小，size=0 表示到范围末尾）。遇到坏数据就停。</summary>
    private static IEnumerable<Box> Children(Stream s, long start, long end)
    {
        var header = new byte[16];
        long pos = start;
        while (pos + 8 <= end)
        {
            s.Position = pos;
            if (s.ReadAtLeast(header.AsSpan(0, 8), 8, throwOnEndOfStream: false) < 8) yield break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.Latin1.GetString(header, 4, 4);
            int headerLen = 8;
            if (size == 1)
            {
                if (s.ReadAtLeast(header.AsSpan(8, 8), 8, throwOnEndOfStream: false) < 8) yield break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerLen = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }
            if (size < headerLen || pos + size > end) yield break;
            yield return new Box(type, pos + headerLen, pos + size);
            pos += size;
        }
    }

    private static byte[]? ReadBody(Stream s, Box box, int max)
    {
        long len = box.End - box.BodyStart;
        if (len > max) return null;
        var body = new byte[len];
        s.Position = box.BodyStart;
        s.ReadExactly(body);
        return body;
    }

    /// <summary>遍历一段内存里的子盒子。类型按 Latin-1 解码（© = 0xA9）。</summary>
    private static List<(string Type, byte[] Body)> Boxes(ReadOnlySpan<byte> data)
    {
        var list = new List<(string, byte[])>();
        int pos = 0;
        while (pos + 8 <= data.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);
            int headerLen = 8;
            if (size == 1)
            {
                if (pos + 16 > data.Length) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data[(pos + 8)..]);
                headerLen = 16;
            }
            else if (size == 0) size = data.Length - pos;
            if (size < headerLen || pos + size > data.Length) break;
            var type = Encoding.Latin1.GetString(data.Slice(pos + 4, 4));
            list.Add((type, data.Slice(pos + headerLen, (int)size - headerLen).ToArray()));
            pos += (int)size;
        }
        return list;
    }
}
