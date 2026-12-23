using System.Buffers.Binary;
using System.Text;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests.Support;

/// <summary>
/// 拼一块 iPhone 风格的 EXIF（TIFF 结构）：
///   IFD0：Model、Orientation = 6（竖拍）、指向 Exif 子 IFD；后面链着 IFD1（内嵌缩略图）
///   Exif：DateTimeOriginal、ColorSpace = 65535（Display P3）、PixelXDimension（LONG）、PixelYDimension（SHORT）
/// 再包进最小的 JPEG 或 HEIC 容器里。
/// </summary>
public static class ExifBuilder
{
    public const string Model = "iPhone 12";
    public const string DateTaken = "2019:06:02 22:12:33";

    public static byte[] Tiff(bool littleEndian = true)
    {
        var b = new byte[160];
        void U16(int o, int v) { if (littleEndian) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), (ushort)v); else BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o), (ushort)v); }
        void U32(int o, uint v) { if (littleEndian) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v); else BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v); }
        // type: 2 ASCII, 3 SHORT, 4 LONG
        void Entry(int o, int tag, int type, uint count, uint value)
        {
            U16(o, tag); U16(o + 2, type); U32(o + 4, count);
            if (type == 3 && count == 1) { U16(o + 8, (int)value); U16(o + 10, 0); }
            else U32(o + 8, value);
        }

        b[0] = b[1] = (byte)(littleEndian ? 'I' : 'M');
        U16(2, 42);
        U32(4, 8);

        const int ifd0 = 8, model = 50, exif = 60, date = 114, ifd1 = 134;
        U16(ifd0, 3);
        Entry(ifd0 + 2, 0x0110, 2, (uint)Model.Length + 1, model);
        Entry(ifd0 + 14, 0x0112, 3, 1, 6);
        Entry(ifd0 + 26, 0x8769, 4, 1, exif);
        U32(ifd0 + 38, ifd1);
        Encoding.ASCII.GetBytes(Model).CopyTo(b, model);

        U16(exif, 4);
        Entry(exif + 2, 0x9003, 2, (uint)DateTaken.Length + 1, date);
        Entry(exif + 14, 0xA001, 3, 1, 65535);
        Entry(exif + 26, 0xA002, 4, 1, 4032);
        Entry(exif + 38, 0xA003, 3, 1, 3024);
        U32(exif + 50, 0);
        Encoding.ASCII.GetBytes(DateTaken).CopyTo(b, date);

        U16(ifd1, 1);
        Entry(ifd1 + 2, 0x0103, 3, 1, 6);   // Compression = JPEG（内嵌缩略图）
        U32(ifd1 + 14, 0);
        return b;
    }

    /// <summary>SOI + APP0(JFIF) + APP1(Exif) + EOI：EXIF 不在第一段，检查解析器会跳过别的段。</summary>
    public static byte[] Jpeg(byte[] tiff)
    {
        byte[] app0 = [0xFF, 0xE0, 0x00, 0x10, .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0];
        int len = 2 + 6 + tiff.Length;
        byte[] app1 = [0xFF, 0xE1, (byte)(len >> 8), (byte)len, .. "Exif\0\0"u8, .. tiff];
        return [0xFF, 0xD8, .. app0, .. app1, 0xFF, 0xD9];
    }

    /// <summary>
    /// 最小的 HEIC：ftyp + meta(iinf 里一个 hvc1、一个 Exif 项；iloc 指向 mdat 里的数据) + mdat。
    /// Exif 项的数据 = 4 字节"到 TIFF 头的偏移"（6）+ "Exif\0\0" + TIFF，和 iPhone 一样。
    /// </summary>
    public static byte[] Heic(byte[] tiff, int ilocVersion = 0)
    {
        byte[] exifData = [.. U32(6), .. "Exif\0\0"u8, .. tiff];
        var ftyp = Box("ftyp", Utf("heic"), U32(0), Utf("mif1"), Utf("heic"));

        static byte[] Infe(ushort id, string type) =>
            Box("infe", [2, 0, 0, 0, (byte)(id >> 8), (byte)id, 0, 0, .. Encoding.ASCII.GetBytes(type), 0]);
        var iinf = Box("iinf", [0, 0, 0, 0, 0, 2, .. Infe(1, "hvc1"), .. Infe(2, "Exif")]);

        byte[] Iloc(uint exifOffset)
        {
            // offset_size = 4, length_size = 4, base_offset_size = 0, index_size = 0
            var items = new List<byte>();
            void Item(ushort id, uint off, uint len)
            {
                items.AddRange([(byte)(id >> 8), (byte)id]);
                if (ilocVersion is 1 or 2) items.AddRange([0, 0]);   // construction_method = 0
                items.AddRange([0, 0, 0, 1]);                         // data_reference_index, extent_count = 1
                items.AddRange(U32(off));
                items.AddRange(U32(len));
            }
            Item(1, 0, 0);
            Item(2, exifOffset, (uint)exifData.Length);
            return Box("iloc", [(byte)ilocVersion, 0, 0, 0, 0x44, 0x00, 0, 2, .. items]);
        }

        // 先用占位偏移算出 meta 的长度，再填真实偏移（长度不变）
        var meta = Box("meta", [0, 0, 0, 0, .. Box("hdlr", new byte[8], Utf("pict"), new byte[13]), .. iinf, .. Iloc(0)]);
        uint offset = (uint)(ftyp.Length + meta.Length + 8);
        meta = Box("meta", [0, 0, 0, 0, .. Box("hdlr", new byte[8], Utf("pict"), new byte[13]), .. iinf, .. Iloc(offset)]);
        return [.. ftyp, .. meta, .. Box("mdat", exifData)];
    }
}
