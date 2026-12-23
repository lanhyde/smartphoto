using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;

namespace SmartPhoto.Core.Backup;

/// <summary>包里一个文件写在哪里。</summary>
public sealed record ZipWrittenEntry(string Name, long HeaderOffset, long DataOffset, long Size, uint Crc);

/// <summary>源文件在读的时候变了（大小不对、读不了）：这个文件已经从包里撤掉了，包还能接着写。</summary>
public sealed class SourceChangedException(string path, string reason, Exception? inner = null)
    : IOException(L($"{reason}：{path}"), inner)
{
    public string SourcePath { get; } = path;
    public string Reason { get; } = reason;
}

/// <summary>
/// 只存储（不压缩）的 ZIP 写入器（docs/design/backup.md 第 3 节）：Zip64（包、单个文件都可以超过 4 GB）、文件名 UTF-8。
/// 本地头先写大小（打包前就知道），CRC 写完数据后回头补上——和 .NET 往可寻址的流里写的格式一样（第 0 步资源管理器打得开）。
/// 自己写而不用 ZipArchive，是因为要知道每个文件的数据在包里的位置：
///   · 源文件读到一半变了，退回到这个文件的开头接着写别的（ZipArchive 退不回去）；
///   · 写完以后绕过系统缓存从盘上读回来，逐个文件核对 CRC（<see cref="ZipVerifier"/>）。
/// </summary>
public sealed class ZipStoreWriter : IDisposable
{
    private const uint LocalSig = 0x04034b50, CentralSig = 0x02014b50, EndSig = 0x06054b50, End64Sig = 0x06064b50, Locator64Sig = 0x07064b50;
    private const ushort FlagUtf8 = 0x0800;
    private const ushort Zip64Tag = 0x0001;
    private const ushort VersionZip64 = 45, VersionStore = 20;

    private readonly FileStream _out;
    private readonly List<(ZipWrittenEntry Entry, ushort Time, ushort Date, bool Zip64)> _entries = [];
    private readonly byte[] _buffer = new byte[1 << 20];
    private bool _finished;

    public ZipStoreWriter(FileStream output)
    {
        if (!output.CanSeek || !output.CanWrite) throw new ArgumentException(L("需要可写、可定位的文件流"), nameof(output));
        _out = output;
    }

    /// <summary>已经写了多少字节（不含最后的目录）。</summary>
    public long Position => _out.Position;

    public IReadOnlyList<ZipWrittenEntry> Entries => _entries.Select(e => e.Entry).ToList();

