using System.Buffers.Binary;

namespace SmartPhoto.Core.Video;

/// <summary>
/// 把 MP4 的 <c>moov</c>（目录）挪到 <c>mdat</c>（画面和声音数据）前面（docs/design/memory-export.md 第 5 节）：
/// 手机、网页预览不用下载完就能开始放。系统的 MP4 写法（MediaTranscoder）把 moov 写在最后。
/// <para>
/// 做法：顶层的盒子里，moov 放到第一个 mdat 前面，其余照原来的顺序；数据整体往后挪了 moov 那么长，
/// 所以 moov 里每条轨的 <c>stco</c>（32 位）/ <c>co64</c>（64 位）块偏移都加上这个长度。
/// stco 加完超出 32 位（文件接近 4 GB）就不挪（返回 false），原文件照样能放。
/// </para>
/// </summary>
public static class Mp4FastStart
{
    // 里面还有盒子的容器（块偏移表在 moov/trak/mdia/minf/stbl 里）
    private static readonly HashSet<string> s_containers = ["moov", "trak", "mdia", "minf", "stbl"];

    private readonly record struct Box(string Type, long Offset, long Size, int HeaderSize);

    /// <summary>
    /// 把 <paramref name="input"/> 改写成 moov 在前的文件写进 <paramref name="output"/>。
    /// 已经在前面、没有 moov / mdat、或者偏移放不下时不写，返回 false（调用方直接用原文件）。
    /// </summary>
    /// <param name="stamp">顺便写上拍摄时间和位置（剪辑导出的视频，docs/design/video-edit.md 第 7 节）；null = 不动。</param>
    public static bool Rewrite(Stream input, Stream output, CancellationToken ct = default, MovieStamp? stamp = null)
    {
        var top = ReadBoxes(input, 0, input.Length);
        int moovAt = top.FindIndex(b => b.Type == "moov");
        int mdatAt = top.FindIndex(b => b.Type == "mdat");
        if (moovAt < 0 || mdatAt < 0 || moovAt < mdatAt) return false;
        var moovBox = top[moovAt];
        if (moovBox.Size > 64 << 20) return false;   // 目录不会这么大：不是正常的文件，别动

        var moov = new byte[moovBox.Size];
        input.Position = moovBox.Offset;
        input.ReadExactly(moov);
        if (stamp is not null) moov = Stamp(moov, moovBox.HeaderSize, stamp);
        if (!ShiftChunkOffsets(moov, moovBox.HeaderSize, moov.Length, moov.Length)) return false;

        var order = new List<Box>(top.Count);
        for (int i = 0; i < top.Count; i++)
        {
            if (i == moovAt) continue;
            if (i == mdatAt) order.Add(moovBox);
            order.Add(top[i]);
        }
        var buffer = new byte[1 << 20];
        foreach (var b in order)
        {
            ct.ThrowIfCancellationRequested();
            if (b.Type == "moov" && b.Offset == moovBox.Offset) { output.Write(moov); continue; }
            input.Position = b.Offset;
            long left = b.Size;
            while (left > 0)
            {
                ct.ThrowIfCancellationRequested();
                int n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                if (n == 0) throw new EndOfStreamException(L("MP4 文件不完整"));
                output.Write(buffer, 0, n);
                left -= n;
            }
        }
        return true;
    }

    /// <summary>
    /// moov 里写上拍摄时间（mvhd / tkhd / mdhd 的创建、修改时间，UTC）和位置（udta 里的 ©xyz，和 iPhone 一样的写法）。
    /// 加了位置时 moov 变长：返回新的 moov（头里的长度改好了）。
    /// </summary>
    internal static byte[] Stamp(byte[] moov, int headerSize, MovieStamp stamp)
    {
        if (stamp.CreatedUtc is { } created) SetTimes(moov, headerSize, moov.Length, created);
        if (stamp.Latitude is not { } lat || stamp.Longitude is not { } lon) return moov;
        var text = System.Text.Encoding.ASCII.GetBytes(Iso6709(lat, lon));
        int xyzSize = 8 + 4 + text.Length, udtaSize = 8 + xyzSize;
        if (headerSize != 8 || (long)moov.Length + udtaSize > uint.MaxValue) return moov;
        var bigger = new byte[moov.Length + udtaSize];
        moov.CopyTo(bigger, 0);
        var u = bigger.AsSpan(moov.Length);
        BinaryPrimitives.WriteUInt32BigEndian(u, (uint)udtaSize);
        "udta"u8.CopyTo(u[4..]);
        BinaryPrimitives.WriteUInt32BigEndian(u[8..], (uint)xyzSize);
        u[12] = 0xA9; "xyz"u8.CopyTo(u[13..]);
        BinaryPrimitives.WriteUInt16BigEndian(u[16..], (ushort)text.Length);
        BinaryPrimitives.WriteUInt16BigEndian(u[18..], 0x15C7);   // 语言（和 iPhone 写的一样）
        text.CopyTo(u[20..]);
        BinaryPrimitives.WriteUInt32BigEndian(bigger, (uint)bigger.Length);
        return bigger;
    }

