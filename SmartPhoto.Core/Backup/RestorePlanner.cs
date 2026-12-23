using System.Globalization;

namespace SmartPhoto.Core.Backup;

/// <summary>恢复到哪里（第 4 节第 2 条）。</summary>
public enum RestoreTargetMode
{
    /// <summary>原来的位置（备份时的完整路径）。</summary>
    Original,
    /// <summary>另选一个文件夹：下面按备份里的结构放（「E_Belinda_个人文件\2019\IMG_0001.JPG」）。</summary>
    Folder,
}

/// <summary>一个文件恢复时怎么处理。</summary>
public enum RestoreAction
{
    /// <summary>拷回去。</summary>
    Copy,
    /// <summary>拷回去，但目标位置有同名、内容不同的文件：改名加「(恢复)」。</summary>
    CopyRenamed,
    /// <summary>图库里已经有这张（内容指纹一样）：不拷，合并用户数据时对上它。</summary>
    InLibrary,
    /// <summary>目标位置已经有一样的文件（大小、修改时间都一样；比如上次恢复到一半）：不拷。</summary>
    AlreadyThere,
    /// <summary>目标位置已经有这个文件（sidecar、LUT、私密相册）：不覆盖用户现在的。</summary>
    KeepExisting,
}

/// <summary>
/// 备份里的一个图库文件夹（包里「照片/」下面的一层）：恢复时按它选、按它定原来的位置。
/// </summary>
public sealed record RestoreFolder(string Label, string? OriginalPath, int Files, long Bytes, int DeletedFiles)
{
    /// <summary>原来的位置还能放（盘还在）。</summary>
    public bool OriginalAvailable => OriginalPath is not null && Path.GetPathRoot(OriginalPath) is { Length: > 0 } root && Directory.Exists(root);
}

public sealed record RestoreOptions(
    RestoreTargetMode Mode,
    /// <summary><see cref="RestoreTargetMode.Folder"/> 时的目标文件夹。</summary>
    string? TargetFolder = null,
    /// <summary>只恢复这些图库文件夹（<see cref="RestoreFolder.Label"/>）；null = 全部。</summary>
    IReadOnlySet<string>? Labels = null,
    /// <summary>也恢复备份时图库里已经删掉了的（清单里标「已删除」的）。默认不：恢复出来的是上次备份时的图库。</summary>
    bool IncludeDeleted = false,
    bool IncludeLuts = true,
    bool IncludeVault = true);

/// <summary>恢复的一个文件。</summary>
public sealed record RestoreItem(BackupEntry Entry, string Target, RestoreAction Action, long? CurrentPhotoId = null)
{
    public bool NeedsCopy => Action is RestoreAction.Copy or RestoreAction.CopyRenamed;
}

public sealed record RestorePlan(
    string BackupFolder,
    BackupManifest Manifest,
    IReadOnlyList<RestoreItem> Items,
    /// <summary>这些图库文件夹恢复完要在图库里（原来的位置或者选的文件夹；没在图库里的要加进去、扫描）。</summary>
    IReadOnlyList<string> LibraryRoots,
    /// <summary>备份里的数据库快照（合并用户数据用）；没有时 null。</summary>
    BackupEntry? Database,
    string? LutDirectory,
    string? VaultDirectory)
{
    public IEnumerable<RestoreItem> Photos => Items.Where(i => i.Entry.Kind == BackupFileKind.Photo);
    public int PhotosToCopy => Photos.Count(i => i.NeedsCopy);
    public int PhotosInLibrary => Photos.Count(i => i.Action is RestoreAction.InLibrary or RestoreAction.AlreadyThere);
    public int PhotosRenamed => Photos.Count(i => i.Action == RestoreAction.CopyRenamed);
    public long BytesToCopy => Items.Where(i => i.NeedsCopy).Sum(i => i.Entry.Size) + (Database?.Size ?? 0);
    /// <summary>要用到的包（按名字排）。</summary>
    public IReadOnlyList<string> Archives =>
        [.. Items.Where(i => i.NeedsCopy).Select(i => i.Entry.Archive).Append(Database?.Archive).OfType<string>().Distinct().Order(StringComparer.OrdinalIgnoreCase)];
    /// <summary>要用到、但备份文件夹里找不到的包。</summary>
    public IReadOnlyList<string> MissingArchives => [.. Archives.Where(a => !File.Exists(Path.Combine(BackupFolder, a)))];
}

/// <summary>算恢复要拷哪些、跳过哪些（第 4 节「恢复」）。会看目标位置上已经有的文件，但不写盘。</summary>
public static class RestorePlanner
{
    public static string RenameTag => L("恢复");

