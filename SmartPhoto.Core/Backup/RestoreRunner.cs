using System.IO.Compression;
using System.IO.Hashing;

namespace SmartPhoto.Core.Backup;

public sealed record RestoreProgress(long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? Archive);

public sealed record RestoreResult(
    /// <summary>拷回去了的（照片、sidecar、LUT、私密相册）。</summary>
    IReadOnlyList<RestoreItem> Copied,
    /// <summary>没恢复成的：包找不到、包里没有、CRC 不对、写不了。</summary>
    IReadOnlyList<(RestoreItem Item, string Reason)> Failed,
    /// <summary>数据库快照拿出来了没有（合并用户数据要用）。</summary>
    bool DatabaseExtracted);

/// <summary>
/// 按恢复计划从包里把文件拿出来（第 4 节）。每个文件先写成临时文件，边写边算 CRC，和清单里的对上了才改成正式的名字，
/// 修改时间改回备份时的（下次增量备份靠路径 + 大小 + 修改时间认出它）。坏的、找不到的跳过并记下来。
/// 取消时正在拿的那个临时文件删掉；已经拿出来的留着，再恢复一次会认出来（<see cref="RestoreAction.AlreadyThere"/>）。
/// </summary>
public static class RestoreRunner
{
    public const string TempSuffix = ".smartphoto-restore";

    /// <summary>Windows 的文件时间从 1601 年开始；比这早的（坏的清单）不设。</summary>
    private static readonly long MinFileTime = new DateTime(1601, 1, 2, 0, 0, 0, DateTimeKind.Utc).Ticks;

    /// <param name="databaseFile">数据库快照拿到这里（覆盖）；null = 不拿。</param>
    public static RestoreResult Run(RestorePlan plan, string? databaseFile, IProgress<RestoreProgress>? progress = null, CancellationToken ct = default)
    {
        var todo = plan.Items.Where(i => i.NeedsCopy).ToList();
        var copied = new List<RestoreItem>();
        var failed = new List<(RestoreItem, string)>();
        long total = todo.Sum(i => i.Entry.Size) + (databaseFile is not null ? plan.Database?.Size ?? 0 : 0), done = 0;
        int filesTotal = todo.Count, filesDone = 0;
        bool dbOk = false;

        var byArchive = todo.GroupBy(i => i.Entry.Archive, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        if (databaseFile is not null && plan.Database is { } dbEntry && !byArchive.ContainsKey(dbEntry.Archive))
            byArchive[dbEntry.Archive] = [];

        foreach (var archiveName in byArchive.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var items = byArchive[archiveName];
            var path = Path.Combine(plan.BackupFolder, archiveName);
            ZipArchive zip;
            try { zip = ZipFile.OpenRead(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                string why = File.Exists(path) ? L($"无法打开 {archiveName}（{ex.Message}）") : L($"备份文件夹中缺少 {archiveName}");
                foreach (var i in items) { failed.Add((i, why)); done += i.Entry.Size; filesDone++; }
                continue;
            }
            using (zip)
            {
                var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
                foreach (var z in zip.Entries) entries.TryAdd(z.FullName, z);

                if (databaseFile is not null && plan.Database is { } db && db.Archive.Equals(archiveName, StringComparison.OrdinalIgnoreCase))
                {
                    dbOk = entries.TryGetValue(db.Entry, out var z) && Extract(z, db, databaseFile, n => { done += n; Report(); }, ct) is null;
                }

                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    long before = done;
                    string? error;
                    if (!entries.TryGetValue(item.Entry.Entry, out var z)) error = L($"{archiveName} 中不存在此文件");
                    else if (File.Exists(item.Target)) error = L("目标位置已存在同名文件");   // 计划以后才出现的
                    else error = Extract(z, item.Entry, item.Target, n => { done += n; Report(); }, ct);
                    if (error is null) copied.Add(item);
                    else failed.Add((item, error));
                    done = before + item.Entry.Size;
                    filesDone++;
                    Report();
                }
            }

            void Report() => progress?.Report(new RestoreProgress(done, total, filesDone, filesTotal, archiveName));
        }
        return new RestoreResult(copied, failed, dbOk);
    }

    /// <summary>拿出一个文件；成功返回 null，失败返回原因（临时文件已删）。取消照样抛出。</summary>
    private static string? Extract(ZipArchiveEntry z, BackupEntry e, string target, Action<long> progress, CancellationToken ct)
    {
        var tmp = target + TempSuffix;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var crc = new Crc32();
            long written = 0;
            using (var src = z.Open())
            using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buf = new byte[1 << 20];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    dst.Write(buf, 0, n);
                    crc.Append(buf.AsSpan(0, n));
                    written += n;
                    progress(n);
                }
            }
            if (written != e.Size || crc.GetCurrentHashAsUInt32() != e.Crc)
            {
                File.Delete(tmp);
                return L("备份中的此文件已损坏（校验不符）");
            }
            if (e.MTime > MinFileTime) File.SetLastWriteTimeUtc(tmp, new DateTime(e.MTime, DateTimeKind.Utc));
            File.Move(tmp, target, overwrite: e.Kind == BackupFileKind.Database);
            return null;
        }
        catch (OperationCanceledException)
        {
            TryDelete(tmp);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDelete(tmp);
            return L("无法写入：") + ex.Message;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
