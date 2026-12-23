using MetadataExtractor;
using MetadataExtractor.Formats.Bmp;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Exif.Makernotes;
using MetadataExtractor.Formats.Gif;
using MetadataExtractor.Formats.Heif;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Png;
using MetadataExtractor.Formats.WebP;
using MdDirectory = MetadataExtractor.Directory;

namespace SmartPhoto.Core.Metadata;

/// <summary>只读文件头的元数据读取。线程安全（无共享状态）。</summary>
public static class PhotoMetadataReader
{
    private static readonly DateTime s_minValid = new(1900, 1, 1);

    /// <summary>
    /// 读取逻辑的版本。数据库里每张照片记着读它时的版本，比这个小的会在下次扫描时重读一遍元数据
    /// （文件没变时缩略图保留）。只增不减。
    ///   1 = 增加 ContentIdentifier（实况照片配对）
    ///   2 = 文件里没有拍摄时间时用文件名里的日期（FileNameDate，在 LibraryScanner.ReadMetadata 里做）
    /// </summary>
    public const int Revision = 2;

    /// <summary>
    /// 读取元数据。文件损坏或格式不认识时抛异常，由调用方决定怎么兜底（见 <see cref="Fallback"/>）。
    /// </summary>
    public static PhotoMetadata Read(string path, DateTime modifiedUtc)
    {
        bool raw = SupportedFormats.TryGetFormat(Path.GetFileName(path), out var format) && SupportedFormats.IsRaw(format);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 16 * 1024);
        return Read(fs, raw, modifiedUtc);
    }

    /// <param name="raw">相机 RAW：尺寸按 <see cref="ReadRawDimensions"/> 的规则读（内嵌的预览图、缩略图不算）。</param>
    public static PhotoMetadata Read(Stream stream, bool raw, DateTime modifiedUtc)
    {
        var dirs = ImageMetadataReader.ReadMetadata(stream);

        var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
        // RAW（NEF、ARW、DNG……）有好几个 SubIFD（缩略图、预览、全尺寸），拍摄时间不一定在第一个里
        var subIfds = dirs.OfType<ExifSubIfdDirectory>().ToList();
        var subIfd = subIfds.FirstOrDefault(d => d.ContainsTag(ExifDirectoryBase.TagDateTimeOriginal))
                     ?? subIfds.FirstOrDefault(d => d.ContainsTag(ExifDirectoryBase.TagDateTimeDigitized))
                     ?? subIfds.FirstOrDefault();

        var (takenAt, source) = ReadTakenAt(ifd0, subIfd, modifiedUtc);
        var (w, h) = raw && ReadRawDimensions(dirs) is { } rd ? (rd.W, rd.H) : ReadDimensions(dirs, ifd0, subIfd);

        int orientation = ReadOrientation(dirs, ifd0);

        double? lat = null, lon = null;
        var gps = dirs.OfType<GpsDirectory>().FirstOrDefault();
        if (gps is not null && gps.TryGetGeoLocation(out var loc) && !loc.IsZero)
        {
            lat = loc.Latitude;
            lon = loc.Longitude;
        }

        return new PhotoMetadata
        {
            TakenAt = takenAt,
            TakenAtSource = source,
            Width = w,
            Height = h,
            Orientation = orientation,
            CameraMake = CleanString(ifd0?.GetString(ExifDirectoryBase.TagMake)),
            CameraModel = CleanString(ifd0?.GetString(ExifDirectoryBase.TagModel)),
            Latitude = lat,
            Longitude = lon,
            ContentId = CleanString(dirs.OfType<AppleMakernoteDirectory>().FirstOrDefault()
                ?.GetString(AppleMakernoteDirectory.TagContentIdentifier)),
        };
    }

    /// <summary>读不出元数据时的兜底：只用文件修改时间，照片仍然能出现在时间线里。</summary>
    public static PhotoMetadata Fallback(DateTime modifiedUtc) => new()
    {
        TakenAt = ToWallClock(modifiedUtc),
        TakenAtSource = TakenAtSource.FileModified,
    };

    private static (DateTime, TakenAtSource) ReadTakenAt(ExifIfd0Directory? ifd0, ExifSubIfdDirectory? subIfd, DateTime modifiedUtc)
    {
        if (TryGetValidDate(subIfd, ExifDirectoryBase.TagDateTimeOriginal, out var dt))
            return (dt, TakenAtSource.ExifOriginal);
        if (TryGetValidDate(subIfd, ExifDirectoryBase.TagDateTimeDigitized, out dt))
            return (dt, TakenAtSource.ExifDigitized);
        if (TryGetValidDate(ifd0, ExifDirectoryBase.TagDateTime, out dt))
            return (dt, TakenAtSource.ExifModified);
        return (ToWallClock(modifiedUtc), TakenAtSource.FileModified);
    }

    private static bool TryGetValidDate(MdDirectory? dir, int tag, out DateTime value)
    {
        value = default;
        if (dir is null || !dir.TryGetDateTime(tag, out var dt))
            return false;
        // 有些相机会写 0000:00:00 或者明显错误的年份
        if (dt < s_minValid || dt > DateTime.Now.AddYears(1))
            return false;
        value = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
        return true;
    }

    /// <summary>
    /// 方向，用 EXIF Orientation 的 1..8 表示。
    /// HEIC 特殊：旋转写在容器的 irot 属性里（逆时针角度），解码器会自己转；
    /// iPhone 还会在 EXIF 里再写一份 Orientation，按 HEIF 规范必须忽略，否则会转两次。
    /// </summary>
    private static int ReadOrientation(IReadOnlyList<MdDirectory> dirs, ExifIfd0Directory? ifd0)
    {
        var heif = dirs.OfType<HeicImagePropertiesDirectory>().FirstOrDefault();
        if (heif is not null)
        {
            if (!heif.TryGetInt32(HeicImagePropertiesDirectory.TagRotation, out var ccw)) return 1;
            return (((ccw % 360) + 360) % 360) switch
            {
                90 => 8,    // 逆时针 90° = EXIF 8
                180 => 3,
                270 => 6,   // 逆时针 270° = 顺时针 90° = EXIF 6（iPhone 竖拍）
                _ => 1,
            };
        }

        if (ifd0 is not null && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var o) && o is >= 1 and <= 8)
            return o;
        return 1;
    }

    private static (int?, int?) ReadDimensions(IReadOnlyList<MdDirectory> dirs, ExifIfd0Directory? ifd0, ExifSubIfdDirectory? subIfd)
    {
        // 优先用容器本身记录的尺寸（编辑软件常常不更新 EXIF 里的尺寸）
        foreach (var d in dirs)
        {
            var dims = d switch
            {
                JpegDirectory j => TryPair(j, JpegDirectory.TagImageWidth, JpegDirectory.TagImageHeight),
                PngDirectory p => TryPair(p, PngDirectory.TagImageWidth, PngDirectory.TagImageHeight),
                HeicImagePropertiesDirectory hp => TryPair(hp, HeicImagePropertiesDirectory.TagImageWidth, HeicImagePropertiesDirectory.TagImageHeight),
                WebPDirectory wp => TryPair(wp, WebPDirectory.TagImageWidth, WebPDirectory.TagImageHeight),
                GifHeaderDirectory g => TryPair(g, GifHeaderDirectory.TagImageWidth, GifHeaderDirectory.TagImageHeight),
                BmpHeaderDirectory b => TryPair(b, BmpHeaderDirectory.TagImageWidth, BmpHeaderDirectory.TagImageHeight),
                _ => null,
            };
            if (dims is { } v) return (v.W, v.H);
        }

        // TIFF 的尺寸在 IFD0；其它格式最后再退到 EXIF 子 IFD
        if (TryPair(ifd0, ExifDirectoryBase.TagImageWidth, ExifDirectoryBase.TagImageHeight) is { } t)
            return (t.W, t.H);
        if (TryPair(subIfd, ExifDirectoryBase.TagExifImageWidth, ExifDirectoryBase.TagExifImageHeight) is { } e)
            return (e.W, e.H);
        return (null, null);
    }

    /// <summary>
    /// RAW 的尺寸（docs/design/raw.md 2.2）。RAW 里常有内嵌的 JPEG 预览、缩略图，它们的尺寸不是照片的：
    ///  1) 标着「全尺寸」（NewSubfileType = 0）的目录里面积最大的（NEF、ARW、DNG）；
    ///  2) Panasonic MakerNote 的宽高（RW2）；
    ///  3) IFD0，没标成缩略图时（CR2、CR3）；
    ///  4) 各 Exif SubIFD 里 Exif Image Width / Height 最大的（RAF：内嵌 JPEG 的尺寸，宽高比是对的）。
    /// </summary>
    private static (int W, int H)? ReadRawDimensions(IReadOnlyList<MdDirectory> dirs)
    {
        static long Area((int W, int H)? d) => d is { } v ? (long)v.W * v.H : 0;
        (int W, int H)? Largest(IEnumerable<(int W, int H)?> items) =>
            items.Where(x => x is not null).OrderByDescending(Area).FirstOrDefault();

        var exif = dirs.OfType<ExifDirectoryBase>().ToList();
        var full = Largest(exif
            .Where(d => d.TryGetInt32(ExifDirectoryBase.TagNewSubfileType, out var t) && t == 0)
            .Select(d => TryPair(d, ExifDirectoryBase.TagImageWidth, ExifDirectoryBase.TagImageHeight)));
        if (full is not null) return full;

        if (TryPair(dirs.OfType<PanasonicMakernoteDirectory>().FirstOrDefault(),
                PanasonicMakernoteDirectory.TagPanasonicImageWidth, PanasonicMakernoteDirectory.TagPanasonicImageHeight) is { } pana)
            return pana;

        var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
        bool ifd0IsThumb = ifd0 is not null && ifd0.TryGetInt32(ExifDirectoryBase.TagNewSubfileType, out var st) && st == 1;
        if (!ifd0IsThumb && TryPair(ifd0, ExifDirectoryBase.TagImageWidth, ExifDirectoryBase.TagImageHeight) is { } i0)
            return i0;

        return Largest(dirs.OfType<ExifSubIfdDirectory>()
            .Select(d => TryPair(d, ExifDirectoryBase.TagExifImageWidth, ExifDirectoryBase.TagExifImageHeight)));
    }

    private static (int W, int H)? TryPair(MdDirectory? d, int wTag, int hTag)
    {
        if (d is not null && d.TryGetInt32(wTag, out var w) && d.TryGetInt32(hTag, out var h) && w > 0 && h > 0)
            return (w, h);
        return null;
    }

    private static DateTime ToWallClock(DateTime utc) =>
        DateTime.SpecifyKind(utc.ToLocalTime(), DateTimeKind.Unspecified);

    private static string? CleanString(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return s.Trim().TrimEnd('\0');
    }
}
