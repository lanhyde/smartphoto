namespace SmartPhoto.Core.Memories;

/// <summary>
/// 回忆的类：四类（docs/design/memories.md 第 3 节），加上人物、宠物（docs/design/person-memories.md）、年度回顾（docs/design/year-review.md）。
/// 数据库里存的是整数，只能往后加。
/// </summary>
public enum MemoryKind { Event, Trip, OnThisDay, Month, Person, Pet, Year }

/// <summary>
/// 找回忆用的一张照片。<see cref="TakenAt"/> 是墙上时间（生效的，包括用户调整的）；
/// <see cref="HasRealTime"/>：时间来自 EXIF / 视频元数据 / 用户调整，不是文件修改时间或文件名。
/// 位置是生效的位置（文件里的、用户设的、按时间补上的）。
/// </summary>
public sealed record MemoryPhoto(
    long Id,
    DateTime TakenAt,
    bool HasRealTime,
    double? Lat = null,
    double? Lon = null,
    string? Place = null,
    bool IsScreenshot = false,
    bool IsVideo = false)
{
    public bool HasLocation => Lat is not null && Lon is not null;
}

/// <summary>
/// 找到的一个回忆。<see cref="Id"/> 由类和日期组成，重新计算后不变（用户的「不再推荐」等跟着它）。
/// <see cref="CandidateIds"/> 按拍摄时间排好；精选在第 2 步（MemoryCurator）。
/// </summary>
public sealed record Memory(
    string Id,
    MemoryKind Kind,
    DateTime Start,
    DateTime End,
    string Title,
    string? Place,
    IReadOnlyList<long> CandidateIds);

/// <summary>经纬度（度）。</summary>
public readonly record struct GeoPoint(double Lat, double Lon)
{
    /// <summary>两点间的大圆距离（公里）。</summary>
    public double KmTo(GeoPoint other)
    {
        const double R = 6371;
        double dLat = (other.Lat - Lat) * Math.PI / 180, dLon = (other.Lon - Lon) * Math.PI / 180;
        double h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                 + Math.Cos(Lat * Math.PI / 180) * Math.Cos(other.Lat * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
}
