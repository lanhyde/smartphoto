namespace SmartPhoto.Core.Duplicates;

/// <summary>
/// 每组推荐保留哪张（式样书 docs/design/duplicates.md 第 4 节）。按顺序比较，前一条分出高下就不看后面的：
///
/// | 顺序 | 完全相同 | 不同版本 | 相似 |
/// | 1 | 编辑过的 | 编辑过的 | 编辑过的 |
/// | 2 | 收藏过的 | 收藏过的 | 收藏过的 |
/// | 3 | 在用户相簿里的 | 像素更多的 | 清晰度更高的 |
/// | 4 | 在导入目标文件夹里的 | 原始格式（RAW > HEIC > JPEG > PNG > WebP） | 在用户相簿里的 |
/// | 5 | 路径更短的 | 有相机 EXIF 的 | 拍摄时间更早的 |
/// | 6 | 先进图库的 | 文件更大的 | — |
///
/// 最后按 id 排，保证结果稳定。一组里有两张以上编辑过的：都保留、都不勾。
/// 默认勾选：只有「完全相同」勾上不保留的（内容逐字节确认过）。
/// 「不同版本」「相似」都不勾，让用户一组一组看：版面相同、只有几行字不同的页面（扫描的杂志、App 卡片、PPT）
/// 在缩略图上连细哈希也分不开，只勾尺寸或格式不同的也有一半是误判（第 2 步实测）。
/// </summary>
public static class KeepAdvisor
{
    /// <param name="importRoot">从手机导入的目标根文件夹（「正式位置」）；没设过为 null。</param>
    public static DuplicateGroup Build(DuplicateKind kind, IEnumerable<DuplicateCandidate> members, string? importRoot = null)
    {
        var ordered = members.Order(Comparer(kind, importRoot)).ToList();
        if (ordered.Count < 2) throw new ArgumentException(L("每组至少需要两张。"), nameof(members));

        var edited = ordered.Where(m => m.IsEdited).Select(m => m.Id).ToList();
        IReadOnlySet<long> keep = edited.Count >= 2 ? edited.ToHashSet() : new HashSet<long> { ordered[0].Id };
        IReadOnlySet<long> check = kind == DuplicateKind.Identical
            ? ordered.Where(m => !keep.Contains(m.Id)).Select(m => m.Id).ToHashSet()
            : new HashSet<long>();
        return new DuplicateGroup(kind, ordered, keep, check);
    }

    /// <summary>「最好的在前」的比较器。</summary>
    public static IComparer<DuplicateCandidate> Comparer(DuplicateKind kind, string? importRoot = null) =>
        Comparer<DuplicateCandidate>.Create((a, b) =>
        {
            int c = Better(a.IsEdited, b.IsEdited);
            if (c != 0) return c;
            c = Better(a.IsFavorite, b.IsFavorite);
            if (c != 0) return c;
            c = kind switch
            {
                DuplicateKind.Identical => Chain(
                    Better(a.AlbumCount > 0, b.AlbumCount > 0),
                    Better(InFolder(a, importRoot), InFolder(b, importRoot)),
                    a.FullPath.Length.CompareTo(b.FullPath.Length),
                    a.IndexedAtTicks.CompareTo(b.IndexedAtTicks)),
                DuplicateKind.Version => Chain(
                    b.Pixels.CompareTo(a.Pixels),
                    FormatRank(a.Format).CompareTo(FormatRank(b.Format)),
                    Better(a.HasCamera, b.HasCamera),
                    b.FileSize.CompareTo(a.FileSize)),
                _ => Chain(
                    (b.Sharpness ?? -1).CompareTo(a.Sharpness ?? -1),
                    Better(a.AlbumCount > 0, b.AlbumCount > 0),
                    a.TakenAt.CompareTo(b.TakenAt)),
            };
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        });

    /// <summary>true 的排前面。</summary>
    private static int Better(bool a, bool b) => b.CompareTo(a);

    private static int Chain(params int[] results)
    {
        foreach (var r in results) if (r != 0) return r;
        return 0;
    }

    private static bool InFolder(DuplicateCandidate c, string? root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        var full = Path.GetFullPath(c.FullPath);
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>格式越「原始」越小。RAW 现在还不支持，先写上，以后加 RAW 时不用改。</summary>
    internal static int FormatRank(string format) => format.ToLowerInvariant() switch
    {
        "dng" or "cr2" or "cr3" or "nef" or "arw" or "raf" or "orf" or "rw2" => 0,
        "heic" => 1,
        "jpg" => 2,
        "tiff" => 3,
        "png" => 4,
        "webp" => 5,
        _ => 6,
    };

    internal static bool IsRaw(string format) => FormatRank(format) == 0;
}
