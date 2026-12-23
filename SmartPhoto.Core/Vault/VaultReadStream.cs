using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SmartPhoto.Core.Vault;

/// <summary>
/// 按块解密的只读流（docs/design/private-album.md 2.3「流式加解密」）：放保险库里的视频时只解正在读的那一块（1 MiB），
/// 不用整个解密进内存。可以跳着读（拖进度条）。
/// <para>
/// 每一块都用 GCM 校验，块序号就是 nonce（调换顺序过不了），只有最后一块按「最后」校验、其余按「不是最后」校验
/// （截断、拼接都过不了）。整个文件的 SHA-256 这里核对不了（要读完整个文件）；块级的校验已经能发现任何改动。
/// </para>
/// 解出来的字节只在一块大小的缓冲里，换块、关闭时清零；文件密钥关闭时清零。读的时候加锁（播放器可能在别的线程读）。
/// </summary>
public sealed class VaultReadStream : Stream
{
    private const int TagSize = 16;
    private const int RecordSize = 4 + VaultFile.ChunkSize + TagSize;

    private readonly Stream _input;
    private readonly AesGcm _gcm;
    private readonly byte[] _fileKey;
    private readonly byte[] _head;
    private readonly long _contentStart;
    private readonly long _chunks;
    private readonly long _length;
    private readonly object _lock = new();
    private readonly byte[] _cipher = new byte[VaultFile.ChunkSize];
    private readonly byte[] _plain = new byte[VaultFile.ChunkSize];
    private readonly byte[] _tag = new byte[TagSize];
    private long _cachedChunk = -1;
    private int _cachedLength;
    private long _position;
    private bool _disposed;

    internal VaultReadStream(Stream input, byte[] fileKey, byte[] head, long contentStart)
    {
        _input = input;
        _fileKey = fileKey;
        _head = head;
        _contentStart = contentStart;
        _gcm = new AesGcm(fileKey, TagSize);

        long content = input.Length - contentStart;
        if (content < 4 + TagSize) throw new VaultCryptoException(L("文件不完整（缺少最后一个块）"));
        _chunks = (content + RecordSize - 1) / RecordSize;
        // 最后一块的长度在它的开头；文件长度要正好对上（多了、少了都是坏的）
        long lastAt = contentStart + (_chunks - 1) * RecordSize;
        int lastLen = ReadLength(lastAt);
        if (lastAt + 4 + lastLen + TagSize != input.Length) throw new VaultCryptoException(L("文件已损坏（长度不匹配）"));
        _length = (_chunks - 1) * VaultFile.ChunkSize + lastLen;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (target < 0) throw new IOException(L("无法定位到开头之前"));
        lock (_lock) _position = target;
        return target;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int total = 0;
            while (buffer.Length > 0 && _position < _length)
            {
                long chunk = _position / VaultFile.ChunkSize;
                Load(chunk);
                int at = (int)(_position - chunk * VaultFile.ChunkSize);
                int n = Math.Min(buffer.Length, _cachedLength - at);
                _plain.AsSpan(at, n).CopyTo(buffer);
                buffer = buffer[n..];
                _position += n;
                total += n;
            }
            return total;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        Task.Run(() => Read(buffer, offset, count), ct);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        new(Task.Run(() => Read(buffer.Span), ct));

    /// <summary>解密第 <paramref name="chunk"/> 块到缓冲里（已经在里面就不用）。</summary>
    private void Load(long chunk)
    {
        if (_cachedChunk == chunk) return;
        CryptographicOperations.ZeroMemory(_plain);
        _cachedChunk = -1;
        long at = _contentStart + chunk * RecordSize;
        int len = ReadLength(at);
        bool final = chunk == _chunks - 1;
        if (!final && len != VaultFile.ChunkSize) throw new VaultCryptoException(L("文件已损坏（块长度不正确）"));
        ReadExactly(at + 4, _cipher.AsSpan(0, len));
        ReadExactly(at + 4 + len, _tag);
        var nonce = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), chunk);
        byte[] aad = [.. _head, final ? (byte)1 : (byte)0];
        try
        {
            _gcm.Decrypt(nonce, _cipher.AsSpan(0, len), _tag, _plain.AsSpan(0, len), aad);
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(_plain);
            throw new VaultCryptoException(L("文件已损坏或被修改"));
        }
        _cachedChunk = chunk;
        _cachedLength = len;
    }

    private int ReadLength(long at)
    {
        Span<byte> buf = stackalloc byte[4];
        ReadExactly(at, buf);
        int len = BinaryPrimitives.ReadInt32LittleEndian(buf);
        if (len < 0 || len > VaultFile.ChunkSize) throw new VaultCryptoException(L("文件已损坏（块长度不正确）"));
        return len;
    }

    private void ReadExactly(long at, Span<byte> buf)
    {
        _input.Position = at;
        int total = 0;
        while (total < buf.Length)
        {
            int n = _input.Read(buf[total..]);
            if (n == 0) throw new VaultCryptoException(L("文件不完整"));
            total += n;
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        lock (_lock)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                CryptographicOperations.ZeroMemory(_plain);
                CryptographicOperations.ZeroMemory(_cipher);
                CryptographicOperations.ZeroMemory(_fileKey);
                _gcm.Dispose();
                _input.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
