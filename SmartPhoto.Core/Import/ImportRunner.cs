using SmartPhoto.Core.Metadata;

namespace SmartPhoto.Core.Import;

/// <summary>
/// 一台可以导入的设备（手机）。应用里用 Windows.Devices.Portable.StorageDevice 实现；测试里用内存里的假设备。
/// 缩略图、删除等只有界面用到的功能在实现类上，不在这里。
/// </summary>
public interface IDeviceSource
{
    /// <summary>稳定 ID：同一台手机每次连接都一样（导入记录的键）。</summary>
    string DeviceId { get; }

    /// <summary>「Apple iPhone」「Pixel 8」等。</summary>
    string DisplayName { get; }

    /// <summary>列出设备上的全部文件（progress 报告已找到的个数）。</summary>
    Task<IReadOnlyList<DeviceItem>> ListItemsAsync(IProgress<int>? progress, CancellationToken ct);

    /// <summary>把一个文件复制到电脑上的 <paramref name="destinationPath"/>（文件夹已存在；同名文件覆盖）。</summary>
    Task CopyToAsync(DeviceItem item, string destinationPath, CancellationToken ct);
}

/// <param name="GroupsDone">已处理（成功、跳过、失败都算）的项数。</param>
public sealed record ImportProgress(int GroupsDone, int GroupsTotal, long BytesDone, long BytesTotal, string? Current);

public enum ImportOutcome
{
    /// <summary>全部处理完（可能有个别失败）。</summary>
    Completed,
    Cancelled,
    /// <summary>连续失败太多，多半是手机断开了或者锁屏了：停止。</summary>
    DeviceLost,
    /// <summary>没开始：目标盘空间不够。</summary>
    NotEnoughSpace,
}

public sealed record ImportedGroup(ImportGroup Group, string MainPath, string? LiveVideoPath, bool AlreadyExisted);

public sealed record FailedGroup(ImportGroup Group, string Reason);

public sealed record ImportResult(
    ImportOutcome Outcome,
    IReadOnlyList<ImportedGroup> Imported,
    IReadOnlyList<FailedGroup> Failed,
    long NeededBytes = 0,
    long FreeBytes = 0)
{
    /// <summary>真正复制进来的（不含目标位置已有、直接跳过的）。</summary>
    public int CopiedCount => Imported.Count(i => !i.AlreadyExisted);
    public int ExistingCount => Imported.Count(i => i.AlreadyExisted);
}

/// <summary>
/// 按计划把选中的项导入到 <c>&lt;根&gt;\yyyy\MM\</c>（式样书 3.4）：
///   1. 复制到根下的隐藏临时目录 .smartphoto-import\&lt;会话&gt;\；
///   2. 大小和设备上报的一致才算完整；
///   3. 从文件里读拍摄时间（读不到用设备给的日期）决定月份文件夹，实况视频跟着照片走；
///   4. 改名移到最终位置（同一个盘，很快），写导入记录——到这一步这一项才算成功；
///   5. 结束（完成、取消、出错）时删掉临时目录：半截文件不会留在图库里。
/// 单项失败记下来继续；连续 <see cref="MaxConsecutiveFailures"/> 项失败就停（手机断开、锁屏）。
/// </summary>
public sealed class ImportRunner
{
    public const int MaxConsecutiveFailures = 3;

    private readonly IDeviceSource _device;
    private readonly string _root;
    private readonly Action<IReadOnlyList<ImportRecord>> _recordSink;
    private readonly Func<string, long> _freeSpace;

    /// <param name="root">目标根文件夹（会自动创建）。</param>
    /// <param name="recordSink">写导入记录（每成功一项写一次，崩溃也不会丢）。</param>
    /// <param name="freeSpace">目标盘剩余空间；默认用 DriveInfo。</param>
    public ImportRunner(IDeviceSource device, string root, Action<IReadOnlyList<ImportRecord>> recordSink, Func<string, long>? freeSpace = null)
    {
        _device = device;
        _root = Path.GetFullPath(root);
        _recordSink = recordSink;
        _freeSpace = freeSpace ?? (p => new DriveInfo(Path.GetPathRoot(p)!).AvailableFreeSpace);
    }

