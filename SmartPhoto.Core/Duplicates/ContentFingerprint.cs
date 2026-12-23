using System.Security.Cryptography;

namespace SmartPhoto.Core.Duplicates;

/// <summary>
/// 「完全相同」用的文件比较（式样书 docs/design/duplicates.md 3.2）。
/// 分组时只读快速指纹：文件头、中间、结尾各 64 KB 的 SHA-256（第 0 步：机械硬盘上整文件 500 秒，快速指纹 71 秒，结果一样）。
/// 快速指纹理论上可能撞，所以合并前用 <see cref="SameContentAsync"/> 把要移走的和保留的完整比较一次。
/// </summary>
public static class ContentFingerprint
{
    public const int ChunkSize = 64 * 1024;

    /// <summary>算快速指纹。文件不到 3 块时有重叠的部分会读两次，结果一样稳定。</summary>
    public static async Task<byte[]> ComputeAsync(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            ChunkSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
        long size = fs.Length;
        var buffer = new byte[3 * ChunkSize];
        int n = 0;
        foreach (long offset in new[] { 0L, Math.Max(0, size / 2 - ChunkSize / 2), Math.Max(0, size - ChunkSize) })
        {
            fs.Position = offset;
            n += await fs.ReadAtLeastAsync(buffer.AsMemory(n, ChunkSize), ChunkSize, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        }
        // 把大小也放进去：只有大小相同的文件才会拿指纹比，但这样指纹单独拿出来也不会误认
        Span<byte> sizeBytes = stackalloc byte[8];
        BitConverter.TryWriteBytes(sizeBytes, size);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(sizeBytes);
        sha.AppendData(buffer, 0, n);
        return sha.GetHashAndReset();
    }

    /// <summary>两个文件内容是否完全一样（逐字节比较；大小不同直接返回 false）。</summary>
    public static async Task<bool> SameContentAsync(string pathA, string pathB, CancellationToken ct = default)
    {
        const int block = 1 << 20;
        await using var a = new FileStream(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, block, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var b = new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, block, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (a.Length != b.Length) return false;
        var ba = new byte[block];
        var bb = new byte[block];
        while (true)
        {
            int na = await a.ReadAtLeastAsync(ba, block, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            int nb = await b.ReadAtLeastAsync(bb, block, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (na != nb || !ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb))) return false;
            if (na < block) return true;
        }
    }
}
