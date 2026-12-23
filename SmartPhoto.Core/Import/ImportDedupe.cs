namespace SmartPhoto.Core.Import;

/// <summary>导入记录（import_history 的一行）：哪台设备的哪个文件被导入到了哪里。</summary>
/// <param name="DeviceDate">设备给的日期（<see cref="DeviceItem.Date"/>），去重规则 2 用。</param>
public sealed record ImportRecord(
    string DeviceId,
    string DeviceName,
    string ItemKey,
    string FileName,
    long FileSize,
    DateTime? DeviceDate,
    string DestPath,
    DateTime ImportedAtUtc);

/// <summary>导入页上一项的状态。</summary>
public enum ImportStatus
{
    /// <summary>新的：默认勾选。</summary>
    New,
    /// <summary>这台设备上的这个文件导入过（规则 1）。</summary>
    ImportedFromThisDevice,
    /// <summary>别的设备导入过同名、同大小、同时间的文件（规则 2：换了手机、恢复了备份）。</summary>
    ImportedElsewhere,
    /// <summary>图库里已经有同名、同大小的文件（规则 3：以前用别的方式拷过来的）。</summary>
    InLibrary,
}

/// <summary>
/// 判断设备上的一项是不是已经导入过（式样书 3.5）。不算文件哈希：通过 USB 读完整文件太慢。
/// 规则（满足任一即「已导入」）：
///   1. 导入记录里有这台设备的同一个 key，并且大小相同；
///   2. 导入记录里有任意设备的「文件名 + 大小 + 日期（精确到秒）」相同的记录；
///   3. 图库里有「文件名 + 大小」相同的照片或视频。
/// 实况照片看照片那一个文件。
/// </summary>
public sealed class ImportDedupe
{
    private readonly string _deviceId;
    private readonly HashSet<(string Key, long Size)> _thisDevice = new(KeySizeComparer.Instance);
    private readonly HashSet<(string Name, long Size, long Second)> _anyDevice = new(NameSizeSecondComparer.Instance);
    private readonly HashSet<(string Name, long Size)> _library = new(KeySizeComparer.Instance);

    /// <param name="history">全部导入记录（所有设备）。</param>
    /// <param name="library">图库里的文件：(文件名, 大小)。见 <see cref="LibraryFiles"/>。</param>
    public ImportDedupe(string deviceId, IEnumerable<ImportRecord> history, IEnumerable<(string Name, long Size)> library)
    {
        _deviceId = deviceId;
        foreach (var r in history)
        {
            if (r.DeviceId == _deviceId) _thisDevice.Add((r.ItemKey, r.FileSize));
            if (r.DeviceDate is { } d) _anyDevice.Add((r.FileName, r.FileSize, Second(d)));
        }
        foreach (var f in library) _library.Add(f);
    }

    public ImportStatus Classify(ImportGroup group) => Classify(group.Main);

    public ImportStatus Classify(DeviceItem item)
    {
        if (_thisDevice.Contains((item.Key, item.Size))) return ImportStatus.ImportedFromThisDevice;
        if (_anyDevice.Contains((item.Name, item.Size, Second(item.Date)))) return ImportStatus.ImportedElsewhere;
        if (_library.Contains((item.Name, item.Size))) return ImportStatus.InLibrary;
        return ImportStatus.New;
    }

    /// <summary>图库里全部照片和视频的 (文件名, 大小)，给规则 3 用。</summary>
    public static IEnumerable<(string Name, long Size)> LibraryFiles(Timeline.TimelineIndex library)
    {
        foreach (var p in library.Photos) yield return (Path.GetFileName(p.RelativePath), p.FileSize);
    }

    private static long Second(DateTime d) => d.Ticks / TimeSpan.TicksPerSecond;

    private sealed class KeySizeComparer : IEqualityComparer<(string, long)>
    {
        public static KeySizeComparer Instance { get; } = new();
        public bool Equals((string, long) x, (string, long) y) =>
            x.Item2 == y.Item2 && string.Equals(x.Item1, y.Item1, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string, long) k) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Item1), k.Item2);
    }

    private sealed class NameSizeSecondComparer : IEqualityComparer<(string, long, long)>
    {
        public static NameSizeSecondComparer Instance { get; } = new();
        public bool Equals((string, long, long) x, (string, long, long) y) =>
            x.Item2 == y.Item2 && x.Item3 == y.Item3 && string.Equals(x.Item1, y.Item1, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string, long, long) k) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Item1), k.Item2, k.Item3);
    }
}
