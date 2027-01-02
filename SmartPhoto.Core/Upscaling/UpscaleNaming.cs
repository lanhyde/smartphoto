namespace SmartPhoto.Core.Upscaling;

/// <summary>
/// 放大的照片的文件名（docs/design/upscale.md 第 4 节）：「原名_2x.jpg」「原名_4x.jpg」，重名加「 (2)」。
/// 各种界面语言都一样，「重复照片」靠它认出放大的照片。
/// </summary>
public static class UpscaleNaming
{
    /// <summary>存在原图旁边的完整路径，不和已有的文件重名。</summary>
    public static string UniquePath(string sourcePath, int scale, Func<string, bool>? exists = null)
    {
        if (!UpscalePlanner.IsSupportedScale(scale)) throw new ArgumentOutOfRangeException(nameof(scale));
        exists ??= File.Exists;
        var full = Path.GetFullPath(sourcePath);
        var stem = Path.Combine(Path.GetDirectoryName(full)!, $"{Path.GetFileNameWithoutExtension(full)}_{scale}x");
        for (int n = 1; ; n++)
        {
            var path = n == 1 ? $"{stem}.jpg" : $"{stem} ({n}).jpg";
            if (!exists(path)) return path;
        }
    }

    /// <summary>「IMG_1_2x」「IMG_1_4x (2)」→「IMG_1」；不是放大的照片的名字返回 null。<paramref name="stem"/> 不带扩展名，可以带文件夹。</summary>
    public static string? SourceStem(string stem)
    {
        var s = stem.AsSpan();
        if (s.EndsWith(")"))
        {
            int open = s.LastIndexOf(" (");
            if (open < 0) return null;
            var number = s[(open + 2)..^1];
            if (number.Length == 0 || number.ContainsAnyExceptInRange('0', '9')) return null;
            s = s[..open];
        }
        if (!s.EndsWith("_2x", StringComparison.OrdinalIgnoreCase) && !s.EndsWith("_4x", StringComparison.OrdinalIgnoreCase)) return null;
        s = s[..^3];
        return s.Length == 0 || s[^1] is '\\' or '/' ? null : s.ToString();
    }
}
