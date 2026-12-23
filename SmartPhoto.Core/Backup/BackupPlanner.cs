using System.Globalization;
using SmartPhoto.Core.Sidecar;

namespace SmartPhoto.Core.Backup;

/// <summary>要打进包的一个文件。</summary>
/// <param name="Source">这台电脑上的完整路径。</param>
/// <param name="Entry">在包里的路径（用 / 分隔）。</param>
/// <param name="MTime">修改时间，UTC ticks。</param>
/// <param name="Fp">内容指纹（十六进制），没有时 null。</param>
public sealed record BackupFile(string Source, string Entry, long Size, long MTime, string? Fp, BackupFileKind Kind, long? PhotoId = null)
{
    /// <summary>数据库快照在清单里的 Source（不是真的路径：每次都重新打）。</summary>
    public const string DatabaseSource = "smartphoto:library.db";
    public const string DatabaseEntry = "SmartPhoto/library.db";
}

/// <summary>图库里的一个文件（<see cref="Storage.LibraryDatabase.GetBackupCandidates"/>）。</summary>
public sealed record BackupCandidate(
    long PhotoId, long FolderId, string FolderPath, string RelativePath, long Size, long MTime,
    byte[]? Fingerprint, DateTime TakenAt, bool Trashed, bool OnlineOnly = false)
{
    public string FullPath => Path.Combine(FolderPath, RelativePath);
}

/// <summary>
/// 备份什么（第 2 节第 1 步）：都是 null 时整个图库；给了的条件都要满足。默认不带「最近删除」（第 10 节第 7 条）。
/// 选出来的照片，同一文件夹里同名的（实况照片的视频部分、RAW + JPG）一起带上。
/// </summary>
public sealed record BackupSelection(
    IReadOnlySet<long>? FolderIds = null,
    IReadOnlySet<int>? Years = null,
    IReadOnlySet<long>? PhotoIds = null,
    bool IncludeTrash = false)
{
    public static BackupSelection All { get; } = new();
}

/// <summary>这次备份要做什么（和上次的清单比出来的）。</summary>
public sealed record BackupPlan(
    IReadOnlyList<BackupFile> ToPack,
    IReadOnlyList<BackupEntry> Carried,
    long BytesToPack,
    int Unchanged,
    int Moved,
    int Deleted,
    long DeletedBytes);

/// <summary>选文件、定包里的路径、算增量（第 3、4 节）。只做计算，不碰磁盘（sidecar / 文件夹那两个除外，见各自说明）。</summary>
public static class BackupPlanner
{
    public const string PhotosFolder = "照片";

    /// <summary>按条件选出要备份的照片，带上同名的伙伴文件，定好在包里的路径。</summary>
    public static List<BackupFile> Select(IReadOnlyList<BackupCandidate> candidates, BackupSelection selection)
    {
        var labels = FolderLabels(candidates.Select(c => (c.FolderId, c.FolderPath)));
        bool Allowed(BackupCandidate c) => selection.IncludeTrash || !c.Trashed;
        bool Picked(BackupCandidate c) =>
            Allowed(c)
            && (selection.FolderIds is null || selection.FolderIds.Contains(c.FolderId))
            && (selection.Years is null || selection.Years.Contains(c.TakenAt.Year))
            && (selection.PhotoIds is null || selection.PhotoIds.Contains(c.PhotoId));

        var picked = new HashSet<long>();
        var stems = new HashSet<(long, string)>();
        foreach (var c in candidates)
            if (Picked(c)) { picked.Add(c.PhotoId); stems.Add((c.FolderId, StemKey(c.RelativePath))); }
        // 伙伴：同一文件夹里同名不同扩展名（实况照片的 MOV、RAW + JPG）
        foreach (var c in candidates)
            if (!picked.Contains(c.PhotoId) && Allowed(c) && stems.Contains((c.FolderId, StemKey(c.RelativePath))))
                picked.Add(c.PhotoId);

        var files = new List<BackupFile>(picked.Count);
        foreach (var c in candidates)
        {
            if (!picked.Contains(c.PhotoId)) continue;
            var entry = PhotosFolder + "/" + labels[c.FolderId] + "/" + c.RelativePath.Replace('\\', '/');
            files.Add(new BackupFile(c.FullPath, entry, c.Size, c.MTime,
                c.Fingerprint is { Length: > 0 } fp ? Convert.ToHexStringLower(fp) : null, BackupFileKind.Photo, c.PhotoId));
        }
        return files;
    }