    public async Task<ImportResult> RunAsync(IReadOnlyList<ImportGroup> groups, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(_root);
        long total = groups.Sum(g => g.TotalSize);
        long free = _freeSpace(_root);
        if (!ImportPlanner.HasEnoughSpace(total, free))
            return new ImportResult(ImportOutcome.NotEnoughSpace, [], [], total, free);

        var staging = ImportPlanner.StagingFolder(_root, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(staging);
        HideStagingRoot();

        var imported = new List<ImportedGroup>();
        var failed = new List<FailedGroup>();
        var outcome = ImportOutcome.Completed;
        long bytesDone = 0;
        int consecutiveFailures = 0;
        try
        {
            for (int i = 0; i < groups.Count; i++)
            {
                if (ct.IsCancellationRequested) { outcome = ImportOutcome.Cancelled; break; }
                var g = groups[i];
                progress?.Report(new ImportProgress(i, groups.Count, bytesDone, total, g.Main.Name));
                try
                {
                    imported.Add(await ImportOneAsync(g, Path.Combine(staging, i.ToString()), ct));
                    consecutiveFailures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    outcome = ImportOutcome.Cancelled;
                    break;
                }
                catch (Exception ex)
                {
                    failed.Add(new FailedGroup(g, ex.Message));
                    if (++consecutiveFailures >= MaxConsecutiveFailures) { outcome = ImportOutcome.DeviceLost; break; }
                }
                bytesDone += g.TotalSize;
            }
            progress?.Report(new ImportProgress(imported.Count + failed.Count, groups.Count, bytesDone, total, null));
        }
        finally
        {
            TryDeleteDirectory(staging);
            TryDeleteEmptyStagingRoot();
        }
        return new ImportResult(outcome, imported, failed, total, free);
    }

    private async Task<ImportedGroup> ImportOneAsync(ImportGroup g, string groupStaging, CancellationToken ct)
    {
        Directory.CreateDirectory(groupStaging);
        try
        {
            var main = await CopyVerifiedAsync(g.Main, groupStaging, ct);
            var live = g.LiveVideo is null ? null : await CopyVerifiedAsync(g.LiveVideo, groupStaging, ct);

            var date = ReadCaptureDate(main, g.IsVideo) ?? g.Date;
            var placement = ImportPlanner.Place(_root, date, g.Main.Name, g.Main.Size, g.LiveVideo?.Name, copiedMain: main);
            ImportedGroup result;
            switch (placement)
            {
                case ImportPlacement.AlreadyThere there:
                    result = new ImportedGroup(g, there.ExistingPath,
                        g.LiveVideo is null ? null : Path.ChangeExtension(there.ExistingPath, Path.GetExtension(g.LiveVideo.Name)), AlreadyExisted: true);
                    break;
                case ImportPlacement.Place place:
                    Directory.CreateDirectory(Path.GetDirectoryName(place.MainPath)!);
                    File.Move(main, place.MainPath);
                    if (live is not null)
                    {
                        try { File.Move(live, place.LiveVideoPath!); }
                        catch
                        {
                            // 视频没放成功：照片也撤回来，实况照片不能只进来一半
                            File.Move(place.MainPath, main);
                            throw;
                        }
                    }
                    result = new ImportedGroup(g, place.MainPath, place.LiveVideoPath, AlreadyExisted: false);
                    break;
                default:
                    throw new InvalidOperationException();
            }

            var now = DateTime.UtcNow;
            var records = new List<ImportRecord> { Record(g.Main, result.MainPath, now) };
            if (g.LiveVideo is not null) records.Add(Record(g.LiveVideo, result.LiveVideoPath ?? result.MainPath, now));
            _recordSink(records);
            return result;
        }
        finally
        {
            TryDeleteDirectory(groupStaging);
        }
    }

    private ImportRecord Record(DeviceItem item, string dest, DateTime nowUtc) =>
        new(_device.DeviceId, _device.DisplayName, item.Key, item.Name, item.Size, item.Date, dest, nowUtc);

    /// <summary>复制到临时目录，大小对不上就当失败（拔线、截断）。</summary>
    private async Task<string> CopyVerifiedAsync(DeviceItem item, string folder, CancellationToken ct)
    {
        var path = Path.Combine(folder, item.Name);
        await _device.CopyToAsync(item, path, ct);
        var size = File.Exists(path) ? new FileInfo(path).Length : -1;
        if (size != item.Size)
            throw new IOException(L($"{item.Name} 复制不完整（{Math.Max(size, 0):N0} / {item.Size:N0} 字节）"));
        return path;
    }

    /// <summary>从复制下来的文件里读拍摄时间；只有文件时间、读不出来时返回 null（用设备给的日期）。</summary>
    public static DateTime? ReadCaptureDate(string path, bool isVideo)
    {
        try
        {
            var mtime = File.GetLastWriteTimeUtc(path);
            var meta = isVideo ? VideoMetadataReader.Read(path, mtime, out _) : PhotoMetadataReader.Read(path, mtime);
            return meta.TakenAtSource == TakenAtSource.FileModified ? null : meta.TakenAt;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>上次导入被强制中断（应用被杀、断电）留下的临时目录：启动时清掉。正在导入时不要调。</summary>
    public static void CleanupStaleStaging(string root)
    {
        var staging = ImportPlanner.StagingRoot(root);
        if (Directory.Exists(staging)) TryDeleteDirectory(staging);
    }

    private void HideStagingRoot()
    {
        try
        {
            var dir = new DirectoryInfo(ImportPlanner.StagingRoot(_root));
            dir.Attributes |= FileAttributes.Hidden;
        }
        catch (Exception) { }
    }

    private void TryDeleteEmptyStagingRoot()
    {
        var dir = ImportPlanner.StagingRoot(_root);
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception) { }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception) { }
    }
}
