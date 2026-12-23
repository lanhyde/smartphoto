using System.Diagnostics;
using System.IO.Enumeration;
using System.Threading.Channels;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Scanning;

/// <summary>
/// 增量扫描流水线：
///   枚举文件（1 线程） → 与库对比 → 读元数据（N 线程） → 批量写库（1 线程）
/// 各阶段之间用有容量上限的 Channel 连接，内存占用有上限。
/// 一个实例同一时间只跑一次扫描。
/// </summary>
public sealed class LibraryScanner
{
    private const int BatchSize = 500;
    private static readonly TimeSpan s_batchFlushInterval = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan s_progressInterval = TimeSpan.FromMilliseconds(150);

    private readonly LibraryDatabase _db;
    private readonly int _readerCount;
    private int _running;

    public LibraryScanner(LibraryDatabase db, int? readerCount = null)
    {
        _db = db;
        _readerCount = readerCount ?? Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    }

    /// <summary>扫描时读照片旁边的 sidecar（设置里的开关；docs/design/sidecar.md 3.2）。</summary>
    public bool ReadSidecars { get; set; } = true;

    /// <summary>读 sidecar 出错（坏文件、新版本）时的日志。</summary>
    public Action<string, Exception?>? Log { get; set; }

    private sealed class Counters
    {
        public int Found, Unchanged, Queued, Written, Removed, Errors, SidecarsRead;
    }

    private readonly record struct Candidate(string FullPath, string RelativePath, long Size, DateTime ModifiedUtc, string Format, bool OnlineOnly);

    /// <summary>
    /// 网盘「仅在线」的占位文件（docs/design/folder-watch.md）：读内容就会整个下载。
    /// RECALL_ON_DATA_ACCESS（OneDrive 等的云文件）、RECALL_ON_OPEN、OFFLINE。
    /// </summary>
    public static bool IsOnlineOnly(FileAttributes a) => ((int)a & (0x400000 | 0x40000 | (int)FileAttributes.Offline)) != 0;

