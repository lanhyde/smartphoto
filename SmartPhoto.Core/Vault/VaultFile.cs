using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SmartPhoto.Core.Vault;

public enum VaultFileKind : byte { Photo = 0, LiveVideo = 1, Thumbnail = 2, Index = 3 }

/// <summary>
/// 保险库里的加密文件 .spv（docs/design/private-album.md 2.3）：
/// <code>
/// "SPV1" | 版本 1 | 类型 | 0 0                                        头 8 字节
/// 文件密钥：nonce 12 + 密文 32 + tag 16（用 DEK 包，AAD = 头 + 保险库 id）
/// 信息块：u32 长度 + 密文 + tag（文件密钥，nonce = FF 00 00 00 + 0…，AAD = "meta" + 头）
/// 内容块：u32 明文长度 + 密文 + tag（文件密钥，nonce = 00 00 00 00 + 块序号，AAD = 头 + 是否最后一块）
/// </code>
/// 每个文件有自己的随机密钥，所以块序号当 nonce 是安全的。最后一块一定标着「最后」（内容为空时也有一块空的），
/// 截断、调换、改字节都会在 GCM 校验时发现。
/// </summary>
public static class VaultFile
{
    public const int ChunkSize = 1 << 20;
    private const int TagSize = 16, NonceSize = 12, HeadSize = 8;
    private const int MaxMetaBytes = 64 * 1024 * 1024;
    private static readonly byte[] s_magic = "SPV1"u8.ToArray();
    private const byte Version = 1;