    /// <summary>备份里有哪些图库文件夹（按 label），各有多少；原来的路径从清单的 Source 推出来。</summary>
    public static IReadOnlyList<RestoreFolder> Folders(BackupManifest manifest)
    {
        var groups = new Dictionary<string, (string? Path, int Files, long Bytes, int Deleted)>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in manifest.Entries)
        {
            if (e.Kind != BackupFileKind.Photo || !TrySplit(e, out var label, out var original)) continue;
            groups.TryGetValue(label, out var g);
            g.Path ??= original;
            if (e.Deleted) g.Deleted++;
            else { g.Files++; g.Bytes += e.Size; }
            groups[label] = g;
        }
        return [.. groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Select(g => new RestoreFolder(g.Key, g.Value.Path, g.Value.Files, g.Value.Bytes, g.Value.Deleted))];
    }

    /// <summary>
    /// 包里的路径「照片/label/2019/IMG.JPG」拆成 label 和备份时的图库文件夹（Source 去掉相对路径那段）。
    /// </summary>
    private static bool TrySplit(BackupEntry e, out string label, out string? originalFolder)
    {
        label = "";
        originalFolder = null;
        var prefix = BackupPlanner.PhotosFolder + "/";
        if (!e.Entry.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = e.Entry[prefix.Length..];
        int slash = rest.IndexOf('/');
        if (slash <= 0) return false;
        label = rest[..slash];
        var rel = rest[(slash + 1)..].Replace('/', '\\');
        if (e.Source.Length > rel.Length + 1 && e.Source.EndsWith("\\" + rel, StringComparison.OrdinalIgnoreCase))
            originalFolder = e.Source[..^(rel.Length + 1)];
        return true;
    }

    /// <param name="library">现在图库里的文件（<see cref="Storage.LibraryDatabase.GetBackupCandidates"/>）：内容指纹一样的不拷。</param>
    /// <param name="lutDirectory">现在的 LUT 文件夹；<paramref name="vaultDirectory"/> 私密相册的保险库文件夹。</param>
    public static RestorePlan Plan(string backupFolder, BackupManifest manifest, RestoreOptions options,
        IReadOnlyList<BackupCandidate> library, string? lutDirectory, string? vaultDirectory)
    {
        if (options.Mode == RestoreTargetMode.Folder && string.IsNullOrWhiteSpace(options.TargetFolder))
            throw new ArgumentException(L("未选择恢复的目标文件夹。"), nameof(options));

        var byFp = new Dictionary<(string, long), BackupCandidate>();
        var byPath = new Dictionary<string, BackupCandidate>(StringComparer.OrdinalIgnoreCase);
        // 内容指纹是后台慢慢算的（找重复项时），很多照片还没有：再按「文件名 + 大小 + 修改时间」认（资源管理器拷来拷去这三样都不变）
        var byNameSizeTime = new Dictionary<(string, long, long), BackupCandidate>();
        foreach (var c in library)
        {
            if (c.Trashed) continue;
            if (c.Fingerprint is { Length: > 0 } fp) byFp.TryAdd((Convert.ToHexStringLower(fp), c.Size), c);
            byPath.TryAdd(c.FullPath, c);
            byNameSizeTime.TryAdd((Path.GetFileName(c.RelativePath).ToUpperInvariant(), c.Size, c.MTime), c);
        }

        // 照片：先定目标路径
        var photos = new List<(BackupEntry E, string Target, string Root)>();
        var roots = new List<string>();
        foreach (var e in manifest.Entries)
        {
            if (e.Kind != BackupFileKind.Photo || (e.Deleted && !options.IncludeDeleted)) continue;
            if (!TrySplit(e, out var label, out var originalFolder)) continue;
            if (options.Labels is not null && !options.Labels.Contains(label)) continue;
            string root, target;
            if (options.Mode == RestoreTargetMode.Original)
            {
                if (originalFolder is null) continue;   // 推不出原来的位置（不该有）
                root = originalFolder;
                target = e.Source;
            }
            else
            {
                root = Path.Combine(options.TargetFolder!, label);
                target = Path.Combine(root, e.Entry[(BackupPlanner.PhotosFolder.Length + label.Length + 2)..].Replace('/', '\\'));
            }
            photos.Add((e, target, root));
            if (!roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);
        }

        // 每个文件先看：图库里有没有（指纹 / 路径）、目标位置上有没有
        var items = new List<RestoreItem>();
        var firstPass = new List<(BackupEntry E, string Target, RestoreAction Action, long? Current)>();
        foreach (var (e, target, _) in photos)
        {
            if ((e.Fp is not null && byFp.TryGetValue((e.Fp, e.Size), out var same))
                || byNameSizeTime.TryGetValue((Path.GetFileName(e.Entry).ToUpperInvariant(), e.Size, e.MTime), out same))
                firstPass.Add((e, same.FullPath, RestoreAction.InLibrary, same.PhotoId));
            else if (File.Exists(target))
            {
                var fi = new FileInfo(target);
                bool identical = fi.Length == e.Size && fi.LastWriteTimeUtc.Ticks == e.MTime;
                long? current = byPath.TryGetValue(target, out var c) ? c.PhotoId : null;
                firstPass.Add(identical ? (e, target, RestoreAction.AlreadyThere, current) : (e, target, RestoreAction.CopyRenamed, null));
            }
            else firstPass.Add((e, target, RestoreAction.Copy, null));
        }

        // 改名按「同一文件夹里同名」一起改：实况照片的 HEIC 和 MOV 改完还是一对
        var renameStems = firstPass.Where(p => p.Action == RestoreAction.CopyRenamed).Select(p => StemKey(p.Target)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stemSuffix = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var photoTargets = new Dictionary<long, string>();   // 备份里的 photo id → 拷到哪里（sidecar 跟着它）
        foreach (var p in firstPass)
        {
            var (e, target, action, current) = p;
            if (action == RestoreAction.Copy && renameStems.Contains(StemKey(target))) action = RestoreAction.CopyRenamed;
            if (action == RestoreAction.CopyRenamed)
            {
                var key = StemKey(target);
                if (!stemSuffix.TryGetValue(key, out var suffix))
                    stemSuffix[key] = suffix = FreeSuffix(target, firstPass.Where(q => StemKey(q.Target).Equals(key, StringComparison.OrdinalIgnoreCase)).Select(q => q.Target));
                target = WithSuffix(target, suffix);
            }
            items.Add(new RestoreItem(e, target, action, current));
            if (e.PhotoId is { } id && action is RestoreAction.Copy or RestoreAction.CopyRenamed or RestoreAction.AlreadyThere) photoTargets[id] = target;   // 上次恢复到一半：sidecar 可能还没拷
        }

        // sidecar：只跟着要拷的照片走；目标位置已经有的不覆盖（那是现在这张照片的）
        foreach (var e in manifest.Entries)
        {
            if (e.Kind != BackupFileKind.Sidecar || e.Deleted || e.PhotoId is not { } id || !photoTargets.TryGetValue(id, out var photoTarget)) continue;
            var target = Sidecar.SidecarFile.PathFor(photoTarget);
            items.Add(new RestoreItem(e, target, File.Exists(target) ? RestoreAction.KeepExisting : RestoreAction.Copy));
        }

        // LUT、私密相册：放回程序的文件夹；已经有同名的不覆盖。私密相册现在已经有一个（有 vault.json）时整个不动
        bool vaultExists = vaultDirectory is not null && Directory.Exists(vaultDirectory) && Directory.EnumerateFileSystemEntries(vaultDirectory).Any();
        foreach (var e in manifest.Entries)
        {
            if (e.Deleted) continue;
            string? dir = e.Kind switch
            {
                BackupFileKind.Lut when options.IncludeLuts => lutDirectory,
                BackupFileKind.Vault when options.IncludeVault && !vaultExists => vaultDirectory,
                _ => null,
            };
            if (dir is null) continue;
            var prefix = e.Kind == BackupFileKind.Lut ? "SmartPhoto/luts/" : "SmartPhoto/private/";
            if (!e.Entry.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var target = Path.Combine(dir, e.Entry[prefix.Length..].Replace('/', '\\'));
            items.Add(new RestoreItem(e, target, File.Exists(target) ? RestoreAction.KeepExisting : RestoreAction.Copy));
        }

        var db = manifest.Entries.LastOrDefault(e => e.Kind == BackupFileKind.Database && !e.Deleted);
        return new RestorePlan(backupFolder, manifest, items, roots, db, lutDirectory,
            vaultExists ? null : vaultDirectory);
    }

    /// <summary>备份里有私密相册，但这台电脑上已经有一个（不会覆盖）。</summary>
    public static bool VaultSkipped(RestorePlan plan, RestoreOptions options) =>
        options.IncludeVault && plan.VaultDirectory is null && plan.Manifest.Entries.Any(e => e.Kind == BackupFileKind.Vault && !e.Deleted);

    private static string StemKey(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Length == 0 ? path : path[..^ext.Length];
    }

    private static string WithSuffix(string path, string suffix) =>
        StemKey(path) + suffix + Path.GetExtension(path);

    /// <summary>「 (恢复)」；这一组里有哪个名字已经被占了就「 (恢复 2)」…</summary>
    private static string FreeSuffix(string target, IEnumerable<string> group)
    {
        var members = group.ToList();
        for (int n = 1; ; n++)
        {
            var suffix = n == 1 ? $" ({RenameTag})" : string.Create(CultureInfo.InvariantCulture, $" ({RenameTag} {n})");
            if (!members.Any(m => File.Exists(WithSuffix(m, suffix)))) return suffix;
        }
    }
}
