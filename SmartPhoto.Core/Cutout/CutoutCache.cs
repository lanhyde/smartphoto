using System.Security.Cryptography;
using System.Text;

namespace SmartPhoto.Core.Cutout;

/// <summary>
/// 找到的主体的缓存（docs/design/subject-cutout.md 第 7 节）：<c>&lt;照片路径的哈希&gt;_&lt;内容的哈希&gt;.bin</c>，
/// 内容的哈希含照片的大小、修改时间、编辑配方、模型版本、分析尺寸。按照片路径能一次删掉它所有的缓存（删照片、移进私密相册）。
/// 读的时候把修改时间改成现在，超过上限时删最久没用的。
/// </summary>
public sealed class CutoutCache(string directory)
{
    public const long DefaultMaxBytes = 500L * 1024 * 1024;

    public string Directory { get; } = directory;

    /// <summary>照片路径的哈希（不分大小写）：16 位十六进制。</summary>
    public static string PathKey(string photoPath) => Hex(photoPath.ToUpperInvariant());

    /// <summary>内容的哈希：照片文件的大小、修改时间，配方的 JSON（没编辑过传空），模型版本，分析尺寸。</summary>
    public static string ContentKey(long size, long mtimeTicks, string recipeJson, int modelVersion, int analysisSide) =>
        Hex($"{size}|{mtimeTicks}|{recipeJson}|{modelVersion}|{analysisSide}|{SubjectSet.SerialVersion}");

    private static string Hex(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)).AsSpan(0, 8));

    public string PathOf(string pathKey, string contentKey) => Path.Combine(Directory, $"{pathKey}_{contentKey}.bin");

    public SubjectSet? TryRead(string pathKey, string contentKey)
    {
        var file = PathOf(pathKey, contentKey);
        try
        {
            if (!File.Exists(file)) return null;
            var set = SubjectSet.Deserialize(File.ReadAllBytes(file));
            if (set is null) { TryDelete(file); return null; }
            try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return set;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>写进缓存（先写临时文件再换名）；同一张照片旧内容的缓存删掉（编辑改了、模型换了）。</summary>
    public void Write(string pathKey, string contentKey, SubjectSet set)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var file = PathOf(pathKey, contentKey);
            var tmp = file + ".tmp";
            File.WriteAllBytes(tmp, set.Serialize());
            File.Move(tmp, file, overwrite: true);
            foreach (var old in System.IO.Directory.EnumerateFiles(Directory, pathKey + "_*.bin"))
                if (!string.Equals(old, file, StringComparison.OrdinalIgnoreCase)) TryDelete(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>删掉一张照片的所有缓存。返回删掉的个数。</summary>
    public int Forget(string photoPath)
    {
        if (!System.IO.Directory.Exists(Directory)) return 0;
        int n = 0;
        try
        {
            foreach (var f in System.IO.Directory.EnumerateFiles(Directory, PathKey(photoPath) + "_*")) if (TryDelete(f)) n++;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return n;
    }

    /// <summary>全部删掉（「清除缩略图缓存」）。</summary>
    public void Clear()
    {
        if (!System.IO.Directory.Exists(Directory)) return;
        try { foreach (var f in System.IO.Directory.EnumerateFiles(Directory)) TryDelete(f); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>超过 <paramref name="maxBytes"/> 时按最久没用的先删，删到上限的 80%；顺便删掉留下的临时文件。返回删掉的个数。</summary>
    public int Trim(long maxBytes = DefaultMaxBytes)
    {
        if (!System.IO.Directory.Exists(Directory)) return 0;
        int n = 0;
        try
        {
            var files = new DirectoryInfo(Directory).GetFiles();
            foreach (var t in files.Where(f => f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
                if (TryDelete(t.FullName)) n++;
            var bins = files.Where(f => f.Extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.LastWriteTimeUtc).ToList();
            long total = bins.Sum(f => f.Length);
            if (total <= maxBytes) return n;
            foreach (var f in bins)
            {
                if (total <= maxBytes * 8 / 10) break;
                if (TryDelete(f.FullName)) { total -= f.Length; n++; }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return n;
    }

    private static bool TryDelete(string f)
    {
        try { File.Delete(f); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
