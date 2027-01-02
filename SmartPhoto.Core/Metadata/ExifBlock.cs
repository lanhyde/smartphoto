using System.Buffers.Binary;
using System.Text;

namespace SmartPhoto.Core.Metadata;

/// <summary>
/// 导出编辑后的照片时保留 EXIF：把原图里整块 EXIF（TIFF 结构）原样搬到新 JPEG 的 APP1 里，
/// 只改几处已经不对的字段：
///   - Orientation 改成 1（像素已经转正了，否则看图软件会再转一次）；
///   - PixelXDimension / PixelYDimension 改成新尺寸；
///   - ColorSpace 改成 sRGB（渲染时已经转到 sRGB；iPhone 原来写的是 Uncalibrated = Display P3）；
///   - 去掉 IFD1（内嵌的小缩略图还是未编辑的样子）。
/// 拍摄时间、相机、镜头、曝光参数、GPS、MakerNote 等全部保留。
/// 原图来源：JPEG 的 APP1 "Exif"；HEIC 里类型为 Exif 的 item。其它格式返回 null（不带 EXIF 导出）。
///
/// 用户改过拍摄时间或位置时（docs/design/date-location.md 3.6），<see cref="ApplyOverrides"/> 再把它们写进去：
/// 要加条目时，把那个 IFD 整个复制到末尾（换上 / 加上条目），再改指向它的指针；原来的数据都不挪，其它偏移都不用改。
/// </summary>
public static class ExifBlock
{
    private const ushort TagOrientation = 0x0112;
    private const ushort TagExifIfd = 0x8769;
    private const ushort TagColorSpace = 0xA001;
    private const ushort TagPixelX = 0xA002;
    private const ushort TagPixelY = 0xA003;
    private static readonly byte[] s_exifHeader = "Exif\0\0"u8.ToArray();

