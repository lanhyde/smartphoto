namespace SmartPhoto.Core.Metadata;

/// <summary>视频（MOV / MP4）的元数据：把 <see cref="QuickTimeInfo"/> 换成和照片一样的 <see cref="PhotoMetadata"/>。</summary>
public static class VideoMetadataReader
{
    /// <summary>
    /// 读取逻辑的版本，含义同 <see cref="PhotoMetadataReader.Revision"/>，两者各自独立计数。
    ///   1 = 第一版（时长、拍摄时间、尺寸、位置、ContentIdentifier）
    ///   2 = 文件里没有拍摄时间时用文件名里的日期
    /// </summary>
    public const int Revision = 2;

    /// <summary>读不到 moov 时退到文件修改时间（视频仍然进时间线）。不抛异常。</summary>
    public static PhotoMetadata Read(string path, DateTime modifiedUtc, out bool ok)
    {
        var info = QuickTimeMetadata.TryRead(path);
        ok = info is not null;
        return info is null ? PhotoMetadataReader.Fallback(modifiedUtc) : FromInfo(info, modifiedUtc);
    }

    /// <summary>
    /// 拍摄时间按可信度取：
    ///   1) iPhone 的 creationdate：本身就是拍摄地的当地时间（带时区），直接取它的墙上时间，和照片的 EXIF 时间一致；
    ///   2) mvhd 的创建时间：规范上是 UTC，换成本机时区的墙上时间（安卓、相机大多这样写）；
    ///   3) 文件修改时间。
    /// </summary>
    public static PhotoMetadata FromInfo(QuickTimeInfo info, DateTime modifiedUtc)
    {
        DateTime takenAt;
        TakenAtSource source;
        if (info.CreationDate is { } cd)
        {
            takenAt = DateTime.SpecifyKind(cd.DateTime, DateTimeKind.Unspecified);
            source = TakenAtSource.VideoCreationDate;
        }
        else if (info.MovieCreatedUtc is { } utc && utc <= DateTime.UtcNow.AddYears(1))
        {
            takenAt = DateTime.SpecifyKind(utc.ToLocalTime(), DateTimeKind.Unspecified);
            source = TakenAtSource.VideoMovieHeader;
        }
        else
        {
            takenAt = DateTime.SpecifyKind(modifiedUtc.ToLocalTime(), DateTimeKind.Unspecified);
            source = TakenAtSource.FileModified;
        }

        return new PhotoMetadata
        {
            TakenAt = takenAt,
            TakenAtSource = source,
            Width = info.Width,
            Height = info.Height,
            Orientation = 1,   // 视频的旋转已经算进显示宽高里，播放器和系统缩略图也会自己转
            CameraMake = info.Make,
            CameraModel = info.Model,
            Latitude = info.Latitude,
            Longitude = info.Longitude,
            ContentId = info.ContentId,
            DurationMs = info.DurationMs,
        };
    }
}