    /// <summary>「+35.6895+139.6917/」</summary>
    internal static string Iso6709(double lat, double lon) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{lat:+00.0000;-00.0000}{lon:+000.0000;-000.0000}/");

    private static void SetTimes(byte[] buf, int from, int to, DateTime createdUtc)
    {
        var epoch = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        double secs = (createdUtc.ToUniversalTime() - epoch).TotalSeconds;
        if (secs <= 0 || secs >= uint.MaxValue) return;
        uint v = (uint)secs;
        int pos = from;
        while (pos + 8 <= to)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(buf, pos + 4, 4);
            int header = 8;
            if (size == 1) { size = (long)BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(pos + 8)); header = 16; }
            else if (size == 0) size = to - pos;
            if (size < header || pos + size > to) return;
            int body = pos + header, end = (int)(pos + size);
            if (type is "moov" or "trak" or "mdia") SetTimes(buf, body, end, createdUtc);
            else if (type is "mvhd" or "tkhd" or "mdhd" && body + 20 <= end)
            {
                if (buf[body] == 1)
                {
                    BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(body + 4), v);
                    BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(body + 12), v);
                }
                else
                {
                    BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(body + 4), v);
                    BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(body + 8), v);
                }
            }
            pos = end;
        }
    }

    /// <summary>文件的 moov 在不在 mdat 前面（没有的也算 false）。</summary>
    public static bool IsFastStart(Stream input)
    {
        var top = ReadBoxes(input, 0, input.Length);
        int moovAt = top.FindIndex(b => b.Type == "moov");
        int mdatAt = top.FindIndex(b => b.Type == "mdat");
        return moovAt >= 0 && mdatAt >= 0 && moovAt < mdatAt;
    }

    private static List<Box> ReadBoxes(Stream s, long start, long end)
    {
        var list = new List<Box>();
        Span<byte> h = stackalloc byte[16];
        long pos = start;
        while (pos + 8 <= end)
        {
            s.Position = pos;
            s.ReadExactly(h[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(h);
            string type = System.Text.Encoding.ASCII.GetString(h.Slice(4, 4));
            int header = 8;
            if (size == 1)
            {
                s.ReadExactly(h.Slice(8, 8));
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(h[8..]);
                header = 16;
            }
            else if (size == 0) size = end - pos;   // 一直到文件末尾
            if (size < header || pos + size > end) throw new InvalidDataException(L($"MP4 box {type} 的长度不正确"));
            list.Add(new Box(type, pos, size, header));
            pos += size;
        }
        return list;
    }

    /// <summary>在内存里的 moov（<paramref name="buf"/>）里找 stco / co64，偏移都加上 <paramref name="delta"/>。stco 放不下返回 false。</summary>
    private static bool ShiftChunkOffsets(byte[] buf, int from, int to, long delta)
    {
        int pos = from;
        while (pos + 8 <= to)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(buf, pos + 4, 4);
            int header = 8;
            if (size == 1) { size = (long)BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(pos + 8)); header = 16; }
            else if (size == 0) size = to - pos;
            if (size < header || pos + size > to) throw new InvalidDataException(L($"MP4 box {type} 的长度不正确"));
            int body = pos + header, end = (int)(pos + size);

            if (s_containers.Contains(type))
            {
                if (!ShiftChunkOffsets(buf, body, end, delta)) return false;
            }
            else if (type is "stco" or "co64")
            {
                // 版本和标志 4 字节，条数 4 字节，然后每条 4（stco）或 8（co64）字节
                if (body + 8 > end) throw new InvalidDataException(L($"MP4 box {type} 不完整"));
                uint count = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(body + 4));
                int width = type == "stco" ? 4 : 8;
                if (body + 8 + (long)count * width > end) throw new InvalidDataException(L($"MP4 box {type} 不完整"));
                for (int i = 0; i < count; i++)
                {
                    var at = buf.AsSpan(body + 8 + i * width, width);
                    if (width == 4)
                    {
                        long v = BinaryPrimitives.ReadUInt32BigEndian(at) + delta;
                        if (v > uint.MaxValue) return false;
                        BinaryPrimitives.WriteUInt32BigEndian(at, (uint)v);
                    }
                    else BinaryPrimitives.WriteUInt64BigEndian(at, BinaryPrimitives.ReadUInt64BigEndian(at) + (ulong)delta);
                }
            }
            pos = end;
        }
        return true;
    }
}

/// <summary>写进 MP4 的拍摄时间（UTC）和位置；都可以没有。</summary>
public sealed record MovieStamp(DateTime? CreatedUtc, double? Latitude = null, double? Longitude = null)
{
    /// <param name="takenLocal">拍摄时间（本地时间）。</param>
    /// <param name="removeLocation">导出选项「去掉位置」。</param>
    public static MovieStamp From(DateTime? takenLocal, (double Latitude, double Longitude)? location, bool removeLocation = false) =>
        new(takenLocal is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Local).ToUniversalTime() : null,
            removeLocation ? null : location?.Latitude, removeLocation ? null : location?.Longitude);
}