    /// <summary>读原图的 EXIF（TIFF 头开始的字节）。读不到返回 null，不抛异常。</summary>
    public static byte[]? ReadTiff(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8) return FromJpeg(bytes);
            if (bytes.Length > 12 && Encoding.ASCII.GetString(bytes, 4, 4) == "ftyp") return FromHeif(bytes);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    public static byte[]? FromJpeg(ReadOnlySpan<byte> jpeg)
    {
        int pos = 2;
        while (pos + 4 <= jpeg.Length && jpeg[pos] == 0xFF)
        {
            byte marker = jpeg[pos + 1];
            if (marker == 0xD8 || marker is >= 0xD0 and <= 0xD7 || marker == 0x01) { pos += 2; continue; }
            if (marker == 0xDA || marker == 0xD9) break;   // 图像数据开始，后面不会再有 APP 段
            int len = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(pos + 2)..]);
            if (len < 2 || pos + 2 + len > jpeg.Length) break;
            var seg = jpeg.Slice(pos + 4, len - 2);
            if (marker == 0xE1 && seg.Length > 6 && seg[..6].SequenceEqual(s_exifHeader))
                return seg[6..].ToArray();
            pos += 2 + len;
        }
        return null;
    }

    /// <summary>
    /// HEIF：meta → iinf 里找 item_type = 'Exif' 的 item，再按 iloc 找到它的数据。
    /// 数据开头 4 字节是到 TIFF 头的偏移（通常是 6，跳过 "Exif\0\0"）。
    /// </summary>
    public static byte[]? FromHeif(byte[] file)
    {
        if (FindBox(file, 0, file.Length, "meta") is not { } meta) return null;
        int body = meta.Start + 4;   // meta 是 FullBox
        uint? exifId = null;
        (int Start, int End)? iloc = null;
        foreach (var b in Boxes(file, body, meta.End))
        {
            if (b.Type == "iinf") exifId = FindExifItem(file, b.Start, b.End);
            else if (b.Type == "iloc") iloc = (b.Start, b.End);
        }
        if (exifId is null || iloc is null) return null;
        if (FindItemExtent(file, iloc.Value.Start, iloc.Value.End, exifId.Value) is not { } ext) return null;
        if (ext.Offset + ext.Length > file.Length || ext.Length < 4) return null;

        var data = file.AsSpan((int)ext.Offset, (int)ext.Length);
        int tiffOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(data);
        if (4 + tiffOffset >= data.Length) return null;
        var tiff = data[(4 + tiffOffset)..];
        return IsTiff(tiff) ? tiff.ToArray() : null;
    }

    private static uint? FindExifItem(byte[] f, int start, int end)
    {
        int version = f[start];
        int pos = start + 4 + (version == 0 ? 2 : 4);   // 版本/标志 + entry_count
        foreach (var e in Boxes(f, pos, end))
        {
            if (e.Type != "infe") continue;
            int v = f[e.Start];
            if (v < 2) continue;
            int p = e.Start + 4;
            uint id = v == 2 ? BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(p)) : BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(p));
            p += v == 2 ? 2 : 4;
            p += 2;   // item_protection_index
            if (Encoding.ASCII.GetString(f, p, 4) == "Exif") return id;
        }
        return null;
    }

    private static (long Offset, long Length)? FindItemExtent(byte[] f, int start, int end, uint wanted)
    {
        int version = f[start];
        int p = start + 4;
        int offsetSize = f[p] >> 4, lengthSize = f[p] & 0xF, baseOffsetSize = f[p + 1] >> 4;
        int indexSize = version is 1 or 2 ? f[p + 1] & 0xF : 0;
        p += 2;
        uint count = version < 2 ? Read(f, ref p, 2) : Read(f, ref p, 4);
        for (uint i = 0; i < count && p < end; i++)
        {
            uint id = version < 2 ? Read(f, ref p, 2) : Read(f, ref p, 4);
            if (version is 1 or 2) p += 2;   // construction_method（只支持 0 = 文件偏移）
            p += 2;                          // data_reference_index
            long baseOffset = Read(f, ref p, baseOffsetSize);
            int extents = (int)Read(f, ref p, 2);
            long firstOffset = 0, total = 0;
            for (int x = 0; x < extents; x++)
            {
                if (indexSize > 0) Read(f, ref p, indexSize);
                long off = Read(f, ref p, offsetSize);
                long len = Read(f, ref p, lengthSize);
                if (x == 0) firstOffset = off;
                total += len;
            }
            // Exif 一般只有一段；多段时假设它们首尾相连
            if (id == wanted) return (baseOffset + firstOffset, total);
        }
        return null;
    }

    private static uint Read(byte[] f, ref int p, int size)
    {
        uint v = size switch
        {
            0 => 0,
            2 => BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(p)),
            4 => BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(p)),
            8 => (uint)BinaryPrimitives.ReadUInt64BigEndian(f.AsSpan(p)),
            _ => throw new FormatException(L("iloc 字段长度无效")),
        };
        p += size;
        return v;
    }

    private readonly record struct BoxRange(string Type, int Start, int End);

    private static BoxRange? FindBox(byte[] f, int start, int end, string type)
    {
        foreach (var b in Boxes(f, start, end)) if (b.Type == type) return b;
        return null;
    }

    private static IEnumerable<BoxRange> Boxes(byte[] f, int start, int end)
    {
        int pos = start;
        while (pos + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(pos));
            int header = 8;
            if (size == 1) { size = (long)BinaryPrimitives.ReadUInt64BigEndian(f.AsSpan(pos + 8)); header = 16; }
            else if (size == 0) size = end - pos;
            if (size < header || pos + size > end) yield break;
            yield return new BoxRange(Encoding.ASCII.GetString(f, pos + 4, 4), pos + header, (int)(pos + size));
            pos += (int)size;
        }
    }

    // ---------------- 修改 ----------------

    private static bool IsTiff(ReadOnlySpan<byte> t) =>
        t.Length >= 8 && ((t[0] == 'I' && t[1] == 'I' && t[2] == 42 && t[3] == 0) || (t[0] == 'M' && t[1] == 'M' && t[2] == 0 && t[3] == 42));

    /// <summary>返回修改过的副本（见类说明）。结构不认识时返回 null。</summary>
    public static byte[]? Patch(byte[] tiff, int width, int height)
    {
        if (!IsTiff(tiff)) return null;
        var t = (byte[])tiff.Clone();
        bool le = t[0] == 'I';
        try
        {
            int ifd0 = (int)U32(t, 4, le);
            int n = U16(t, ifd0, le);
            int exifIfd = -1;
            for (int i = 0; i < n; i++)
            {
                int e = ifd0 + 2 + i * 12;
                ushort tag = U16(t, e, le);
                if (tag == TagOrientation) SetValue(t, e, 1, le);
                else if (tag == TagExifIfd) exifIfd = (int)U32(t, e + 8, le);
            }
            // IFD0 之后的"下一个 IFD"指针置 0：去掉 IFD1（内嵌缩略图）。
            // 缩略图是没编辑过的样子（裁掉的部分还在），只断开不够：字节还在文件里，先清零
            int ifd1 = (int)U32(t, ifd0 + 2 + n * 12, le);
            if (ifd1 >= 8 && ifd1 + 2 <= t.Length) ZeroIfd(t, ifd1, le);
            W32(t, ifd0 + 2 + n * 12, 0, le);

            if (exifIfd > 0 && exifIfd + 2 <= t.Length)
            {
                int m = U16(t, exifIfd, le);
                for (int i = 0; i < m; i++)
                {
                    int e = exifIfd + 2 + i * 12;
                    switch (U16(t, e, le))
                    {
                        case TagColorSpace: SetValue(t, e, 1, le); break;
                        case TagPixelX: SetValue(t, e, (uint)width, le); break;
                        case TagPixelY: SetValue(t, e, (uint)height, le); break;
                    }
                }
            }
            return t;
        }
        catch (ArgumentOutOfRangeException) { return null; }
        catch (IndexOutOfRangeException) { return null; }
    }

    /// <summary>
    /// 一个 JPEG 段最多放 65,533 字节；超过时整块 EXIF 就写不进去。安卓手机常把一张大预览图放在 IFD1 里，
    /// EXIF 接近这个上限，再加上改过的时间就放不下了。<see cref="Patch"/> 已经断开了 IFD1，
    /// 这里把 IFD0、Exif、GPS、Interop 都不再指向的末尾部分（IFD1 和它的预览图）切掉。
    /// 不认识的结构（SubIFDs、未知的数据类型、越界的偏移）时原样返回。
    /// </summary>
    public static byte[] TrimUnreferencedTail(byte[] tiff)
    {
        if (!IsTiff(tiff)) return tiff;
        bool le = tiff[0] == 'I';
        try
        {
            int end = 8;
            if (!VisitIfd(tiff, (int)U32(tiff, 4, le), le, depth: 0, ref end)) return tiff;
            return end < tiff.Length ? tiff[..end] : tiff;
        }
        catch (ArgumentOutOfRangeException) { return tiff; }
        catch (IndexOutOfRangeException) { return tiff; }
    }

    /// <summary>记下一个 IFD（含条目放在外面的值、Exif / GPS / Interop 子 IFD）用到的最远位置。不认识时 false。</summary>
    private static bool VisitIfd(byte[] t, int ifd, bool le, int depth, ref int end)
    {
        if (depth > 2 || ifd < 8 || ifd + 2 > t.Length) return false;
        int n = U16(t, ifd, le);
        int ifdEnd = ifd + 2 + n * 12 + 4;
        if (ifdEnd > t.Length) return false;
        end = Math.Max(end, ifdEnd);
        for (int i = 0; i < n; i++)
        {
            int e = ifd + 2 + i * 12;
            ushort tag = U16(t, e, le);
            if (tag == 0x014A) return false;   // SubIFDs：结构不在我们认识的范围里
            int unit = U16(t, e + 2, le) switch
            {
                1 or 2 or 6 or 7 => 1,
                3 or 8 => 2,
                4 or 9 or 11 or 13 => 4,
                5 or 10 or 12 => 8,
                _ => 0,
            };
            if (unit == 0) return false;
            long size = (long)U32(t, e + 4, le) * unit;
            if (size > 4)
            {
                long off = U32(t, e + 8, le);
                if (off + size > t.Length) return false;
                end = Math.Max(end, (int)(off + size));
            }
            if ((tag is TagExifIfd or TagGpsIfd or 0xA005) && !VisitIfd(t, (int)U32(t, e + 8, le), le, depth + 1, ref end))
                return false;
        }
        return true;
    }

    // ---------------- 改过的拍摄时间和位置 ----------------

    private const ushort TagDateTime = 0x0132;
    private const ushort TagGpsIfd = 0x8825;
    private const ushort TagDateTimeOriginal = 0x9003;
    private const ushort TagDateTimeDigitized = 0x9004;
    private const ushort TagOffsetTime = 0x9010, TagOffsetTimeOriginal = 0x9011, TagOffsetTimeDigitized = 0x9012;

    /// <summary>没有 EXIF 的原图要写时间或位置时，从这个空的 TIFF（只有一个空的 IFD0）开始。</summary>
    public static byte[] Empty() => [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>
    /// 写进改过的拍摄时间（DateTimeOriginal、DateTimeDigitized、DateTime；去掉时区偏移的条目，因为改过的时间不一定还在那个时区）
    /// 和位置（换成只有经纬度的新 GPS IFD；<see cref="ExifOverrides.RemoveLocation"/> 时去掉 GPS）。返回新的副本；结构不认识时 null。
    /// </summary>
    public static byte[]? ApplyOverrides(byte[] tiff, ExifOverrides overrides)
    {
        if (!IsTiff(tiff)) return null;
        if (!overrides.HasChanges) return tiff;
        try
        {
            // 换掉或去掉的值先清零：只是不再指向它们的话，原来的位置、时间还留在文件的字节里
            var t = (byte[])tiff.Clone();
            bool le = t[0] == 'I';
            int ifd0Old = (int)U32(t, 4, le);
            if ((overrides.RemoveLocation || overrides.Location is not null) && FindEntry(t, ifd0Old, TagGpsIfd, le) is { } g
                && (int)U32(t, g + 8, le) is var gpsIfd and >= 8 && gpsIfd + 2 <= t.Length)
                ZeroIfd(t, gpsIfd, le);
            if (overrides.TakenAt is not null)
            {
                ZeroEntries(t, ifd0Old, le, [TagDateTime]);
                if (FindEntry(t, ifd0Old, TagExifIfd, le) is { } x && (int)U32(t, x + 8, le) is var exifOld and >= 8 && exifOld + 2 <= t.Length)
                    ZeroEntries(t, exifOld, le, [TagDateTimeOriginal, TagDateTimeDigitized, TagOffsetTime, TagOffsetTimeOriginal, TagOffsetTimeDigitized]);
            }
            return ApplyOverridesTo(t, overrides);
        }
        catch (ArgumentOutOfRangeException) { return null; }
        catch (IndexOutOfRangeException) { return null; }
    }

    private static byte[]? ApplyOverridesTo(byte[] tiff, ExifOverrides overrides)
    {
        var w = new TiffWriter(tiff);
        try
        {
            int ifd0 = (int)w.U32(4);
            var add0 = new Dictionary<ushort, byte[]>();
            var drop0 = new List<ushort>();

            if (overrides.TakenAt is { } taken)
            {
                var text = Encoding.ASCII.GetBytes(taken.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "\0");
                int exif = w.FindValue(ifd0, TagExifIfd) is uint e && e > 0 && e + 2 <= w.Length ? (int)e : w.Append(EmptyIfd());
                int newExif = w.RewriteIfd(exif,
                    new() { [TagDateTimeOriginal] = w.Entry(TagDateTimeOriginal, 2, text), [TagDateTimeDigitized] = w.Entry(TagDateTimeDigitized, 2, text) },
                    [TagOffsetTime, TagOffsetTimeOriginal, TagOffsetTimeDigitized]);
                add0[TagExifIfd] = w.LongEntry(TagExifIfd, (uint)newExif);
                add0[TagDateTime] = w.Entry(TagDateTime, 2, text);
            }

            if (overrides.RemoveLocation) drop0.Add(TagGpsIfd);
            else if (overrides.Location is { } loc)
            {
                int gps = w.RewriteIfd(w.Append(EmptyIfd()), new()
                {
                    [0x0000] = w.Entry(0x0000, 1, [2, 3, 0, 0]),   // GPSVersionID 2.3.0.0
                    [0x0001] = w.Entry(0x0001, 2, [(byte)(loc.Latitude >= 0 ? 'N' : 'S'), 0]),
                    [0x0002] = w.Entry(0x0002, 5, w.DegreesRational(loc.Latitude), count: 3),
                    [0x0003] = w.Entry(0x0003, 2, [(byte)(loc.Longitude >= 0 ? 'E' : 'W'), 0]),
                    [0x0004] = w.Entry(0x0004, 5, w.DegreesRational(loc.Longitude), count: 3),
                }, []);
                add0[TagGpsIfd] = w.LongEntry(TagGpsIfd, (uint)gps);
            }

            w.W32(4, (uint)w.RewriteIfd(ifd0, add0, drop0));
            return w.ToArray();
        }
        catch (ArgumentOutOfRangeException) { return null; }
        catch (IndexOutOfRangeException) { return null; }
    }

    // ---------------- 去掉相机和设备信息（docs/design/export-share.md 第 4 节） ----------------

    /// <summary>IFD0 里算「设备信息」的：品牌、型号、软件、拍摄者、主机。</summary>
    private static readonly ushort[] s_deviceTags0 = [0x010F, 0x0110, 0x0131, 0x013B, 0x013C];

    /// <summary>Exif IFD 里算「设备信息」的：MakerNote、相机主人、机身序列号、镜头参数 / 品牌 / 型号 / 序列号。</summary>
    private static readonly ushort[] s_deviceTagsExif = [0x927C, 0xA430, 0xA431, 0xA432, 0xA433, 0xA434, 0xA435];

    /// <summary>
    /// 去掉相机和设备信息（品牌型号、镜头、序列号、MakerNote 等），拍摄时间和曝光参数保留。
    /// 去掉的值清零后再断开，文件里不留痕迹。返回新的副本；结构不认识时 null。
    /// </summary>
    public static byte[]? RemoveDeviceInfo(byte[] tiff) => RemoveTags(tiff, s_deviceTags0, s_deviceTagsExif);

    /// <summary>
    /// 只去掉 MakerNote（iPhone 的里面有实况照片的配对编号）。返回新的副本；结构不认识时 null。
    /// </summary>
    public static byte[]? RemoveMakerNote(byte[] tiff) => RemoveTags(tiff, [], [0x927C]);

    private static byte[]? RemoveTags(byte[] tiff, ushort[] tags0, ushort[] tagsExif)
    {
        if (!IsTiff(tiff)) return null;
        try
        {
            var t = (byte[])tiff.Clone();
            bool le = t[0] == 'I';
            int ifd0 = (int)U32(t, 4, le);
            ZeroEntries(t, ifd0, le, tags0);
            int exif = FindEntry(t, ifd0, TagExifIfd, le) is { } x ? (int)U32(t, x + 8, le) : 0;
            if (exif >= 8 && exif + 2 <= t.Length) ZeroEntries(t, exif, le, tagsExif);
            else exif = 0;

            var w = new TiffWriter(t);
            var add0 = new Dictionary<ushort, byte[]>();
            if (exif > 0) add0[TagExifIfd] = w.LongEntry(TagExifIfd, (uint)w.RewriteIfd(exif, [], tagsExif));
            w.W32(4, (uint)w.RewriteIfd(ifd0, add0, tags0));
            return w.ToArray();
        }
        catch (ArgumentOutOfRangeException) { return null; }
        catch (IndexOutOfRangeException) { return null; }
    }

    // ---------------- 清零 ----------------

    private static int UnitSize(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 or 13 => 4,
        5 or 10 or 12 => 8,
        _ => 0,
    };

    /// <summary>这个 IFD 里 tag 的条目位置；没有时 null。</summary>
    private static int? FindEntry(byte[] t, int ifd, ushort tag, bool le)
    {
        if (ifd < 8 || ifd + 2 > t.Length) return null;
        int n = U16(t, ifd, le);
        for (int i = 0; i < n; i++)
        {
            int e = ifd + 2 + i * 12;
            if (e + 12 > t.Length) return null;
            if (U16(t, e, le) == tag) return e;
        }
        return null;
    }

    /// <summary>把一个条目的值清零（值在条目里的清条目里的 4 字节，放在外面的清那一段）。</summary>
    private static void ZeroEntryValue(byte[] t, int e, bool le)
    {
        long size = (long)U32(t, e + 4, le) * UnitSize(U16(t, e + 2, le));
        if (size <= 4) { Array.Clear(t, e + 8, 4); return; }
        long off = U32(t, e + 8, le);
        if (off >= 8 && off + size <= t.Length) Array.Clear(t, (int)off, (int)size);
    }

    private static void ZeroEntries(byte[] t, int ifd, bool le, IReadOnlyCollection<ushort> tags)
    {
        foreach (var tag in tags)
            if (FindEntry(t, ifd, tag, le) is { } e) ZeroEntryValue(t, e, le);
    }

    /// <summary>整个 IFD 清零：每个条目的值、内嵌缩略图（JPEGInterchangeFormat + 长度）、IFD 表本身。</summary>
    private static void ZeroIfd(byte[] t, int ifd, bool le)
    {
        int n = U16(t, ifd, le);
        int end = ifd + 2 + n * 12 + 4;
        if (end > t.Length) return;
        if (FindEntry(t, ifd, 0x0201, le) is { } jpg && FindEntry(t, ifd, 0x0202, le) is { } len)
        {
            long off = U32(t, jpg + 8, le), size = U32(t, len + 8, le);
            if (off >= 8 && size > 0 && off + size <= t.Length) Array.Clear(t, (int)off, (int)size);
        }
        for (int i = 0; i < n; i++) ZeroEntryValue(t, ifd + 2 + i * 12, le);
        Array.Clear(t, ifd, end - ifd);
    }

    /// <summary>空的 IFD：条目数 0 + 下一个 IFD 0（全是 0，和字节序无关）。</summary>
    private static byte[] EmptyIfd() => new byte[6];

    /// <summary>在 TIFF 末尾追加数据、重写 IFD 用的小工具（字节序跟着原数据）。</summary>
    private sealed class TiffWriter(byte[] initial)
    {
        private readonly List<byte> _b = [.. initial];
        public bool LittleEndian { get; } = initial[0] == 'I';
        public int Length => _b.Count;

        public ushort U16(int o) => LittleEndian ? (ushort)(_b[o] | _b[o + 1] << 8) : (ushort)(_b[o] << 8 | _b[o + 1]);
        public uint U32(int o) => LittleEndian
            ? (uint)(_b[o] | _b[o + 1] << 8 | _b[o + 2] << 16 | _b[o + 3] << 24)
            : (uint)(_b[o] << 24 | _b[o + 1] << 16 | _b[o + 2] << 8 | _b[o + 3]);
        public void W32(int o, uint v) { var x = Bytes32(v); for (int i = 0; i < 4; i++) _b[o + i] = x[i]; }
        private byte[] Bytes16(ushort v) => LittleEndian ? [(byte)v, (byte)(v >> 8)] : [(byte)(v >> 8), (byte)v];
        private byte[] Bytes32(uint v) => LittleEndian
            ? [(byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24)]
            : [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];

        public byte[] ToArray() => [.. _b];

        /// <summary>追加到末尾（按 2 字节对齐），返回偏移。</summary>
        public int Append(byte[] data)
        {
            if (_b.Count % 2 == 1) _b.Add(0);
            int off = _b.Count;
            _b.AddRange(data);
            return off;
        }

        /// <summary>IFD 里一个条目的 4 字节值（子 IFD 指针）；没有这个条目时 null。</summary>
        public uint? FindValue(int ifd, ushort tag)
        {
            int n = U16(ifd);
            for (int i = 0; i < n; i++)
            {
                int e = ifd + 2 + i * 12;
                if (U16(e) == tag) return U32(e + 8);
            }
            return null;
        }

        /// <summary>做一个条目：值不超过 4 字节放在条目里，否则追加到末尾、条目里放偏移。count 默认是字节数（ASCII、BYTE 用）。</summary>
        public byte[] Entry(ushort tag, ushort type, byte[] value, int? count = null)
        {
            var e = new List<byte>(12);
            e.AddRange(Bytes16(tag));
            e.AddRange(Bytes16(type));
            e.AddRange(Bytes32((uint)(count ?? value.Length)));
            if (value.Length <= 4)
            {
                e.AddRange(value);
                while (e.Count < 12) e.Add(0);
            }
            else e.AddRange(Bytes32((uint)Append(value)));
            return [.. e];
        }

        public byte[] LongEntry(ushort tag, uint value) => [.. Bytes16(tag), .. Bytes16(4), .. Bytes32(1), .. Bytes32(value)];

        /// <summary>度 → 三个 RATIONAL（度/1、分/1、秒×10000/10000），精确到 1/10000 秒（约 3 毫米）。</summary>
        public byte[] DegreesRational(double degrees)
        {
            long total = (long)Math.Round(Math.Abs(degrees) * 3600 * 10000);
            uint d = (uint)(total / 36_000_000), m = (uint)(total / 600_000 % 60), sec = (uint)(total % 600_000);
            return [.. Bytes32(d), .. Bytes32(1), .. Bytes32(m), .. Bytes32(1), .. Bytes32(sec), .. Bytes32(10000)];
        }

        /// <summary>把 IFD 复制到末尾：换上 / 加上 <paramref name="set"/> 里的条目，去掉 <paramref name="drop"/>，按 tag 排好。返回新偏移。</summary>
        public int RewriteIfd(int ifd, Dictionary<ushort, byte[]> set, IReadOnlyCollection<ushort> drop)
        {
            int n = U16(ifd);
            var entries = new SortedDictionary<ushort, byte[]>();
            for (int i = 0; i < n; i++)
            {
                int e = ifd + 2 + i * 12;
                entries[U16(e)] = _b.GetRange(e, 12).ToArray();
            }
            uint next = U32(ifd + 2 + n * 12);
            foreach (var t in drop) entries.Remove(t);
            foreach (var (t, e) in set) entries[t] = e;
            var body = new List<byte>(2 + entries.Count * 12 + 4);
            body.AddRange(Bytes16((ushort)entries.Count));
            foreach (var e in entries.Values) body.AddRange(e);
            body.AddRange(Bytes32(next));
            return Append([.. body]);
        }
    }

    /// <summary>改一个 SHORT 或 LONG 类型、只有一个值的条目（值就在条目里）。</summary>
    private static void SetValue(byte[] t, int entry, uint value, bool le)
    {
        ushort type = U16(t, entry + 2, le);
        if (U32(t, entry + 4, le) != 1) return;
        if (type == 3) { W16(t, entry + 8, (ushort)Math.Min(value, ushort.MaxValue), le); W16(t, entry + 10, 0, le); }
        else if (type == 4) W32(t, entry + 8, value, le);
    }

    /// <summary>把 EXIF 作为 APP1 段插到 JPEG 的 SOI 之后。EXIF 超过一个段的上限（64 KB）时原样返回。</summary>
    public static byte[] InsertIntoJpeg(byte[] jpeg, byte[] tiff)
    {
        int segLen = 2 + s_exifHeader.Length + tiff.Length;
        if (segLen > ushort.MaxValue || jpeg.Length < 2 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return jpeg;
        var result = new byte[jpeg.Length + 2 + segLen];
        result[0] = 0xFF; result[1] = 0xD8;
        result[2] = 0xFF; result[3] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4), (ushort)segLen);
        s_exifHeader.CopyTo(result, 6);
        tiff.CopyTo(result, 6 + s_exifHeader.Length);
        jpeg.AsSpan(2).CopyTo(result.AsSpan(4 + segLen));
        return result;
    }

    private static ushort U16(byte[] t, int o, bool le) =>
        le ? BinaryPrimitives.ReadUInt16LittleEndian(t.AsSpan(o, 2)) : BinaryPrimitives.ReadUInt16BigEndian(t.AsSpan(o, 2));
    private static uint U32(byte[] t, int o, bool le) =>
        le ? BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan(o, 4)) : BinaryPrimitives.ReadUInt32BigEndian(t.AsSpan(o, 4));
    private static void W16(byte[] t, int o, ushort v, bool le)
    {
        if (le) BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(o, 2), v); else BinaryPrimitives.WriteUInt16BigEndian(t.AsSpan(o, 2), v);
    }
    private static void W32(byte[] t, int o, uint v, bool le)
    {
        if (le) BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(o, 4), v); else BinaryPrimitives.WriteUInt32BigEndian(t.AsSpan(o, 4), v);
    }
}
