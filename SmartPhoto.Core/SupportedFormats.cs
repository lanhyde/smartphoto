namespace SmartPhoto.Core;

public static class SupportedFormats
{
    /// <summary>
    /// 相机 RAW（docs/design/raw.md）：Microsoft Raw Image Decoder（「RAW 图像扩展」）列出的扩展名，加上系统自带解码器的 DNG。
    /// 格式名就是扩展名（不带点、小写）。
    /// </summary>
    private static readonly string[] s_raw =
    [
        "3fr", "ari", "arw", "bay", "cap", "cr2", "cr3", "crw", "dcr", "dcs", "dng", "drf", "eip", "erf", "fff", "iiq",
        "k25", "kdc", "mef", "mos", "mrw", "nef", "nrw", "orf", "ori", "pef", "ptx", "pxn", "raf", "raw", "rw2", "rwl",
        "sr2", "srf", "srw", "x3f",
    ];
    private static readonly HashSet<string> s_rawSet = new(s_raw, StringComparer.Ordinal);

    /// <summary>相机 RAW（包括 DNG）。</summary>
    public static bool IsRaw(string? format) => format is not null && s_rawSet.Contains(format);

    /// <summary>不是 DNG 的 RAW：要装「RAW 图像扩展」才能解。</summary>
    public static bool NeedsRawExtension(string? format) => IsRaw(format) && format != "dng";

    /// <summary>所有 RAW 格式名（数据库查询里用）。</summary>
    public static IReadOnlyList<string> RawFormats => s_raw;

    // 常见位图格式 + 常见视频格式 + RAW（静态字段按书写顺序初始化：这个要在 s_raw 之后）
    private static readonly Dictionary<string, string> s_extToFormat = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "jpg",
        [".jpeg"] = "jpg",
        [".jpe"] = "jpg",
        [".png"] = "png",
        [".heic"] = "heic",
        [".heif"] = "heic",
        [".hif"] = "heic",
        [".webp"] = "webp",
        [".gif"] = "gif",
        [".bmp"] = "bmp",
        [".tif"] = "tiff",
        [".tiff"] = "tiff",
        // 视频
        [".mov"] = "mov",
        [".mp4"] = "mp4",
        [".m4v"] = "mp4",
    };

    static SupportedFormats()
    {
        foreach (var r in s_raw) s_extToFormat["." + r] = r;
    }

    /// <summary>视频格式（MOV 既可能是普通视频，也可能是实况照片的视频部分，扫描完再配对）。</summary>
    public static bool IsVideo(string format) => format is "mov" or "mp4";

    /// <summary>扫描要收的照片或视频。</summary>
    public static bool TryGetFormat(ReadOnlySpan<char> fileName, out string format)
    {
        var ext = Path.GetExtension(fileName);
        if (ext.IsEmpty)
        {
            format = "";
            return false;
        }

        var lookup = s_extToFormat.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(ext, out var f))
        {
            format = f;
            return true;
        }

        format = "";
        return false;
    }
}
