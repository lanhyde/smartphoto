namespace SmartPhoto.Core;

/// <summary>
/// 由原图做出来的新照片的文件名：放大（_2x、_4x）和卡通化（_toon_anime、_toon_3d、_toon_sketch），重名加「 (2)」
///（docs/design/upscale.md 第 4 节、cartoon-generative.md 第 6 节）。各种界面语言都一样，「重复照片」靠它认出这些照片。
/// </summary>
public static class DerivedNaming
{
    private static readonly string[] s_suffixes = ["_2x", "_4x", "_toon_anime", "_toon_3d", "_toon_sketch"];

    /// <summary>存在原图旁边的完整路径（都是 .jpg），不和已有的文件重名。</summary>
    public static string UniquePath(string sourcePath, string suffix, Func<string, bool>? exists = null)
    {
        if (!s_suffixes.Contains(suffix)) throw new ArgumentOutOfRangeException(nameof(suffix));
        exists ??= File.Exists;
        var full = Path.GetFullPath(sourcePath);
        var stem = Path.Combine(Path.GetDirectoryName(full)!, Path.GetFileNameWithoutExtension(full) + suffix);
        for (int n = 1; ; n++)
        {
            var path = n == 1 ? $"{stem}.jpg" : $"{stem} ({n}).jpg";
            if (!exists(path)) return path;
        }
    }

    /// <summary>
    /// 去掉最后一层：「IMG_1_2x」「IMG_1_toon_3d (2)」→「IMG_1」，「IMG_1_toon_3d_2x」→「IMG_1_toon_3d」；不是我们起的名字返回 null。
    /// <paramref name="stem"/> 不带扩展名，可以带文件夹。
    /// </summary>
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
        foreach (var suffix in s_suffixes)
        {
            if (!s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            s = s[..^suffix.Length];
            return s.Length == 0 || s[^1] is '\\' or '/' ? null : s.ToString();
        }
        return null;
    }
}
