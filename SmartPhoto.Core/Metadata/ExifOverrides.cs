namespace SmartPhoto.Core.Metadata;

/// <summary>
/// 导出时要写进 EXIF 的、用户改过的值（docs/design/date-location.md 3.6）：拍摄时间、位置，或者「删除了位置」。
/// 没改过的部分为 null，导出时保留原图里的。
/// </summary>
public sealed record ExifOverrides(DateTime? TakenAt = null, (double Latitude, double Longitude)? Location = null, bool RemoveLocation = false)
{
    public bool HasChanges => TakenAt is not null || Location is not null || RemoveLocation;

    /// <summary>从数据库里这张照片的状态得出（只看用户改的值）；什么都没改时 null。</summary>
    public static ExifOverrides? From(DateLocationState s)
    {
        DateTime? taken = s.UserTakenAtTicks is { } t ? new DateTime(t, DateTimeKind.Unspecified) : null;
        (double, double)? location = s.UserLocation is UserLocationState.Set or UserLocationState.Suggested
                                     && s.UserLatitude is { } lat && s.UserLongitude is { } lon
            ? (lat, lon) : null;
        var o = new ExifOverrides(taken, location, s.UserLocation == UserLocationState.Removed);
        return o.HasChanges ? o : null;
    }

    /// <summary>
    /// 从 RAW 导出 JPEG 时（docs/design/raw.md）：RAW 的 EXIF 搬不进 JPEG（整个文件就是一个带传感器数据的 TIFF，或者 CR3 的盒子），
    /// 所以把 RAW 里读到的拍摄时间和位置当成要写的值，新建一个 EXIF。用户改过的优先；用户去掉了位置就不写位置。
    /// 只是文件时间（RAW 里没有拍摄时间）时不写时间。
    /// </summary>
    public static ExifOverrides? FillFromRaw(ExifOverrides? user, PhotoMetadata raw)
    {
        DateTime? taken = user?.TakenAt ?? (raw.TakenAtSource == TakenAtSource.FileModified ? null : raw.TakenAt);
        bool removeLocation = user?.RemoveLocation == true;
        (double, double)? location = user?.Location
            ?? (!removeLocation && raw.Latitude is { } lat && raw.Longitude is { } lon ? (lat, lon) : null);
        var o = new ExifOverrides(taken, location, removeLocation);
        return o.HasChanges ? o : null;
    }
}
