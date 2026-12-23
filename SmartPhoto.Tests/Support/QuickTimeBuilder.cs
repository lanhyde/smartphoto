using System.Buffers.Binary;
using System.Text;

namespace SmartPhoto.Tests.Support;

/// <summary>
/// 拼出最小的 MOV / MP4 文件（只有测试用得到的盒子），结构和 iPhone、安卓手机写的一致。
/// </summary>
public static class QuickTimeBuilder
{
    public const string CidA = "8B1A4C2E-0000-4000-8000-00000000000A";
    public const string CidB = "8B1A4C2E-0000-4000-8000-00000000000B";

    /// <summary>2019-06-02 14:12:33 UTC，以 1904-01-01 为起点的秒数（mvhd 的时间格式）。</summary>
    public const uint Created2019 = 3642451953;

    public static byte[] Box(string type, params byte[][] parts)
    {
        int len = 8 + parts.Sum(p => p.Length);
        var b = new byte[len];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)len);
        Encoding.Latin1.GetBytes(type).CopyTo(b, 4);
        int o = 8;
        foreach (var p in parts) { p.CopyTo(b, o); o += p.Length; }
        return b;
    }

    public static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
    public static byte[] I32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); return b; }
    public static byte[] Utf(string s) => Encoding.UTF8.GetBytes(s);

    private static byte[] KeyEntry(string k)
    {
        var kb = Utf(k);
        var b = new byte[8 + kb.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length);
        "mdta"u8.CopyTo(b.AsSpan(4));
        kb.CopyTo(b, 8);
        return b;
    }

    /// <summary>ilst 的一项：类型是从 1 开始的键序号，值放在 data 盒里（类型 1 = UTF-8）。</summary>
    private static byte[] Item(uint index, string value)
    {
        var x = Box("\0\0\0\0", Box("data", U32(1), U32(0), Utf(value)));
        BinaryPrimitives.WriteUInt32BigEndian(x.AsSpan(4), index);
        return x;
    }

    /// <summary>苹果的 keys + ilst 元数据。fullBox = ISO 式（前面多 4 字节版本/标志）。</summary>
    public static byte[] Meta(IReadOnlyDictionary<string, string> kv, bool fullBox)
    {
        var keys = kv.Keys.ToList();
        var keysBox = Box("keys", [U32(0), U32((uint)keys.Count), .. keys.Select(KeyEntry)]);
        var ilst = Box("ilst", keys.Select((k, i) => Item((uint)i + 1, kv[k])).ToArray());
        var hdlr = Box("hdlr", new byte[8], Utf("mdta"), new byte[12]);
        return fullBox ? Box("meta", U32(0), hdlr, keysBox, ilst) : Box("meta", hdlr, keysBox, ilst);
    }

    public static byte[] Mvhd(uint created1904, uint timescale, uint duration) =>
        Box("mvhd", U32(0), U32(created1904), U32(created1904), U32(timescale), U32(duration), new byte[80]);

    /// <summary>轨道头。rotate90 = iPhone 竖拍写的旋转矩阵（a=d=0）。音频轨宽高为 0。</summary>
    public static byte[] Tkhd(int w, int h, bool rotate90)
    {
        const int one = 0x10000;
        int[] m = rotate90 ? [0, one, 0, -one, 0, 0, 0, 0, 0x40000000] : [one, 0, 0, 0, one, 0, 0, 0, 0x40000000];
        return Box("tkhd", [U32(0), U32(0), U32(0), U32(1), U32(0), U32(0), new byte[8], new byte[8],
            .. m.Select(I32), U32((uint)w << 16), U32((uint)h << 16)]);
    }

    /// <summary>
    /// iPhone 式的 MOV：音频轨 + 1920×1080 视频轨（默认竖拍矩阵）+ 苹果元数据。
    /// 默认 moov 在 mdat 之后（iPhone 的顺序）；视频轨里放一大块采样表，确认解析器不会整块读。
    /// </summary>
    public static byte[] Mov(string? cid = null, int durMs = 3000, bool inUdta = false, bool bigMdat = false,
        bool moovFirst = false, bool rotate = true, string? creation = "2019-06-02T22:12:33+0800",
        string? location = "+31.2304+121.4737+010.000/", uint mvhdCreated = Created2019)
    {
        var kv = new Dictionary<string, string>
        {
            ["com.apple.quicktime.make"] = "Apple",
            ["com.apple.quicktime.model"] = "iPhone XS",
        };
        if (cid is not null) kv["com.apple.quicktime.content.identifier"] = cid;
        if (creation is not null) kv["com.apple.quicktime.creationdate"] = creation;
        if (location is not null) kv["com.apple.quicktime.location.ISO6709"] = location;

        var ftyp = Box("ftyp", Utf("qt  "), U32(0), Utf("qt  "));
        var mdat = Box("mdat", new byte[bigMdat ? 3_000_000 : 1000]);
        var audio = Box("trak", Tkhd(0, 0, false), Box("mdia", new byte[64]));
        var video = Box("trak", Tkhd(1920, 1080, rotate), Box("mdia", Box("minf", Box("stbl", new byte[200_000]))));
        var meta = Meta(kv, fullBox: inUdta);
        var mvhd = Mvhd(mvhdCreated, 600, (uint)(durMs * 600 / 1000));
        var moov = inUdta ? Box("moov", mvhd, audio, video, Box("udta", meta)) : Box("moov", mvhd, audio, video, meta);
        return moovFirst ? [.. ftyp, .. moov, .. mdat] : [.. ftyp, .. mdat, .. moov];
    }

    /// <summary>安卓式的 MP4：只有 mvhd（UTC 时间）+ udta/©xyz 位置，没有苹果元数据。</summary>
    public static byte[] AndroidMp4(int durMs, uint created1904 = 3800000000)
    {
        var xyz = Box("©xyz", [.. new byte[] { 0, 17, 0x15, 0xC7 }, .. Utf("+22.5431+114.0579/")]);
        var moov = Box("moov", Mvhd(created1904, 1000, (uint)durMs), Box("trak", Tkhd(1280, 720, false)), Box("udta", xyz));
        return [.. Box("ftyp", Utf("isom"), U32(0), Utf("isom")), .. moov, .. Box("mdat", new byte[500])];
    }

    /// <summary>不是任何图片格式的几个字节：扫描时读不出元数据，按文件时间兜底入库。</summary>
    public static readonly byte[] JunkJpeg = [0xFF, 0xD8, 0xFF, 0xD9];
}
