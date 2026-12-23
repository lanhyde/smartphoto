namespace SmartPhoto.Core.Import;

/// <summary>
/// 手机上的一个文件（列设备时得到）。时间都是「墙上时间」（Kind = Unspecified），和图库里的拍摄时间一致。
/// </summary>
/// <param name="Key">设备内的 key：同一台设备上同一个文件每次列出来都一样（见 <see cref="MakeKey"/>）。</param>
/// <param name="Folder">设备上的文件夹（iPhone 是「202512_a」这样的月份文件夹）。</param>
/// <param name="Name">文件名，如 IMG_7165.HEIC。</param>
/// <param name="TakenAt">设备给的拍摄时间（照片一般有，视频一般没有）。</param>
/// <param name="Modified">设备给的修改时间（iPhone 上等于拍摄时间）。</param>
public sealed record DeviceItem(string Key, string Folder, string Name, long Size, DateTime? TakenAt, DateTime Modified)
{
    /// <summary>导入页分组、去重用的日期：拍摄时间，没有就用修改时间。</summary>
    public DateTime Date => TakenAt ?? Modified;

    public string Stem => Path.GetFileNameWithoutExtension(Name);

    /// <summary>
    /// iPhone 通过 USB 不给设备内的持久 ID：用「文件夹/文件名/大小」当 key。
    /// 同一张照片不会换文件夹，文件被编辑后大小会变（当作新文件，符合预期）。
    /// </summary>
    public static string MakeKey(string folder, string name, long size) => $"{folder}/{name}/{size}";
}

/// <summary>
/// 导入页上的一格：一张照片或一个视频；实况照片是照片 + 同名的 MOV，算一项、一起导入。
/// </summary>
public sealed record ImportGroup(DeviceItem Main, DeviceItem? LiveVideo, MediaType MediaType)
{
    public bool IsLive => LiveVideo is not null;
    public bool IsVideo => MediaType == MediaType.Video;
    public DateTime Date => Main.Date;
    public long TotalSize => Main.Size + (LiveVideo?.Size ?? 0);

    /// <summary>这一项包含的全部文件（照片在前）。</summary>
    public IEnumerable<DeviceItem> Files => LiveVideo is null ? [Main] : [Main, LiveVideo];
}

public static class ImportCatalog
{
    /// <summary>可以当实况照片主体的格式（iPhone 的 HEIC，以及「兼容」模式下的 JPG）。</summary>
    private static bool IsLivePhotoFormat(string format) => format is "heic" or "jpg";

    /// <summary>
    /// 把设备上的文件整理成导入项：不支持的格式（.AAE 编辑记录等）跳过；
    /// 同一文件夹里同名的照片 + MOV 配成实况照片；按日期从新到旧排。
    /// </summary>
    public static List<ImportGroup> Build(IEnumerable<DeviceItem> items)
    {
        var supported = new List<(DeviceItem Item, string Format)>();
        foreach (var it in items)
            if (SupportedFormats.TryGetFormat(it.Name, out var fmt)) supported.Add((it, fmt));

        // (文件夹, 主文件名) → 同名的 MOV
        var movs = new Dictionary<(string, string), DeviceItem>(StemComparer.Instance);
        foreach (var (it, fmt) in supported)
            if (fmt == "mov") movs.TryAdd((it.Folder, it.Stem), it);

        var paired = new HashSet<DeviceItem>(ReferenceEqualityComparer.Instance);
        var groups = new List<ImportGroup>(supported.Count);
        foreach (var (it, fmt) in supported)
        {
            if (SupportedFormats.IsVideo(fmt)) continue;
            DeviceItem? live = null;
            if (IsLivePhotoFormat(fmt) && movs.TryGetValue((it.Folder, it.Stem), out var mov) && paired.Add(mov))
                live = mov;
            groups.Add(new ImportGroup(it, live, MediaType.Photo));
        }
        foreach (var (it, fmt) in supported)
            if (SupportedFormats.IsVideo(fmt) && !paired.Contains(it))
                groups.Add(new ImportGroup(it, null, MediaType.Video));

        groups.Sort((a, b) =>
        {
            int c = b.Date.CompareTo(a.Date);
            return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(b.Main.Name, a.Main.Name);
        });
        return groups;
    }

    private sealed class StemComparer : IEqualityComparer<(string Folder, string Stem)>
    {
        public static StemComparer Instance { get; } = new();
        public bool Equals((string Folder, string Stem) x, (string Folder, string Stem) y) =>
            string.Equals(x.Folder, y.Folder, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Stem, y.Stem, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Folder, string Stem) k) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Folder), StringComparer.OrdinalIgnoreCase.GetHashCode(k.Stem));
    }
}