    /// <summary>扫描指定文件夹（默认全部）。进度回调会被节流，UI 线程可以直接用。</summary>
    public async Task<ScanProgress> ScanAsync(
        IReadOnlyList<LibraryFolder>? folders = null,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            throw new InvalidOperationException(L("已有扫描正在进行。"));

        var sw = Stopwatch.StartNew();
        var c = new Counters();
        folders ??= _db.GetFolders();
        int foldersDone = 0;
        string? current = null;
        var phase = ScanPhase.Enumerating;
        var messages = new List<string>();

        ScanProgress Snapshot(ScanPhase p, string? msg = null) => new()
        {
            Phase = p,
            CurrentFolder = current,
            FoldersDone = foldersDone,
            FoldersTotal = folders.Count,
            Found = Volatile.Read(ref c.Found),
            Unchanged = Volatile.Read(ref c.Unchanged),
            Queued = Volatile.Read(ref c.Queued),
            Written = Volatile.Read(ref c.Written),
            Removed = Volatile.Read(ref c.Removed),
            Errors = Volatile.Read(ref c.Errors),
            SidecarsRead = Volatile.Read(ref c.SidecarsRead),
            Elapsed = sw.Elapsed,
            Message = msg,
        };

        // 定时上报进度，而不是每个文件都报，避免把 UI 线程淹没
        using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progressTask = progress is null ? Task.CompletedTask : Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(s_progressInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(progressCts.Token))
                    progress.Report(Snapshot(phase));
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            foreach (var folder in folders)
            {
                ct.ThrowIfCancellationRequested();
                current = folder.Path;

                if (!System.IO.Directory.Exists(folder.Path))
                {
                    // 移动硬盘没插、网络盘断开：跳过，绝对不要把照片标成已删除
                    messages.Add(L($"未找到文件夹，已跳过：{folder.Path}"));
                    foldersDone++;
                    continue;
                }

                await ScanFolderAsync(folder, c, ct);
                _db.SetFolderScanned(folder.Id, DateTime.UtcNow);
                foldersDone++;
            }

            phase = ScanPhase.Completed;
            return Snapshot(ScanPhase.Completed, messages.Count > 0 ? string.Join("\n", messages) : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            phase = ScanPhase.Cancelled;
            return Snapshot(ScanPhase.Cancelled);
        }
        catch (Exception ex)
        {
            phase = ScanPhase.Failed;
            return Snapshot(ScanPhase.Failed, ex.Message);
        }
        finally
        {
            // 照片和视频都扫完（或中途取消）后，再统一判断哪些 MOV 是实况照片的视频部分（可能跨文件夹配对）
            try { _db.RefreshCompanions(); } catch (Exception ex) { messages.Add(L("实况照片 / RAW 配对失败：") + ex.Message); }
            progressCts.Cancel();
            await progressTask;
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task ScanFolderAsync(LibraryFolder folder, Counters c, CancellationToken ct)
    {
        var existing = _db.LoadFileStates(folder.Id);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sidecars = new List<(string FullPath, string RelativePath, DateTime ModifiedUtc)>();
        var onlineFlips = new List<(long Id, bool OnlineOnly)>();

        var toRead = Channel.CreateBounded<Candidate>(new BoundedChannelOptions(512)
        {
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var toWrite = Channel.CreateBounded<PhotoFileRecord>(new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        // 内部 token：任何一个阶段失败都要让其它阶段停下来，否则会互相等死
        using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stageCts.Token;

        var producer = Task.Run(async () =>
        {
            try
            {
                foreach (var (full, size, mtime, format, online) in EnumerateFiles(folder.Path))
                {
                    token.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(folder.Path, full);
                    if (format.Length == 0)
                    {
                        // 照片旁边的 sidecar：照片都入库之后再读
                        sidecars.Add((full, rel, mtime));
                        continue;
                    }
                    seen.Add(rel);
                    Interlocked.Increment(ref c.Found);

                    if (existing.TryGetValue(rel, out var st) && !st.IsDeleted
                        && st.Size == size && st.MTimeTicks == mtime.Ticks)
                    {
                        // 内容没变，只是网盘下载下来了 / 又「释放空间」了：只改标记，读过的元数据和缩略图都留着
                        if (st.OnlineOnly != online) onlineFlips.Add((st.Id, online));
                        // 用当前版本的读取逻辑读过的；或者是仅在线的（读不了，等变成本地的再读）：跳过
                        if (st.MetaRev >= RevisionFor(format) || online)
                        {
                            Interlocked.Increment(ref c.Unchanged);
                            continue;
                        }
                    }

                    Interlocked.Increment(ref c.Queued);
                    await toRead.Writer.WriteAsync(new Candidate(full, rel, size, mtime, format, online), token);
                }
                toRead.Writer.Complete();
            }
            catch (Exception ex)
            {
                toRead.Writer.Complete(ex);
                throw;
            }
        }, token);

        var readers = Enumerable.Range(0, _readerCount).Select(_ => Task.Run(async () =>
        {
            await foreach (var cand in toRead.Reader.ReadAllAsync(token))
            {
                if (cand.OnlineOnly)
                {
                    // 仅在线：不读内容（会整个下载），时间按文件名里的日期或文件时间；meta_rev = 0，变成本地后重读
                    var guess = FileNameDate.Apply(PhotoMetadataReader.Fallback(cand.ModifiedUtc), cand.FullPath, cand.ModifiedUtc);
                    await toWrite.Writer.WriteAsync(
                        new PhotoFileRecord(folder.Id, cand.RelativePath, cand.Size, cand.ModifiedUtc, cand.Format, guess, 0, OnlineOnly: true), token);
                    continue;
                }
                var meta = ReadMetadata(cand.FullPath, cand.Format, cand.ModifiedUtc, out bool ok);
                if (!ok) Interlocked.Increment(ref c.Errors);
                await toWrite.Writer.WriteAsync(
                    new PhotoFileRecord(folder.Id, cand.RelativePath, cand.Size, cand.ModifiedUtc, cand.Format, meta,
                        RevisionFor(cand.Format)), token);
            }
        }, token)).ToArray();

        var readersDone = Task.WhenAll(readers).ContinueWith(
            t => toWrite.Writer.Complete(t.Exception?.GetBaseException()),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var writer = Task.Run(async () =>
        {
            var batch = new List<PhotoFileRecord>(BatchSize);
            var lastFlush = Stopwatch.StartNew();
            var reader = toWrite.Reader;

            void Flush()
            {
                if (batch.Count == 0) return;
                _db.UpsertPhotos(batch);
                Interlocked.Add(ref c.Written, batch.Count);
                batch.Clear();
                lastFlush.Restart();
            }

            while (await reader.WaitToReadAsync(token))
            {
                while (reader.TryRead(out var rec))
                {
                    batch.Add(rec);
                    if (batch.Count >= BatchSize) Flush();
                }
                // 文件来得慢时也定时落盘，界面上能更早看到结果
                if (lastFlush.Elapsed >= s_batchFlushInterval) Flush();
            }
            Flush();
        }, token);

        try
        {
            await Task.WhenAll(producer, readersDone, writer);
        }
        catch
        {
            stageCts.Cancel();
            // 等所有阶段真正退出后再把异常抛出去
            try { await Task.WhenAll(producer, Task.WhenAll(readers), writer); } catch { }
            throw;
        }

        // 只有完整枚举完一个文件夹，才能判断哪些文件不见了
        var gone = new List<long>();
        foreach (var (rel, st) in existing)
        {
            if (!st.IsDeleted && !seen.Contains(rel))
                gone.Add(st.Id);
        }
        _db.MarkDeleted(gone);
        Interlocked.Add(ref c.Removed, gone.Count);
        _db.SetOnlineOnly(onlineFlips);
        Interlocked.Add(ref c.Written, onlineFlips.Count);   // 算作有变化：界面要刷新（云图标、缩略图）

        if (ReadSidecars && sidecars.Count > 0) ApplySidecars(folder, sidecars, c, ct);
    }

    /// <summary>
    /// 读这个文件夹里的 sidecar（docs/design/sidecar.md 3.2）：自己写的（修改时间对得上）跳过；
    /// 和数据库一样的只记下修改时间；不一样时谁的修改时间新用谁的（sidecar 新就读进来，数据库新就标「待写」覆盖回去）。
    /// 对不上照片的 sidecar 不管。
    /// </summary>
    private void ApplySidecars(LibraryFolder folder, List<(string FullPath, string RelativePath, DateTime ModifiedUtc)> sidecars,
        Counters c, CancellationToken ct)
    {
        var states = _db.LoadSidecarStates(folder.Id);
        var reread = new List<PhotoFileRecord>();
        foreach (var (full, rel, mtime) in sidecars)
        {
            ct.ThrowIfCancellationRequested();
            if (!states.TryGetValue(SidecarFile.PhotoPathOf(rel), out var st)) continue;
            if (st.SidecarMTimeTicks == mtime.Ticks) continue;

            var (status, data) = SidecarFile.Read(full);
            if (status != SidecarReadStatus.Ok || data is null)
            {
                if (status != SidecarReadStatus.Missing)
                {
                    Log?.Invoke($"sidecar 没有读（{(status == SidecarReadStatus.TooNew ? L("由新版本写入") : L("格式不正确"))}）：{full}", null);
                    _db.MarkSidecarSeen(st.Id, mtime.Ticks);
                }
                continue;
            }

            if (_db.GetUserData(st.Id) is { } current && current.SameContent(data))
            {
                _db.MarkSidecarSeen(st.Id, mtime.Ticks);
                continue;
            }
            if (st.UserDataAtTicks is { } local && local >= data.UpdatedAtUtc.Ticks)
            {
                _db.MarkSidecarDirty(st.Id);
                continue;
            }

            if (_db.ApplySidecar(st.Id, data, mtime.Ticks))
            {
                var photoRel = SidecarFile.PhotoPathOf(rel);
                if (SupportedFormats.TryGetFormat(photoRel, out var fmt)
                    && ReadRecord(folder.Id, folder.Path, photoRel, fmt) is { } rec)
                    reread.Add(rec);
            }
            Interlocked.Increment(ref c.SidecarsRead);
        }
        _db.UpsertPhotos(reread);
    }

    /// <summary>
    /// 读一个文件的元数据。读不出来（文件损坏、格式不认识、被占用）时 <paramref name="ok"/> = false，
    /// 仍然返回用文件时间兜底的结果，照片照样入库。文件里没有拍摄时间时用文件名里的日期（<see cref="FileNameDate"/>）。
    /// </summary>
    public static PhotoMetadata ReadMetadata(string fullPath, string format, DateTime modifiedUtc, out bool ok)
    {
        PhotoMetadata meta;
        ok = true;
        if (SupportedFormats.IsVideo(format))
        {
            // 读不到 moov 也入库（用文件时间），时间线上照样能看到、能播放
            meta = VideoMetadataReader.Read(fullPath, modifiedUtc, out ok);
        }
        else try
        {
            meta = PhotoMetadataReader.Read(fullPath, modifiedUtc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ok = false;
            meta = PhotoMetadataReader.Fallback(modifiedUtc);
        }
        return FileNameDate.Apply(meta, fullPath, modifiedUtc);
    }

    /// <summary>
    /// 马上重读一个文件，做成可以 <see cref="LibraryDatabase.UpsertPhotos"/> 的记录（复原日期 / 位置时用）。文件不在了返回 null。
    /// </summary>
    public static PhotoFileRecord? ReadRecord(long folderId, string folderPath, string relativePath, string format)
    {
        var info = new FileInfo(Path.Combine(folderPath, relativePath));
        if (!info.Exists) return null;
        var meta = ReadMetadata(info.FullName, format, info.LastWriteTimeUtc, out _);
        return new PhotoFileRecord(folderId, relativePath, info.Length, info.LastWriteTimeUtc, format, meta, RevisionFor(format));
    }

    /// <summary>照片和视频的读取逻辑各自有版本号。</summary>
    private static int RevisionFor(string format) =>
        SupportedFormats.IsVideo(format) ? VideoMetadataReader.Revision : PhotoMetadataReader.Revision;

    /// <summary>
    /// 用 FileSystemEnumerable 直接拿到大小和修改时间，不需要对每个文件再调一次 stat。
    /// 跳过隐藏/系统文件和无权限的目录。
    /// </summary>
    private static IEnumerable<(string FullPath, long Size, DateTime ModifiedUtc, string Format, bool OnlineOnly)> EnumerateFiles(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            ReturnSpecialDirectories = false,
        };

        return new FileSystemEnumerable<(string, long, DateTime, string, bool)>(
            root,
            (ref FileSystemEntry e) =>
            {
                if (!SupportedFormats.TryGetFormat(e.FileName, out var fmt)) fmt = "";   // "" = sidecar
                // 属性是枚举时就有的，不用打开文件（打开仅在线的文件不会下载，读内容才会）
                return (e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcDateTime, fmt, IsOnlineOnly(e.Attributes));
            },
            options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
                !e.IsDirectory && (SupportedFormats.TryGetFormat(e.FileName, out _) || SidecarFile.IsSidecarName(e.FileName.ToString())),
        };
    }
}