    /// <summary>
    /// 加密 <paramref name="plain"/> 写到 <paramref name="output"/>。返回明文的 SHA-256（大写十六进制）和长度。
    /// </summary>
    public static async Task<(string Sha256, long Length)> WriteAsync(Stream plain, Stream output, VaultFileKind kind,
        ReadOnlyMemory<byte> dek, string vaultId, ReadOnlyMemory<byte> meta, CancellationToken ct)
    {
        var head = Head(kind);
        var fileKey = VaultKeys.NewKey();
        try
        {
            var wrapped = VaultKeys.Wrap(dek.Span, fileKey, KeyAad(head, vaultId));
            await output.WriteAsync(head, ct);
            await output.WriteAsync(wrapped.Nonce, ct);
            await output.WriteAsync(wrapped.Ciphertext, ct);
            await output.WriteAsync(wrapped.Tag, ct);

            using var gcm = new AesGcm(fileKey, TagSize);
            await WriteBlockAsync(output, gcm, MetaNonce(), meta, MetaAad(head), ct);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[ChunkSize];
            var next = new byte[ChunkSize];
            int n = await FillAsync(plain, buf, ct);
            long index = 0, total = 0;
            while (true)
            {
                // 先读下一块，才知道这一块是不是最后一块
                int m = n == ChunkSize ? await FillAsync(plain, next, ct) : 0;
                bool final = m == 0;
                sha.AppendData(buf, 0, n);
                total += n;
                await WriteBlockAsync(output, gcm, ChunkNonce(index++), buf.AsMemory(0, n), ChunkAad(head, final), ct);
                if (final) break;
                (buf, next) = (next, buf);
                n = m;
            }
            CryptographicOperations.ZeroMemory(buf);
            CryptographicOperations.ZeroMemory(next);
            return (Convert.ToHexString(sha.GetHashAndReset()), total);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    /// <summary>读出类型和信息块（不解内容）。</summary>
    public static async Task<(VaultFileKind Kind, byte[] Meta)> ReadMetaAsync(Stream input, ReadOnlyMemory<byte> dek, string vaultId, CancellationToken ct)
    {
        var (kind, fileKey, meta) = await ReadHeaderAsync(input, dek, vaultId, ct);
        CryptographicOperations.ZeroMemory(fileKey);
        return (kind, meta);
    }

    /// <summary>
    /// 解密整个文件写到 <paramref name="output"/>（null = 只核对）。返回类型、信息块、明文 SHA-256 和长度。
    /// 坏了、被改过、截断、密钥不对都抛 <see cref="VaultCryptoException"/>；已经写出去的部分由调用方丢掉。
    /// </summary>
    public static async Task<(VaultFileKind Kind, byte[] Meta, string Sha256, long Length)> DecryptAsync(
        Stream input, Stream? output, ReadOnlyMemory<byte> dek, string vaultId, CancellationToken ct)
    {
        var (kind, fileKey, meta) = await ReadHeaderAsync(input, dek, vaultId, ct);
        try
        {
            var head = Head(kind);
            using var gcm = new AesGcm(fileKey, TagSize);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long index = 0, total = 0;
            var lenBuf = new byte[4];
            var tag = new byte[TagSize];
            var cipher = new byte[ChunkSize];
            var plain = new byte[ChunkSize];
            while (true)
            {
                if (await FillAsync(input, lenBuf, ct) != 4) throw new VaultCryptoException(L("文件不完整（缺少最后一个块）"));
                int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (len < 0 || len > ChunkSize) throw new VaultCryptoException(L("文件已损坏（块长度不正确）"));
                if (await FillAsync(input, cipher.AsMemory(0, len), ct) != len || await FillAsync(input, tag, ct) != TagSize)
                    throw new VaultCryptoException(L("文件不完整"));
                var nonce = ChunkNonce(index++);
                // 先按「不是最后一块」试，不对再按「最后一块」试：两种 AAD 只有一种能过
                bool final;
                if (TryDecrypt(gcm, nonce, cipher.AsSpan(0, len), tag, plain.AsSpan(0, len), ChunkAad(head, false))) final = false;
                else if (TryDecrypt(gcm, nonce, cipher.AsSpan(0, len), tag, plain.AsSpan(0, len), ChunkAad(head, true))) final = true;
                else throw new VaultCryptoException(L("文件已损坏或被修改"));
                sha.AppendData(plain, 0, len);
                total += len;
                if (output is not null) await output.WriteAsync(plain.AsMemory(0, len), ct);
                if (final)
                {
                    if (await FillAsync(input, lenBuf.AsMemory(0, 1), ct) != 0) throw new VaultCryptoException(L("文件末尾有多余数据"));
                    break;
                }
            }
            CryptographicOperations.ZeroMemory(plain);
            return (kind, meta, Convert.ToHexString(sha.GetHashAndReset()), total);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    /// <summary>
    /// 打开按块解密的只读流（放视频用，<see cref="VaultReadStream"/>）。<paramref name="input"/> 要能跳着读；流关闭时一起关。
    /// 类型不是 <paramref name="expected"/>、坏了、密钥不对都抛 <see cref="VaultCryptoException"/>（这时 <paramref name="input"/> 由调用方关）。
    /// </summary>
    public static async Task<VaultReadStream> OpenReadStreamAsync(Stream input, ReadOnlyMemory<byte> dek, string vaultId,
        VaultFileKind expected, CancellationToken ct)
    {
        if (!input.CanSeek) throw new ArgumentException(L("需要支持随机访问的流"), nameof(input));
        var (kind, fileKey, _) = await ReadHeaderAsync(input, dek, vaultId, ct);
        try
        {
            if (kind != expected) throw new VaultCryptoException(L("文件类型不正确"));
            return new VaultReadStream(input, fileKey, Head(kind), input.Position);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(fileKey);
            throw;
        }
    }

    private static async Task<(VaultFileKind Kind, byte[] FileKey, byte[] Meta)> ReadHeaderAsync(
        Stream input, ReadOnlyMemory<byte> dek, string vaultId, CancellationToken ct)
    {
        var head = new byte[HeadSize];
        if (await FillAsync(input, head, ct) != HeadSize || !head.AsSpan(0, 4).SequenceEqual(s_magic))
            throw new VaultCryptoException(L("不是保险库文件"));
        if (head[4] != Version) throw new VaultCryptoException(L("保险库文件由新版本的 SmartPhoto 写入"));
        var kind = (VaultFileKind)head[5];
        if (!Enum.IsDefined(kind) || head[6] != 0 || head[7] != 0) throw new VaultCryptoException(L("保险库文件已损坏"));

        var nonce = new byte[NonceSize];
        var key = new byte[VaultKeys.KeySize];
        var tag = new byte[TagSize];
        if (await FillAsync(input, nonce, ct) != NonceSize || await FillAsync(input, key, ct) != key.Length
            || await FillAsync(input, tag, ct) != TagSize)
            throw new VaultCryptoException(L("文件不完整"));
        var fileKey = VaultKeys.Unwrap(dek.Span, new WrappedKey(nonce, key, tag), KeyAad(head, vaultId))
                      ?? throw new VaultCryptoException(L("文件已损坏，或不属于此保险库"));

        try
        {
            var lenBuf = new byte[4];
            if (await FillAsync(input, lenBuf, ct) != 4) throw new VaultCryptoException(L("文件不完整"));
            int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (len < 0 || len > MaxMetaBytes) throw new VaultCryptoException(L("文件已损坏（信息块长度不正确）"));
            var cipher = new byte[len];
            if (await FillAsync(input, cipher, ct) != len || await FillAsync(input, tag, ct) != TagSize)
                throw new VaultCryptoException(L("文件不完整"));
            var meta = new byte[len];
            using var gcm = new AesGcm(fileKey, TagSize);
            if (!TryDecrypt(gcm, MetaNonce(), cipher, tag, meta, MetaAad(head))) throw new VaultCryptoException(L("文件已损坏或被修改"));
            return (kind, fileKey, meta);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(fileKey);
            throw;
        }
    }

    private static async Task WriteBlockAsync(Stream output, AesGcm gcm, byte[] nonce, ReadOnlyMemory<byte> plain, byte[] aad, CancellationToken ct)
    {
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        gcm.Encrypt(nonce, plain.Span, cipher, tag, aad);
        var len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, plain.Length);
        await output.WriteAsync(len, ct);
        await output.WriteAsync(cipher, ct);
        await output.WriteAsync(tag, ct);
    }

    private static bool TryDecrypt(AesGcm gcm, byte[] nonce, ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> tag, Span<byte> plain, byte[] aad)
    {
        try
        {
            gcm.Decrypt(nonce, cipher, tag, plain, aad);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            plain.Clear();
            return false;
        }
    }

    private static byte[] Head(VaultFileKind kind) => [.. s_magic, Version, (byte)kind, 0, 0];

    private static byte[] KeyAad(byte[] head, string vaultId) => [.. head, .. Encoding.UTF8.GetBytes(vaultId)];

    private static byte[] MetaAad(byte[] head) => [.. "meta"u8, .. head];

    private static byte[] ChunkAad(byte[] head, bool final) => [.. head, final ? (byte)1 : (byte)0];

    private static byte[] MetaNonce()
    {
        var n = new byte[NonceSize];
        n[0] = 0xFF;
        return n;
    }

    private static byte[] ChunkNonce(long index)
    {
        var n = new byte[NonceSize];
        BinaryPrimitives.WriteInt64BigEndian(n.AsSpan(4), index);
        return n;
    }

    /// <summary>尽量读满（流可能一次只给一点）；返回实际读到的字节数。</summary>
    private static async Task<int> FillAsync(Stream s, Memory<byte> buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf[total..], ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
