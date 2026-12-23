using System.Text;

namespace SmartPhoto.Core.Backup;

/// <summary>进度：打包、核对都算字节（核对要把包从盘上再读一遍）。</summary>
public sealed record BackupProgress(long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? Archive, bool Verifying);

/// <summary>一次备份的结果。</summary>
public sealed record BackupResult(
    IReadOnlyList<string> Archives,
    int FilesPacked,
    long BytesPacked,
    IReadOnlyList<(string Path, string Reason)> Skipped,
    BackupManifest Manifest);

/// <summary>写好的包从盘上读回来核对时有文件对不上（U 盘、移动硬盘写坏了）。这个包已经删掉，清单没有记它，下次备份会重新打这些文件。</summary>
public sealed class BackupVerifyException(string archive, IReadOnlyList<string> bad)
    : IOException(L($"{archive} 写入磁盘后回读，有 {bad.Count} 个文件不一致"))
{
    public string Archive { get; } = archive;
    public IReadOnlyList<string> BadEntries { get; } = bad;
}

/// <summary>
/// 按计划打包（docs/design/backup.md 第 3、4 节）：
///   · 按大小上限分成几个完整的 ZIP，一个装满了开下一个；单个文件比上限大时自己一个包；
///   · 每个包最后放一份当时的完整清单；写完刷到盘、绕过缓存读回来核对，都对了才把它记进文件夹里的 backup.json；
///   · 取消、拔盘、出错时，正在写的包删掉，已经记进清单的不受影响——下次备份按清单接着做（第 7 节）。
/// </summary>
public static class BackupRunner
{
    public static string ReadmeEntry => L("读我.txt");

    /// <param name="folder">备份文件夹。</param>
    /// <param name="previous">文件夹里原来的清单（没有时 null）；计划就是和它比出来的。</param>
    /// <param name="maxArchiveBytes">每个包最大多少字节；<see cref="long.MaxValue"/> = 一个文件。</param>
    /// <param name="nowUtc">这次备份的时间（包名、清单时间）。</param>
    /// <param name="databaseFile">数据库快照文件（计划里 <see cref="BackupFileKind.Database"/> 那一项的 Source 只是个标记，打包前现做的快照在这里）。</param>
    /// <summary>正在写的包的后缀（核对过才改名成 .zip）。</summary>
    public const string PartialSuffix = ".partial";

