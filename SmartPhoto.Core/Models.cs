namespace SmartPhoto.Core;

/// <summary>拍摄时间是从哪里来的。数值会写进数据库，只能追加，不要改已有值。</summary>
public enum TakenAtSource
{
    FileModified = 0,   // 没有 EXIF，用文件修改时间（本地时间）
    ExifOriginal = 1,   // EXIF DateTimeOriginal
    ExifDigitized = 2,  // EXIF DateTimeDigitized
    ExifModified = 3,   // IFD0 DateTime（通常是编辑时间）
    VideoCreationDate = 4,  // 视频：com.apple.quicktime.creationdate（iPhone，当地时间）
    VideoMovieHeader = 5,   // 视频：mvhd 创建时间（UTC 换成本机时区）
    FileName = 6,           // 文件里没有拍摄时间，用文件名里的日期（docs/design/date-location.md）
    UserSet = 7,            // 用户手动调整的
}

/// <summary>照片还是视频。数值会写进数据库，只能追加。</summary>
public enum MediaType : byte { Photo = 0, Video = 1 }

public sealed record LibraryFolder(long Id, string Path, DateTime AddedAtUtc, DateTime? LastScanAtUtc);

/// <summary>从文件头读出来的元数据。</summary>
public sealed record PhotoMetadata
{
    /// <summary>拍摄时的"墙上时间"（不含时区），Kind = Unspecified。</summary>
    public required DateTime TakenAt { get; init; }
    public required TakenAtSource TakenAtSource { get; init; }
    /// <summary>编码尺寸（未按 Orientation 旋转）。读不到时为 null。</summary>
    public int? Width { get; init; }
    public int? Height { get; init; }
    /// <summary>EXIF Orientation，1..8，默认 1。</summary>
    public int Orientation { get; init; } = 1;
    public string? CameraMake { get; init; }
    public string? CameraModel { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    /// <summary>Apple MakerNote 的 ContentIdentifier：实况照片的照片和视频共用这个 UUID。</summary>
    public string? ContentId { get; init; }
    /// <summary>视频时长（毫秒）。照片为 null。</summary>
    public int? DurationMs { get; init; }
}

/// <summary>扫描阶段要写进数据库的一条记录。</summary>
public sealed record PhotoFileRecord(
    long FolderId,
    string RelativePath,
    long FileSize,
    DateTime ModifiedUtc,
    string Format,
    PhotoMetadata Metadata,
    int MetadataRevision,
    bool OnlineOnly = false)   // 网盘「仅在线」的文件：没读内容，元数据是按文件名 / 文件时间猜的（docs/design/folder-watch.md）
{
    public MediaType MediaType => SupportedFormats.IsVideo(Format) ? MediaType.Video : MediaType.Photo;
}

/// <summary>调试列表里用的一行数据。</summary>
public sealed record PhotoSummary(
    long Id,
    string FolderPath,
    string RelativePath,
    DateTime TakenAt,
    TakenAtSource TakenAtSource,
    int? Width,
    int? Height,
    int Orientation,
    string Format,
    string? CameraModel,
    long FileSize,
    long MTimeTicks)
{
    public ThumbnailKey ThumbnailKey => new(Id, Path.Combine(FolderPath, RelativePath), FileSize, MTimeTicks);
}

/// <summary>数据库里的 thumb_state。数值只能追加。</summary>
public enum ThumbnailState { Pending = 0, Ready = 1, Failed = 2 }

/// <summary>数据库里的 phash_state（重复和相似照片清理）。数值只能追加。</summary>
public enum PhashState
{
    Pending = 0,        // 还没算（缩略图还没生成，或者文件 / 编辑变了）
    Ready = 1,          // phash 有效
    NotComparable = 2,  // 几乎纯色，哈希不可靠：只参加「完全相同」
    Failed = 3,         // 缩略图生成失败或解码失败：只参加「完全相同」
}

/// <summary>
/// 设置 › 诊断里显示的重复分析统计（只算时间线上的照片，不含视频和实况的视频）。
/// <see cref="PhashPending"/> 不含缩略图生成失败的（它们算不了 pHash，只参加「完全相同」）。
/// </summary>
public sealed record DuplicateAnalysisStats(
    int Photos, int PhashReady, int PhashNotComparable, int PhashFailed, int PhashPending,
    int Fingerprints, int SharpnessScores, int IgnoredPairs);

/// <summary>
/// 生成和查找缩略图需要的全部信息。大小和修改时间参与缓存文件名，
/// 所以原图一改，旧缩略图自然就不会再被命中。
/// </summary>
/// 编辑过的照片还带配方哈希：改了配方，文件名就变了。
/// <summary>用户相簿。<see cref="Count"/> 只算时间线上的照片和视频。</summary>
public sealed record Album(long Id, string Name, int Count);

public readonly record struct ThumbnailKey(long Id, string FullPath, long FileSize, long MTimeTicks, string? RecipeHash = null);

public enum ScanPhase { Idle, Enumerating, Finishing, Completed, Cancelled, Failed }

public sealed record ScanProgress
{
    public ScanPhase Phase { get; init; }
    public string? CurrentFolder { get; init; }
    public int FoldersDone { get; init; }
    public int FoldersTotal { get; init; }
    /// <summary>枚举到的受支持文件数。</summary>
    public int Found { get; init; }
    /// <summary>大小和修改时间都没变、直接跳过的文件数。</summary>
    public int Unchanged { get; init; }
    /// <summary>新增或有变化、需要读取元数据的文件数。</summary>
    public int Queued { get; init; }
    /// <summary>已经写进数据库的文件数。</summary>
    public int Written { get; init; }
    public int Removed { get; init; }
    public int Errors { get; init; }
    /// <summary>从照片旁边的 sidecar 读进来的照片数（docs/design/sidecar.md 3.2）。</summary>
    public int SidecarsRead { get; init; }
    public TimeSpan Elapsed { get; init; }
    public string? Message { get; init; }
}

/// <summary>用户对位置做过什么（数据库 user_loc_state）。数值只能追加。</summary>
/// <summary>用户改过的位置（数据库 user_loc_state；数值只能追加）。</summary>
public enum UserLocationState
{
    None = 0,
    Set = 1,        // 用户设的位置
    Removed = 2,    // 删除了位置
    Suggested = 3,  // 「按时间补位置」补上的（可以复原；不拿来当别的照片的参照）
}

/// <summary>
/// 一张照片的日期和位置：生效的值 + 用户改的值（docs/design/date-location.md 3.1）。撤销时原样写回。
/// </summary>
public sealed record DateLocationState(
    long Id,
    long TakenAtTicks,
    TakenAtSource TakenAtSource,
    double? Latitude,
    double? Longitude,
    long? UserTakenAtTicks,
    double? UserLatitude,
    double? UserLongitude,
    UserLocationState UserLocation,
    string? UserPlace = null)
{
    /// <summary>生效的拍摄时间（本地时间；只有文件时间、用户也没改时 null）和位置（去掉了就 null）。存视频帧、导出改过的视频时写进新文件。</summary>
    public (DateTime? TakenAt, (double Latitude, double Longitude)? Location) Effective()
    {
        DateTime? taken = UserTakenAtTicks is not null || TakenAtSource != TakenAtSource.FileModified ? new DateTime(TakenAtTicks) : null;
        (double, double)? location = UserLocation != UserLocationState.Removed && Latitude is { } lat && Longitude is { } lon ? (lat, lon) : null;
        return (taken, location);
    }
}
