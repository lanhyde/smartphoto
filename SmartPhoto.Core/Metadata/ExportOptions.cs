namespace SmartPhoto.Core.Metadata;

/// <summary>
/// 导出 / 分享的选项（docs/design/export-share.md 第 2 节）。
/// </summary>
/// <param name="MaxLongSide">长边最多多少像素；null = 原尺寸。只缩小，不放大。</param>
/// <param name="Quality">JPEG 质量 0..1。</param>
/// <param name="RemoveLocation">不写 GPS（原图里的、用户改的都不写）。</param>
/// <param name="RemoveDeviceInfo">去掉相机和设备信息（品牌型号、镜头、序列号、MakerNote 等；见 <see cref="ExifBlock.RemoveDeviceInfo"/>）。</param>
public sealed record ExportOptions(int? MaxLongSide = null, float Quality = ExportOptions.HighQuality,
    bool RemoveLocation = false, bool RemoveDeviceInfo = false)
{
    public const float HighQuality = 0.95f;
    public const float StandardQuality = 0.85f;

    /// <summary>对话框里的尺寸选项（null = 原尺寸）。</summary>
    public static readonly int?[] SizeChoices = [null, 3840, 2048, 1080];

    public static ExportOptions Default { get; } = new();

    /// <summary>分享的默认值：去掉位置（第 2 节）。</summary>
    public static ExportOptions ShareDefault { get; } = new(RemoveLocation: true);

    /// <summary>缩到长边 <see cref="MaxLongSide"/> 后的尺寸（比原图小才缩）。</summary>
    public (int Width, int Height) TargetSize(int width, int height)
    {
        int longSide = Math.Max(width, height);
        if (MaxLongSide is not { } max || max <= 0 || longSide <= max) return (width, height);
        double s = (double)max / longSide;
        return (Math.Max(1, (int)Math.Round(width * s)), Math.Max(1, (int)Math.Round(height * s)));
    }

    /// <summary>和用户改过的日期位置合起来：去掉位置时，改过的位置也不写。</summary>
    public ExifOverrides? Combine(ExifOverrides? user)
    {
        if (!RemoveLocation) return user;
        return new ExifOverrides(user?.TakenAt, Location: null, RemoveLocation: true);
    }

    /// <summary>存设置用的短字符串：「2048|0.85|L|D」。读不懂时返回 <paramref name="fallback"/>。</summary>
    public string Serialize() =>
        $"{MaxLongSide?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""}|{Quality.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{(RemoveLocation ? "L" : "")}|{(RemoveDeviceInfo ? "D" : "")}";

    public static ExportOptions Parse(string? text, ExportOptions fallback)
    {
        var parts = text?.Split('|');
        if (parts is not { Length: 4 }) return fallback;
        int? max = int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var m) && m > 0 ? m : null;
        if (!float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var q) || q is <= 0 or > 1)
            return fallback;
        return new ExportOptions(max, q, parts[2] == "L", parts[3] == "D");
    }
}

/// <summary>导出文件名（第 3 节）：换成 .jpg；和原图同一个文件夹、同名时加「_导出」；重名加「 (2)」。</summary>
public static class ExportNaming
{
    public static string SameFolderSuffix => L("_导出");

    /// <summary>一张导出时保存对话框里建议的文件名（不带文件夹）。</summary>
    /// <param name="extension">新文件的扩展名（照片 .jpg，改过的视频 .mp4，原视频用原来的）。</param>
    public static string SuggestFileName(string sourcePath, string targetFolder, string extension = ".jpg")
    {
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var name = stem + extension;
        return SamePath(Path.Combine(targetFolder, name), sourcePath) ? stem + SameFolderSuffix + extension : name;
    }

    /// <summary>
    /// 批量导出到 <paramref name="folder"/> 时这张的完整路径：不和原图、已有文件、这一批里已经用掉的名字重复。
    /// <paramref name="taken"/> 记着这一批用掉的名字（调用方传同一个集合）。
    /// </summary>
    public static string UniquePath(string sourcePath, string folder, ISet<string> taken, Func<string, bool>? exists = null, string extension = ".jpg")
    {
        exists ??= File.Exists;
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        var first = Path.Combine(folder, stem + extension);
        if (SamePath(first, sourcePath)) stem += SameFolderSuffix;
        for (int n = 1; ; n++)
        {
            var path = Path.Combine(folder, n == 1 ? $"{stem}{extension}" : $"{stem} ({n}){extension}");
            if (!taken.Contains(path) && !exists(path) && !SamePath(path, sourcePath))
            {
                taken.Add(path);
                return path;
            }
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