    /// <summary>
    /// 上次备份写到一半程序被关掉（或断电）留下的 .zip.partial：删掉，免得占地方。返回删掉的文件名。
    /// </summary>
    public static List<string> RemoveUnfinished(string folder)
    {
        var removed = new List<string>();
        if (!Directory.Exists(folder)) return removed;
        foreach (var path in Directory.EnumerateFiles(folder, "SmartPhoto-*.zip" + PartialSuffix))
        {
            try { File.Delete(path); removed.Add(Path.GetFileName(path)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    public static BackupResult Run(string folder, BackupManifest? previous, BackupPlan plan, long maxArchiveBytes, DateTime nowUtc,
        string? databaseFile = null, string? appVersion = null, IProgress<BackupProgress>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        RemoveUnfinished(folder);
        var (baseName, index) = BackupPlanner.NextArchiveName(folder, nowUtc.ToLocalTime());
        var manifest = new BackupManifest
        {
            App = appVersion,
            CreatedUtc = previous?.CreatedUtc ?? nowUtc,
            UpdatedUtc = nowUtc,
            Archives = [.. previous?.Archives ?? []],
            Entries = [.. plan.Carried],
        };
        // 计划里不再打包的已经在 Carried 里；这次要打包的路径如果原来清单里还有旧的那份，Plan 已经去掉了

        var archives = new List<string>();
        var skipped = new List<(string, string)>();
        long bytesTotal = plan.BytesToPack, bytesDone = 0;
        int filesDone = 0, packed = 0;
        long packedBytes = 0;
        var readme = Encoding.UTF8.GetBytes(Readme);

        int next = 0;
        var files = plan.ToPack;
        while (next < files.Count)
        {
            ct.ThrowIfCancellationRequested();
            string name = $"{baseName}-{index++}.zip";
            string final = Path.Combine(folder, name);
            string path = final + PartialSuffix;   // 写完、核对过才改成 .zip：半个包永远是 .partial
            TryDelete(path);
            var added = new List<BackupEntry>();
            try
            {
                using (var writer = new ZipStoreWriter(new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 20)))
                {
                    writer.AddBytes(ReadmeEntry, readme, nowUtc);
                    int inThis = 0;
                    while (next < files.Count)
                    {
                        var f = files[next];
                        long need = f.Size + ZipStoreWriter.Overhead(f.Entry, f.Size);
                        long reserve = ManifestReserve(manifest.Entries.Count + added.Count + 1);
                        if (inThis > 0 && writer.Position + need + reserve > maxArchiveBytes) break;   // 装满了，开下一个包
                        next++;
                        try
                        {
                            var w = writer.AddFile(f.Entry, f.Kind == BackupFileKind.Database ? databaseFile ?? throw new InvalidOperationException(L("缺少数据库快照文件")) : f.Source, f.Size,
                                new DateTime(f.MTime, DateTimeKind.Utc), n =>
                                {
                                    bytesDone += n;
                                    progress?.Report(new BackupProgress(bytesDone, bytesTotal, filesDone, files.Count, name, false));
                                }, ct);
                            added.Add(new BackupEntry
                            {
                                Source = f.Source, Entry = f.Entry, Archive = name, Size = f.Size, MTime = f.MTime,
                                Fp = f.Fp, Crc = w.Crc, Kind = f.Kind, PhotoId = f.PhotoId,
                            });
                            inThis++;
                        }
                        catch (SourceChangedException ex)
                        {
                            skipped.Add((f.Source, ex.Reason));
                            bytesTotal -= f.Size;
                        }
                        filesDone++;
                    }

                    // 包里放一份到这个包为止的完整清单
                    var info = new BackupArchiveInfo { Name = name, Files = added.Count, CreatedUtc = nowUtc };
                    var snapshot = Snapshot(manifest, added, info);
                    writer.AddBytes(BackupManifest.EntryName, Encoding.UTF8.GetBytes(snapshot.Serialize()), nowUtc);
                    progress?.Report(new BackupProgress(bytesDone, bytesTotal, filesDone, files.Count, name, true));   // 刷到盘上也要一会儿
                    writer.Finish();
                    long length = writer.Position;
                    var entries = writer.Entries;
                    writer.Dispose();

                    // 这个包里的文件全都跳过了（读的时候都不见了）：不留空包
                    if (added.Count == 0) { TryDelete(path); index--; continue; }

                    // 从盘上读回来核对
                    var bad = ZipVerifier.Verify(path, entries, length, null, ct);
                    if (bad.Count > 0) throw new BackupVerifyException(name, bad);
                    File.Move(path, final);

                    info.Size = length;
                    manifest.Entries.AddRange(added);
                    manifest.Archives.Add(info);
                    manifest.UpdatedUtc = nowUtc;
                    manifest.Save(folder);
                    archives.Add(name);
                    packed += added.Count;
                    packedBytes += added.Sum(a => a.Size);
                }
            }
            catch
            {
                TryDelete(path);
                if (!archives.Contains(name)) TryDelete(final);   // 改了名但清单没存上
                throw;
            }
        }

        // 什么都没打（没有新照片）：清单里的删除标记、移动后的路径还是要记下来
        if (archives.Count == 0)
        {
            manifest.UpdatedUtc = nowUtc;
            manifest.Save(folder);
        }
        return new BackupResult(archives, packed, packedBytes, skipped, manifest);
    }

    private static BackupManifest Snapshot(BackupManifest m, List<BackupEntry> added, BackupArchiveInfo info) => new()
    {
        Format = m.Format, App = m.App, CreatedUtc = m.CreatedUtc, UpdatedUtc = m.UpdatedUtc,
        Archives = [.. m.Archives, info],
        Entries = [.. m.Entries, .. added],
    };

    /// <summary>给包最后的清单和目录留的空间：每个文件按 400 字节算，再加 64 KB。</summary>
    private static long ManifestReserve(int entries) => 64 * 1024 + 400L * entries;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Readme => L("""
        这是 SmartPhoto 创建的照片备份。

        · 「照片」文件夹中是照片和视频的原文件，按原文件夹结构存放；双击即可打开，也可直接拖出。
        · 照片旁的 .smartphoto.json 是 SmartPhoto 记录的编辑、收藏以及修改过的日期和位置。
        · 「SmartPhoto」文件夹中是清单（backup.json）、图库数据（相簿、人物名称等）、导入的 LUT 和私密相册（已加密）。

        一次备份可能分为多个 zip，每个均可单独打开。
        对于超过 4 GB 的单个视频，Windows 自带的解压功能显示的大小有误，无法取出，请使用 7-Zip 等解压软件，或使用 SmartPhoto 的「从备份恢复」。
        如需同时恢复编辑、相簿和人物名称：在 SmartPhoto 中选择「备份」→「从备份恢复」，然后选择此文件夹。
        """);
}