    private static string StemKey(string rel)
    {
        var ext = Path.GetExtension(rel);
        return (ext.Length == 0 ? rel : rel[..^ext.Length]).ToUpperInvariant();
    }

    /// <summary>
    /// 图库文件夹在包里的名字：「E:\Belinda\个人文件」→「E_Belinda_个人文件」，「\\nas\photos」→「nas_photos」。
    /// 两个文件夹撞名时后面的加「_id」。
    /// </summary>
    public static Dictionary<long, string> FolderLabels(IEnumerable<(long Id, string Path)> folders)
    {
        var result = new Dictionary<long, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, path) in folders.DistinctBy(f => f.Id).OrderBy(f => f.Id))
        {
            var label = Label(path);
            if (!used.Add(label)) { label += "_" + id.ToString(CultureInfo.InvariantCulture); used.Add(label); }
            result[id] = label;
        }
        return result;
    }

    private static string Label(string path)
    {
        var chars = path.Select(ch => ch is '\\' or '/' ? '_' : ch).Where(ch => ch != ':' && !Path.GetInvalidFileNameChars().Contains(ch)).ToArray();
        var s = new string(chars);
        while (s.Contains("__", StringComparison.Ordinal)) s = s.Replace("__", "_", StringComparison.Ordinal);
        s = s.Trim('_', ' ', '.');
        return s.Length == 0 ? L("图库") : s;
    }

    /// <summary>给照片加上旁边的 sidecar（有的话）。<paramref name="stat"/> 默认读磁盘。</summary>
    public static List<BackupFile> WithSidecars(IReadOnlyList<BackupFile> photos, Func<string, (long Size, long MTime)?>? stat = null)
    {
        stat ??= StatFile;
        var result = new List<BackupFile>(photos.Count + 16);
        foreach (var p in photos)
        {
            result.Add(p);
            if (p.Kind != BackupFileKind.Photo) continue;
            var side = SidecarFile.PathFor(p.Source);
            if (stat(side) is { } s)
                result.Add(new BackupFile(side, p.Entry + SidecarFile.Suffix, s.Size, s.MTime, null, BackupFileKind.Sidecar, p.PhotoId));
        }
        return result;
    }

    /// <summary>一个文件夹里的所有文件（LUT、私密相册的保险库），包里放在 <paramref name="entryPrefix"/> 下面。文件夹不存在时空。</summary>
    public static List<BackupFile> FromDirectory(string directory, string entryPrefix, BackupFileKind kind)
    {
        var result = new List<BackupFile>();
        if (!Directory.Exists(directory)) return result;
        foreach (var f in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
        {
            var rel = Path.GetRelativePath(directory, f.FullName).Replace('\\', '/');
            result.Add(new BackupFile(f.FullName, entryPrefix.TrimEnd('/') + "/" + rel, f.Length, f.LastWriteTimeUtc.Ticks, null, kind));
        }
        return result;
    }

    private static (long, long)? StatFile(string path)
    {
        var fi = new FileInfo(path);
        return fi.Exists ? (fi.Length, fi.LastWriteTimeUtc.Ticks) : null;
    }

    /// <summary>
    /// 和上次的清单比（第 4 节）：
    ///   · 路径、大小、修改时间都一样 → 不再打包（清单里照抄）；
    ///   · 路径不一样但内容指纹和大小一样（移动、改名了）→ 不再打包，清单里改成新路径；
    ///   · 别的 → 打包；数据库快照每次都打。
    /// 上次有、这次没有的 → 清单里标「已删除」，包里的不动。
    /// </summary>
    public static BackupPlan Plan(BackupManifest? previous, IReadOnlyList<BackupFile> files)
    {
        var prev = previous?.Entries ?? [];
        var byPath = new Dictionary<string, BackupEntry>(StringComparer.OrdinalIgnoreCase);
        var byFp = new Dictionary<(string, long), List<BackupEntry>>();
        foreach (var e in prev)
        {
            if (e.Kind == BackupFileKind.Database) continue;
            byPath[e.Source] = e;
            if (e.Fp is not null)
            {
                if (!byFp.TryGetValue((e.Fp, e.Size), out var list)) byFp[(e.Fp, e.Size)] = list = [];
                list.Add(e);
            }
        }

        var used = new HashSet<BackupEntry>(ReferenceEqualityComparer.Instance);
        var toPack = new List<BackupFile>();
        var carried = new List<BackupEntry>();
        int unchanged = 0, moved = 0;
        var pending = new List<BackupFile>();
        // 数据库快照：带了内容指纹、和上次的一样（相簿、人物名字等都没改）就不再打包
        var prevDb = prev.LastOrDefault(e => e.Kind == BackupFileKind.Database && !e.Deleted);

        // 先按路径对（路径没变的优先），再按指纹对（移动过的）
        foreach (var f in files)
        {
            if (f.Kind == BackupFileKind.Database && f.Fp is not null && prevDb is not null && prevDb.Fp == f.Fp && prevDb.Size == f.Size)
            {
                used.Add(prevDb);
                carried.Add(Carry(prevDb, f));
                unchanged++;
            }
            else if (f.Kind != BackupFileKind.Database && byPath.TryGetValue(f.Source, out var p) && !used.Contains(p) && p.Size == f.Size && p.MTime == f.MTime)
            {
                used.Add(p);
                carried.Add(Carry(p, f));
                unchanged++;
            }
            else pending.Add(f);
        }
        foreach (var f in pending)
        {
            if (f.Kind != BackupFileKind.Database && f.Fp is not null && byFp.TryGetValue((f.Fp, f.Size), out var list)
                && list.FirstOrDefault(e => !used.Contains(e)) is { } m)
            {
                used.Add(m);
                carried.Add(Carry(m, f));
                moved++;
            }
            else toPack.Add(f);
        }

        int deleted = 0;
        long deletedBytes = 0;
        var current = new HashSet<string>(files.Select(f => f.Source), StringComparer.OrdinalIgnoreCase);
        foreach (var e in prev)
        {
            if (e.Kind == BackupFileKind.Database || used.Contains(e)) continue;
            // 同一路径这次要重新打包（改过了）：旧的那份清单里不要了（包里的字节还在，以后「整理备份」时去掉）
            if (current.Contains(e.Source)) continue;
            if (!e.Deleted) { deleted++; deletedBytes += e.Size; }
            carried.Add(Clone(e, deleted: true));
        }

        // 数据库快照（改过时）放最前面
        toPack = [.. toPack.OrderByDescending(f => f.Kind == BackupFileKind.Database)];   // OrderBy 是稳定的，别的顺序不变
        return new BackupPlan(toPack, carried, toPack.Sum(f => f.Size), unchanged, moved, deleted, deletedBytes);
    }

    private static BackupEntry Carry(BackupEntry e, BackupFile now)
    {
        var c = Clone(e, deleted: false);
        c.Source = now.Source;
        c.MTime = now.MTime;
        c.PhotoId = now.PhotoId;
        c.Kind = now.Kind;
        c.Fp ??= now.Fp;
        return c;
    }

    private static BackupEntry Clone(BackupEntry e, bool deleted) => new()
    {
        Source = e.Source, Entry = e.Entry, Archive = e.Archive, Size = e.Size, MTime = e.MTime,
        Fp = e.Fp, Crc = e.Crc, Kind = e.Kind, PhotoId = e.PhotoId, Deleted = deleted,
    };

    /// <summary>这次的包名前缀：「SmartPhoto-2026-12-12」；同一天已经有包时编号接着往下（第 3 节）。返回前缀和第一个编号。</summary>
    public static (string BaseName, int FirstIndex) NextArchiveName(string folder, DateTime localNow)
    {
        var baseName = "SmartPhoto-" + localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int max = 0;
        if (Directory.Exists(folder))
            foreach (var f in Directory.EnumerateFiles(folder, baseName + "-*.zip"))
            {
                var tail = Path.GetFileNameWithoutExtension(f)[(baseName.Length + 1)..];
                if (int.TryParse(tail, NumberStyles.None, CultureInfo.InvariantCulture, out int n)) max = Math.Max(max, n);
            }
        return (baseName, max + 1);
    }
}
