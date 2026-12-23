using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace SmartPhoto.Core.Cutout;

/// <summary>
/// 抠出来的图写成文件和剪贴板的格式（docs/design/subject-cutout.md 第 5、6 节）：
/// 透明 PNG（只有 IHDR、sRGB、IDAT、IEND，不带 GPS、相机信息）、带透明度的 CF_DIBV5、拷贝文件用的 DROPFILES。
/// </summary>
public static class CutoutEncoding
{
    /// <summary>RGBA 8 位 PNG（直通透明度）。每行用 Sub 过滤（照片类的图压得比不过滤小不少）。</summary>
    public static byte[] Png(CutoutBitmap c, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, c.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), c.Height);
        ihdr[8] = 8; ihdr[9] = 6;   // 8 位，RGBA
        Chunk(ms, "IHDR", ihdr);
        Chunk(ms, "sRGB", [0]);     // 感知意图
        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, level, leaveOpen: true))
            {
                int stride = c.Width * 4;
                var row = new byte[stride + 1];
                row[0] = 1;   // Sub
                for (int y = 0; y < c.Height; y++)
                {
                    int o = y * stride;
                    for (int x = 0; x < c.Width; x++)
                    {
                        int s = o + x * 4, d = 1 + x * 4;
                        byte r = c.Bgra[s + 2], g = c.Bgra[s + 1], b = c.Bgra[s], a = c.Bgra[s + 3];
                        if (x == 0) { row[d] = r; row[d + 1] = g; row[d + 2] = b; row[d + 3] = a; continue; }
                        int p = s - 4;
                        row[d] = (byte)(r - c.Bgra[p + 2]); row[d + 1] = (byte)(g - c.Bgra[p + 1]);
                        row[d + 2] = (byte)(b - c.Bgra[p]); row[d + 3] = (byte)(a - c.Bgra[p + 3]);
                    }
                    z.Write(row);
                }
            }
            Chunk(ms, "IDAT", raw.GetBuffer().AsSpan(0, (int)raw.Length));
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void Chunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(head, data.Length);
        Encoding.ASCII.GetBytes(type, head[4..]);
        s.Write(head);
        s.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFF, head[4..]), data) ^ 0xFFFFFFFF;
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        s.Write(tail);
    }

    private static readonly uint[] s_crcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    /// <summary>PNG 的 CRC-32（不含最后取反）。</summary>
    internal static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data) crc = s_crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    public const int DibV5HeaderSize = 124;

    /// <summary>
    /// CF_DIBV5：BITMAPV5HEADER（32 位、BI_BITFIELDS、带透明度通道的掩码、sRGB）+ 从下往上的像素（BGRA，直通透明度）。
    /// </summary>
    public static byte[] DibV5(CutoutBitmap c)
    {
        int stride = c.Width * 4;
        var d = new byte[DibV5HeaderSize + stride * c.Height];
        var h = d.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(h, DibV5HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(h[4..], c.Width);
        BinaryPrimitives.WriteInt32LittleEndian(h[8..], c.Height);        // 正数 = 从下往上
        BinaryPrimitives.WriteInt16LittleEndian(h[12..], 1);              // planes
        BinaryPrimitives.WriteInt16LittleEndian(h[14..], 32);             // 位数
        BinaryPrimitives.WriteInt32LittleEndian(h[16..], 3);              // BI_BITFIELDS
        BinaryPrimitives.WriteInt32LittleEndian(h[20..], stride * c.Height);
        BinaryPrimitives.WriteInt32LittleEndian(h[24..], 3780);           // 96 dpi
        BinaryPrimitives.WriteInt32LittleEndian(h[28..], 3780);
        BinaryPrimitives.WriteUInt32LittleEndian(h[40..], 0x00FF0000);    // R
        BinaryPrimitives.WriteUInt32LittleEndian(h[44..], 0x0000FF00);    // G
        BinaryPrimitives.WriteUInt32LittleEndian(h[48..], 0x000000FF);    // B
        BinaryPrimitives.WriteUInt32LittleEndian(h[52..], 0xFF000000);    // A
        BinaryPrimitives.WriteUInt32LittleEndian(h[56..], 0x73524742);    // LCS_sRGB
        BinaryPrimitives.WriteInt32LittleEndian(h[108..], 4);             // LCS_GM_IMAGES
        for (int y = 0; y < c.Height; y++)
            Array.Copy(c.Bgra, y * stride, d, DibV5HeaderSize + (c.Height - 1 - y) * stride, stride);
        return d;
    }

    /// <summary>CF_HDROP 的内容：DROPFILES（宽字符）+ 每个路径以 0 结尾 + 最后再一个 0。</summary>
    public static byte[] DropFiles(IEnumerable<string> paths)
    {
        var sb = new StringBuilder();
        foreach (var p in paths) sb.Append(p).Append('\0');
        sb.Append('\0');
        var names = Encoding.Unicode.GetBytes(sb.ToString());
        var d = new byte[20 + names.Length];
        BinaryPrimitives.WriteInt32LittleEndian(d, 20);       // pFiles
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(16), 1);   // fWide
        names.CopyTo(d, 20);
        return d;
    }
}
