using System.Globalization;
using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Metadata;

/// <summary>
/// 文件名里的日期（式样书 docs/design/date-location.md 3.2）。只给「文件里没有拍摄时间」的照片和视频用：
/// 截图、网上存的图、微信存下来的图常常没有 EXIF，但文件名里写着日期，比文件修改时间（拷贝的那天）准得多。
/// 认的写法：
///   年月日 + 时分秒（中间可以有 - _ . 空格 T）：2020-12-04 161108、IMG_20200101_120000、photo_2024-12-22_00-10-22
///   只有年月日：2023-05-03、IMG_20230503（文件修改时间是同一天就用它的时分秒，否则 12:00）
///   13 位毫秒时间戳（微信 mmexport）：换成本机时区的时间
/// 年份限制在 1990 年到「今天 + 1 天」，前后不能紧挨着别的数字（订单号、长编号不认）。
/// </summary>
public static partial class FileNameDate
{
    private static readonly DateTime s_min = new(1990, 1, 1);

    [GeneratedRegex(@"(?<!\d)((?:19|20)\d\d)[-_. ]?(0[1-9]|1[0-2])[-_. ]?(0[1-9]|[12]\d|3[01])(?:[-_. T]?([01]\d|2[0-3])[-_.: ]?([0-5]\d)[-_.: ]?([0-5]\d))?(?!\d)")]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"(?<!\d)(1[3-9]\d{11})(?!\d)")]
    private static partial Regex UnixMillisRegex();

    /// <summary>
    /// 从文件名（不含路径也行，含路径时只看最后一段）里认日期。
    /// <paramref name="modifiedLocal"/> 是文件修改时间（本地墙上时间），只有年月日时借它的时分秒。
    /// </summary>
    public static bool TryParse(string fileName, DateTime modifiedLocal, out DateTime value)
    {
        value = default;
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrEmpty(name)) return false;
        var max = DateTime.Now.AddDays(1);

        var m = DateRegex().Match(name);
        if (m.Success)
        {
            int y = Int(m.Groups[1]), mo = Int(m.Groups[2]), d = Int(m.Groups[3]);
            if (d > DateTime.DaysInMonth(y, mo)) return false;   // 2021-02-30 之类
            DateTime dt;
            if (m.Groups[4].Success)
                dt = new DateTime(y, mo, d, Int(m.Groups[4]), Int(m.Groups[5]), Int(m.Groups[6]));
            else if (modifiedLocal.Year == y && modifiedLocal.Month == mo && modifiedLocal.Day == d)
                dt = new DateTime(y, mo, d, modifiedLocal.Hour, modifiedLocal.Minute, modifiedLocal.Second);
            else
                dt = new DateTime(y, mo, d, 12, 0, 0);
            if (dt < s_min || dt > max) return false;
            value = dt;
            return true;
        }

        var u = UnixMillisRegex().Match(name);
        if (u.Success)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(u.Groups[1].Value, CultureInfo.InvariantCulture))
                .ToLocalTime().DateTime;
            if (dt < s_min || dt > max) return false;
            value = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 扫描时用：文件里没有拍摄时间（用的是文件修改时间）而文件名里有日期，就换成文件名的日期。其它情况原样返回。
    /// </summary>
    public static PhotoMetadata Apply(PhotoMetadata meta, string fileName, DateTime modifiedUtc)
    {
        if (meta.TakenAtSource != TakenAtSource.FileModified) return meta;
        var local = DateTime.SpecifyKind(modifiedUtc.ToLocalTime(), DateTimeKind.Unspecified);
        return TryParse(fileName, local, out var dt)
            ? meta with { TakenAt = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), TakenAtSource = TakenAtSource.FileName }
            : meta;
    }

    private static int Int(Group g) => int.Parse(g.ValueSpan, CultureInfo.InvariantCulture);
}