    /// <summary>
    /// 把一个文件原样写进包。<paramref name="expectedSize"/> 是打包前看到的大小：读到的不一样时，把这个文件从包里撤掉
    /// （截回到它的开头），抛 <see cref="SourceChangedException"/>。取消时抛 <see cref="OperationCanceledException"/>，包不能再用。
    /// </summary>
    public ZipWrittenEntry AddFile(string name, string sourcePath, long expectedSize, DateTime modifiedUtc,
        Action<long>? progress = null, CancellationToken ct = default)
    {
        long start = _out.Position;
        try
        {
            using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                1, FileOptions.SequentialScan);
            if (input.Length != expectedSize) throw new SourceChangedException(sourcePath, L("文件大小已改变"));
            return Add(name, expectedSize, modifiedUtc, start, crc =>
            {
                long left = expectedSize;
                while (left > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = input.Read(_buffer, 0, (int)Math.Min(_buffer.Length, left));
                    if (n <= 0) throw new SourceChangedException(sourcePath, L("文件长度变短"));
                    _out.Write(_buffer, 0, n);
                    crc.Append(_buffer.AsSpan(0, n));
                    left -= n;
                    progress?.Invoke(n);
                }
            });
        }
        catch (SourceChangedException) { Rewind(start); throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 读源文件出错（被删、没权限、网盘离线）：撤掉这个文件；写包出错（盘满、拔了）就不是源文件的问题，往上抛
            if (!SourceProblem(ex, sourcePath)) throw;
            Rewind(start);
            throw new SourceChangedException(sourcePath, ex is FileNotFoundException or DirectoryNotFoundException ? L("文件已丢失") : L("无法读取"), ex);
        }
    }

    /// <summary>写一段内存里的数据（清单、读我.txt）。</summary>
    public ZipWrittenEntry AddBytes(string name, ReadOnlySpan<byte> data, DateTime modifiedUtc)
    {
        var copy = data.ToArray();
        return Add(name, copy.Length, modifiedUtc, _out.Position, crc => { _out.Write(copy); crc.Append(copy); });
    }

    private ZipWrittenEntry Add(string name, long size, DateTime modifiedUtc, long start, Action<Crc32> writeData)
    {
        if (_finished) throw new InvalidOperationException(L("包已写入完成"));
        var nameBytes = Encoding.UTF8.GetBytes(name.Replace('\\', '/'));
        if (nameBytes.Length > ushort.MaxValue) throw new ArgumentException(L("文件名过长"), nameof(name));
        var (time, date) = DosTime(modifiedUtc);
        bool zip64 = size >= uint.MaxValue;

        // 本地头：CRC 先写 0，数据写完回来补
        Span<byte> h = stackalloc byte[30];
        BinaryPrimitives.WriteUInt32LittleEndian(h, LocalSig);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], zip64 ? VersionZip64 : VersionStore);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], FlagUtf8);
        BinaryPrimitives.WriteUInt16LittleEndian(h[8..], 0);   // 只存储
        BinaryPrimitives.WriteUInt16LittleEndian(h[10..], time);
        BinaryPrimitives.WriteUInt16LittleEndian(h[12..], date);
        BinaryPrimitives.WriteUInt32LittleEndian(h[14..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(h[18..], zip64 ? uint.MaxValue : (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(h[22..], zip64 ? uint.MaxValue : (uint)size);
        BinaryPrimitives.WriteUInt16LittleEndian(h[26..], (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(h[28..], (ushort)(zip64 ? 20 : 0));
        _out.Write(h);
        _out.Write(nameBytes);
        if (zip64)
        {
            Span<byte> x = stackalloc byte[20];
            BinaryPrimitives.WriteUInt16LittleEndian(x, Zip64Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(x[2..], 16);
            BinaryPrimitives.WriteInt64LittleEndian(x[4..], size);
            BinaryPrimitives.WriteInt64LittleEndian(x[12..], size);
            _out.Write(x);
        }
        long dataOffset = _out.Position;
        var crc = new Crc32();
        writeData(crc);
        uint value = crc.GetCurrentHashAsUInt32();
        long end = _out.Position;
        if (end - dataOffset != size) throw new InvalidOperationException(L("写入的长度有误"));
        _out.Position = start + 14;
        Span<byte> c = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(c, value);
        _out.Write(c);
        _out.Position = end;

        var entry = new ZipWrittenEntry(name, start, dataOffset, size, value);
        _entries.Add((entry, time, date, zip64));
        return entry;
    }

    private void Rewind(long start)
    {
        _out.SetLength(start);
        _out.Position = start;
    }

    private static bool SourceProblem(Exception ex, string sourcePath) =>
        ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException
        || (ex is IOException && ex.Message.Contains(Path.GetFileName(sourcePath), StringComparison.OrdinalIgnoreCase))
        || (ex is IOException io && io.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) or unchecked((int)0x8007016A));   // 被占用 / 锁定 / 网盘文件取不到

    /// <summary>写中央目录和结尾，包写完。</summary>
    public void Finish()
    {
        if (_finished) return;
        _finished = true;
        long cdStart = _out.Position;
        // 缓冲区放在循环外面：stackalloc 在循环里每次都占新的栈，几万个文件会把栈撑爆
        Span<byte> h = stackalloc byte[46];
        Span<byte> extra = stackalloc byte[4 + 24];
        foreach (var (e, time, date, zip64Size) in _entries)
        {
            var nameBytes = Encoding.UTF8.GetBytes(e.Name.Replace('\\', '/'));
            bool bigOffset = e.HeaderOffset >= uint.MaxValue;
            int extraLen = (zip64Size ? 16 : 0) + (bigOffset ? 8 : 0);
            BinaryPrimitives.WriteUInt32LittleEndian(h, CentralSig);
            BinaryPrimitives.WriteUInt16LittleEndian(h[4..], VersionZip64);   // 生成的版本：4.5，MS-DOS
            BinaryPrimitives.WriteUInt16LittleEndian(h[6..], zip64Size || bigOffset ? VersionZip64 : VersionStore);
            BinaryPrimitives.WriteUInt16LittleEndian(h[8..], FlagUtf8);
            BinaryPrimitives.WriteUInt16LittleEndian(h[10..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(h[12..], time);
            BinaryPrimitives.WriteUInt16LittleEndian(h[14..], date);
            BinaryPrimitives.WriteUInt32LittleEndian(h[16..], e.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(h[20..], zip64Size ? uint.MaxValue : (uint)e.Size);
            BinaryPrimitives.WriteUInt32LittleEndian(h[24..], zip64Size ? uint.MaxValue : (uint)e.Size);
            BinaryPrimitives.WriteUInt16LittleEndian(h[28..], (ushort)nameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(h[30..], (ushort)(extraLen == 0 ? 0 : extraLen + 4));
            BinaryPrimitives.WriteUInt16LittleEndian(h[32..], 0);   // 注释
            BinaryPrimitives.WriteUInt16LittleEndian(h[34..], 0);   // 磁盘号
            BinaryPrimitives.WriteUInt16LittleEndian(h[36..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(h[38..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(h[42..], bigOffset ? uint.MaxValue : (uint)e.HeaderOffset);
            _out.Write(h);
            _out.Write(nameBytes);
            if (extraLen > 0)
            {
                var x = extra[..(4 + extraLen)];
                BinaryPrimitives.WriteUInt16LittleEndian(x, Zip64Tag);
                BinaryPrimitives.WriteUInt16LittleEndian(x[2..], (ushort)extraLen);
                int o = 4;
                if (zip64Size)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(x[o..], e.Size); o += 8;
                    BinaryPrimitives.WriteInt64LittleEndian(x[o..], e.Size); o += 8;
                }
                if (bigOffset) BinaryPrimitives.WriteInt64LittleEndian(x[o..], e.HeaderOffset);
                _out.Write(x);
            }
        }
        long cdEnd = _out.Position, cdSize = cdEnd - cdStart;
        int count = _entries.Count;
        bool zip64End = count >= ushort.MaxValue || cdStart >= uint.MaxValue || cdSize >= uint.MaxValue;
        if (zip64End)
        {
            Span<byte> e64 = stackalloc byte[56];
            BinaryPrimitives.WriteUInt32LittleEndian(e64, End64Sig);
            BinaryPrimitives.WriteInt64LittleEndian(e64[4..], 44);
            BinaryPrimitives.WriteUInt16LittleEndian(e64[12..], VersionZip64);
            BinaryPrimitives.WriteUInt16LittleEndian(e64[14..], VersionZip64);
            BinaryPrimitives.WriteUInt32LittleEndian(e64[16..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(e64[20..], 0);
            BinaryPrimitives.WriteInt64LittleEndian(e64[24..], count);
            BinaryPrimitives.WriteInt64LittleEndian(e64[32..], count);
            BinaryPrimitives.WriteInt64LittleEndian(e64[40..], cdSize);
            BinaryPrimitives.WriteInt64LittleEndian(e64[48..], cdStart);
            _out.Write(e64);
            Span<byte> loc = stackalloc byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(loc, Locator64Sig);
            BinaryPrimitives.WriteUInt32LittleEndian(loc[4..], 0);
            BinaryPrimitives.WriteInt64LittleEndian(loc[8..], cdEnd);
            BinaryPrimitives.WriteUInt32LittleEndian(loc[16..], 1);
            _out.Write(loc);
        }
        Span<byte> end = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, EndSig);
        BinaryPrimitives.WriteUInt16LittleEndian(end[4..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(end[6..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], zip64End ? ushort.MaxValue : (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], zip64End ? ushort.MaxValue : (ushort)count);
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], zip64End ? uint.MaxValue : (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(end[16..], zip64End ? uint.MaxValue : (uint)cdStart);
        BinaryPrimitives.WriteUInt16LittleEndian(end[20..], 0);
        _out.Write(end);
        _out.Flush(flushToDisk: true);
    }

    /// <summary>这个文件写进包要多少额外字节（本地头 + 目录 + Zip64），分包时估算用。</summary>
    public static long Overhead(string name, long size) =>
        30 + 46 + 2L * Encoding.UTF8.GetByteCount(name) + (size >= uint.MaxValue ? 40 : 0) + 12;

    /// <summary>ZIP 的 MS-DOS 时间（本地时间，2 秒精度，1980–2107）。</summary>
    private static (ushort Time, ushort Date) DosTime(DateTime utc)
    {
        var t = utc.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime() : utc.ToLocalTime();
        if (t.Year < 1980) t = new DateTime(1980, 1, 1);
        if (t.Year > 2107) t = new DateTime(2107, 12, 31, 23, 59, 58);
        return ((ushort)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2)), (ushort)(((t.Year - 1980) << 9) | (t.Month << 5) | t.Day));
    }

    public void Dispose() => _out.Dispose();
}

/// <summary>
/// 写完的包从盘上读回来核对（第 0 步：刚写完马上读，读到的是内存里的缓存，等于没核对）。
/// Windows 上用不经过系统缓存的方式读（FILE_FLAG_NO_BUFFERING：缓冲区、读的位置和长度都要按扇区对齐）。
/// </summary>
public static class ZipVerifier
{
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private const int Chunk = 1 << 20;   // 1 MB，扇区大小（512 / 4096）的整数倍

    /// <summary>返回 CRC 对不上的文件名；全对时空。<paramref name="expectedLength"/> 是包应该有多大。</summary>
    public static List<string> Verify(string path, IReadOnlyList<ZipWrittenEntry> entries, long expectedLength,
        Action<long>? progress = null, CancellationToken ct = default)
    {
        var bad = new List<string>();
        var sorted = entries.Where(e => e.Size > 0).OrderBy(e => e.DataOffset).ToList();
        using var handle = OpenUnbuffered(path);
        long length = RandomAccess.GetLength(handle);
        if (length != expectedLength) { bad.Add(L($"(包的大小有误：{length} / {expectedLength})")); return bad; }

        // 对齐的缓冲区：多分配 4 KB，从对齐的地方开始用
        var raw = GC.AllocateArray<byte>(Chunk + 4096, pinned: true);
        long addr = Marshal.UnsafeAddrOfPinnedArrayElement(raw, 0);
        int align = (int)((4096 - addr % 4096) % 4096);
        var buf = raw.AsMemory(align, Chunk);

        int i = 0;
        Crc32? crc = null;
        for (long pos = 0; pos < length && i < sorted.Count; pos += Chunk)
        {
            ct.ThrowIfCancellationRequested();
            // 跳过整块都不属于任何文件数据的地方（很少：只有头）
            int n = RandomAccess.Read(handle, buf.Span, pos);
            if (n <= 0) break;
            progress?.Invoke(n);
            long chunkEnd = pos + n;
            while (i < sorted.Count)
            {
                var e = sorted[i];
                long s = Math.Max(e.DataOffset, pos), t = Math.Min(e.DataOffset + e.Size, chunkEnd);
                if (s >= chunkEnd) break;
                crc ??= new Crc32();
                if (t > s) crc.Append(buf.Span[(int)(s - pos)..(int)(t - pos)]);
                if (e.DataOffset + e.Size <= chunkEnd)
                {
                    if (crc.GetCurrentHashAsUInt32() != e.Crc) bad.Add(e.Name);
                    crc = null;
                    i++;
                }
                else break;
            }
        }
        for (; i < sorted.Count; i++) bad.Add(sorted[i].Name);   // 读不到的
        return bad;
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle OpenUnbuffered(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try { return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering); }
            catch (IOException) { }   // 有的网络盘不支持，退回普通读
        }
        return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
    }
}
