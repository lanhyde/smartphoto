using System.Security.Cryptography;
using System.Text;
using SmartPhoto.Core.Vault;

namespace SmartPhoto.Tests;

/// <summary>保险库视频的按块解密流（docs/design/private-album.md 2.3）：跳着读、各种长度、改过 / 截断 / 拼接都发现。</summary>
public sealed class VaultReadStreamTests
{
    private static readonly byte[] s_dek = RandomNumberGenerator.GetBytes(32);
    private const string Id = "0123456789abcdef0123456789abcdef";
    private const int Chunk = VaultFile.ChunkSize;

    private static async Task<byte[]> EncryptAsync(byte[] plain, VaultFileKind kind = VaultFileKind.LiveVideo)
    {
        using var output = new MemoryStream();
        await VaultFile.WriteAsync(new MemoryStream(plain), output, kind, s_dek, Id, "{}"u8.ToArray(), CancellationToken.None);
        return output.ToArray();
    }

    private static Task<VaultReadStream> OpenAsync(byte[] file, VaultFileKind kind = VaultFileKind.LiveVideo) =>
        VaultFile.OpenReadStreamAsync(new MemoryStream(file), s_dek, Id, kind, CancellationToken.None);

    private static byte[] Plain(int length)
    {
        var b = new byte[length];
        new Random(length).NextBytes(b);
        return b;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Chunk - 1)]
    [InlineData(Chunk)]                 // 正好一块：最后一块是满的
    [InlineData(Chunk + 1)]
    [InlineData(3 * Chunk + 12345)]
    public async Task ReadsWholeContent(int length)
    {
        var plain = Plain(length);
        await using var s = await OpenAsync(await EncryptAsync(plain));
        Assert.Equal(length, s.Length);
        var read = new MemoryStream();
        await s.CopyToAsync(read, 70_000);
        Assert.Equal(plain, read.ToArray());
        Assert.Equal(0, s.Read(new byte[10]));   // 读完了
    }

    [Fact]
    public async Task SeeksAnywhere_ReadsAcrossChunkBoundaries()
    {
        var plain = Plain(3 * Chunk + 500);
        await using var s = await OpenAsync(await EncryptAsync(plain));
        var rng = new Random(7);
        foreach (long at in new long[] { 2 * Chunk + 3, 0, Chunk - 10, 3 * Chunk + 499, 5, Chunk })
        {
            s.Position = at;
            var buf = new byte[Math.Min(3000, (int)(plain.Length - at))];
            int n = 0;
            while (n < buf.Length) n += s.Read(buf, n, buf.Length - n);
            Assert.Equal(plain.AsSpan((int)at, buf.Length).ToArray(), buf);
        }
        s.Seek(-10, SeekOrigin.End);
        Assert.Equal(10, s.Read(new byte[20]));
        s.Position = plain.Length + 100;          // 跳过了结尾：读不到东西
        Assert.Equal(0, s.Read(new byte[5]));
        Assert.Throws<IOException>(() => s.Seek(-1, SeekOrigin.Begin));
    }

    [Fact]
    public async Task TamperedTruncatedOrSpliced_Throws()
    {
        var file = await EncryptAsync(Plain(2 * Chunk + 100));

        // 改了中间一块的一个字节：读到那一块时发现
        var tampered = (byte[])file.Clone();
        tampered[file.Length - 100 - Chunk] ^= 1;
        await using (var s = await OpenAsync(tampered))
        {
            Assert.Equal(10, s.Read(new byte[10]));   // 第一块没事
            s.Position = Chunk + 5;
            Assert.Throws<VaultCryptoException>(() => s.Read(new byte[10]));
        }

        // 截掉最后一块（剩下的最后一块标着「不是最后」）：打开时长度对得上，读到时发现
        var truncated = file[..(file.Length - (4 + 100 + 16))];
        await using (var s = await OpenAsync(truncated))
        {
            s.Position = Chunk + 1;
            Assert.Throws<VaultCryptoException>(() => s.Read(new byte[10]));
        }

        // 截掉半块、最后多了东西：打开时就发现
        await Assert.ThrowsAsync<VaultCryptoException>(() => OpenAsync(file[..(file.Length - 50)]));
        await Assert.ThrowsAsync<VaultCryptoException>(() => OpenAsync([.. file, 1, 2, 3]));

        // 类型不对、密钥不对
        await Assert.ThrowsAsync<VaultCryptoException>(() => OpenAsync(file, VaultFileKind.Photo));
        await Assert.ThrowsAsync<VaultCryptoException>(() =>
            VaultFile.OpenReadStreamAsync(new MemoryStream(file), RandomNumberGenerator.GetBytes(32), Id, VaultFileKind.LiveVideo, CancellationToken.None));
    }

    [Fact]
    public async Task Disposed_CannotRead()
    {
        var s = await OpenAsync(await EncryptAsync(Encoding.UTF8.GetBytes("hello")));
        s.Dispose();
        Assert.Throws<ObjectDisposedException>(() => s.Read(new byte[1]));
        s.Dispose();   // 关两次没事
    }
}
