namespace SmartPhoto.Core.Duplicates;

/// <summary>重复的三类（式样书 docs/design/duplicates.md 第 3 节）。数值不进数据库。</summary>
public enum DuplicateKind
{
    /// <summary>文件内容相同（大小 + 快速指纹相同，合并前再完整比较）。</summary>
    Identical,
    /// <summary>同一张的不同版本：pHash 距离 ≤ 4、宽高比差不多，拍摄时间不限。</summary>
    Version,
    /// <summary>相似：拍摄时间很近、画面很像（连拍、同一场景按了好几次）。</summary>
    Similar,
}

/// <summary>一张照片参加分组需要的字段。由 <c>LibraryDatabase.GetDuplicateCandidates</c> 读出。</summary>
public sealed record DuplicateCandidate
{
    public required long Id { get; init; }
    public required long FolderId { get; init; }
    public required string FolderPath { get; init; }
    public required string RelativePath { get; init; }
    public required long FileSize { get; init; }
    /// <summary>文件修改时间（UTC ticks），缩略图缓存的键要用。</summary>
    public long MTimeTicks { get; init; }
    /// <summary>编辑配方的哈希（没编辑过为 null），缩略图缓存的键要用。</summary>
    public string? RecipeHash { get; init; }
    public required string Format { get; init; }
    public MediaType MediaType { get; init; }
    /// <summary>拍摄墙上时间（无时区）。</summary>
    public required DateTime TakenAt { get; init; }
    public TakenAtSource TakenAtSource { get; init; }
    /// <summary>按 EXIF 方向转正后的宽高（和缩略图一致）。</summary>
    public int? Width { get; init; }
    public int? Height { get; init; }
    public bool HasCamera { get; init; }
    public bool IsScreenshot { get; init; }
    public bool IsFavorite { get; init; }
    public bool IsEdited { get; init; }
    /// <summary>在几个用户相簿里。</summary>
    public int AlbumCount { get; init; }
    /// <summary>进图库的时间（UTC ticks）。</summary>
    public long IndexedAtTicks { get; init; }
    public PhashState PhashState { get; init; }
    public ulong Phash { get; init; }
    public FineHash PhashFine { get; init; }
    /// <summary>快速指纹；大小和别的照片都不同时不算（null）。</summary>
    public byte[]? ContentFingerprint { get; init; }
    public double? Sharpness { get; init; }

    public string FullPath => Path.Combine(FolderPath, RelativePath);
    public ThumbnailKey ThumbnailKey => new(Id, FullPath, FileSize, MTimeTicks, RecipeHash);
    public bool IsVideo => MediaType == MediaType.Video;
    /// <summary>拍摄时间来自 EXIF 或视频元数据（不是文件修改时间）。没有的不参加「相似」。</summary>
    public bool HasCaptureTime => TakenAtSource != TakenAtSource.FileModified;
    public long Pixels => (long)(Width ?? 0) * (Height ?? 0);
}

/// <summary>
/// 一组重复。<see cref="Members"/> 按推荐顺序排好，第一张是最推荐保留的。
/// 「不同版本」「相似」组里的成员可能是某个「完全相同」组的代表（那一组推荐保留的那张），
/// 那一组的其余几份只出现在「完全相同」组里，见式样书第 3 节。
/// </summary>
public sealed record DuplicateGroup(
    DuplicateKind Kind,
    IReadOnlyList<DuplicateCandidate> Members,
    IReadOnlySet<long> KeepIds,
    IReadOnlySet<long> DefaultCheckedIds)
{
    /// <summary>不保留的那几张一共多大（「释放 X GB」）。</summary>
    public long RemovableBytes => Members.Where(m => !KeepIds.Contains(m.Id)).Sum(m => m.FileSize);
    public DateTime FirstTakenAt => Members.Min(m => m.TakenAt);
}

/// <summary>合并时记下来的东西，撤销时只改回合并改过的（收藏是合并设上的才取消）。</summary>
public sealed record MergeUndo(
    long KeepId,
    bool FavoriteAddedToKeep,
    IReadOnlyList<long> AlbumsAddedToKeep,
    IReadOnlyList<long> TrashedIds);
