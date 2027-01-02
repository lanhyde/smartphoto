using SmartPhoto.Core.Sidecar;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Vault;

/// <summary>移进 / 移出的结果。<see cref="Done"/> 是成功的张数；<see cref="Problems"/> 是没成功或者要提醒的（文件名 + 原因）。</summary>
/// <see cref="DatabaseScrubbed"/>：移进来之后数据库的空闲空间清过了（false = 正在被别的地方用，下次再清）。
public sealed record VaultMoveResult(int Done, IReadOnlyList<(string Name, string Reason)> Problems, IReadOnlyList<string> RestoredPaths,
    bool DatabaseScrubbed = true)
{
    public static VaultMoveResult Empty => new(0, [], []);

    /// <summary>移进来、原文件已经删掉的文件（照片、实况视频、RAW）。调用方用它清别处的痕迹（<see cref="VaultTraces"/>）。</summary>
    public IReadOnlyList<MovedFile> Moved { get; init; } = [];

    /// <summary>用户点了「停止」：后面的没移（已经移进去的保留）。</summary>
    public bool Cancelled { get; init; }
}

/// <summary>移进保险库的一个原文件：路径，删之前的大小和修改时间（UTC ticks，缩略图缓存的版本戳用）。</summary>
public sealed record MovedFile(string Path, long Size, long MTimeTicks)
{
    public static MovedFile? Of(string? path)
    {
        if (path is null) return null;
        var info = new FileInfo(path);
        return info.Exists ? new MovedFile(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks) : null;
    }
}

/// <summary>
/// 图库和保险库之间搬照片（docs/design/private-album.md 3）。
/// 移进来：加密、核对 → 删原文件（实况视频、RAW 搭档、sidecar 一起，直接删不进回收站）→ 删图库记录和缩略图缓存。
/// 任何一步失败，这一张的原文件不动。
/// </summary>
public sealed class VaultMover(PhotoVault vault, LibraryDatabase db, string? thumbnailCacheDir)
{
    public async Task<VaultMoveResult> MoveInAsync(IReadOnlyList<long> photoIds, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        int done = 0, i = 0;
        var problems = new List<(string, string)>();
        var moved = new List<MovedFile>();
        bool cancelled = false;
        foreach (var id in photoIds)
        {
            // 停止：不抛异常，已经移进去的照片照样清理痕迹、清数据库（下面）
            if (ct.IsCancellationRequested) { cancelled = true; break; }
            progress?.Report((i++, photoIds.Count));
            var src = db.GetVaultSource(id);
            if (src is null) continue;
            var name = Path.GetFileName(src.FullPath);
            if (src.IsTrashed) { problems.Add((name, L("位于「最近删除」中"))); continue; }
            if (!File.Exists(src.FullPath)) { problems.Add((name, L("文件不存在（可能位于已断开的硬盘上）"))); continue; }

            var companions = db.GetCompanions(id);
            var live = companions.FirstOrDefault(c => c.IsLiveVideo);
            var raw = companions.FirstOrDefault(c => !c.IsLiveVideo);
            // 搭档还属于留在图库里的另一张照片（同一张实况的另一份）：保险库里照样存一份，原来的文件和记录不动
            bool keepLive = live.Path is not null && db.IsCompanionInUse(live.Path, id);
            bool keepRaw = raw.Path is not null && db.IsCompanionInUse(raw.Path, id);
            var added = new List<VaultItem>();
            try
            {
                var sidecar = db.GetUserData(id) is { IsEmpty: false } data ? SidecarFile.Serialize(data) : null;
                var info = new VaultItem
                {
                    OriginalName = name, OriginalPath = src.FullPath, Format = src.Format, IsVideo = src.MediaType == MediaType.Video,
                    TakenAt = src.TakenAt, TakenAtSource = src.TakenAtSource, Width = src.Width, Height = src.Height,
                    Orientation = src.Orientation, DurationMs = src.DurationMs, Latitude = src.Latitude, Longitude = src.Longitude,
                    CameraMake = src.CameraMake, CameraModel = src.CameraModel, ContentId = src.ContentId,
                    IsFavorite = src.IsFavorite, RecipeJson = db.GetEditJson(id), SidecarJson = sidecar,
                    FileModifiedUtc = File.GetLastWriteTimeUtc(src.FullPath), FileCreatedUtc = File.GetCreationTimeUtc(src.FullPath),
                };
                var livePath = live.Path is not null && File.Exists(live.Path) ? live.Path : null;
                added.Add(await vault.AddAsync(new VaultAddRequest(src.FullPath, livePath, ReadThumbnail(id), info), ct));
                // RAW+JPEG 的 RAW：单独一项（移出去时回到同一个文件夹，扫描后又配成一对）
                if (raw.Path is not null && File.Exists(raw.Path))
                    added.Add(await vault.AddAsync(new VaultAddRequest(raw.Path, null, null, info with
                    {
                        OriginalName = Path.GetFileName(raw.Path), OriginalPath = raw.Path,
                        Format = SupportedFormats.TryGetFormat(Path.GetFileName(raw.Path), out var f) ? f : "",
                        RecipeJson = null, SidecarJson = null, IsFavorite = false, CompanionOf = added[0].Id,
                        FileModifiedUtc = File.GetLastWriteTimeUtc(raw.Path), FileCreatedUtc = File.GetCreationTimeUtc(raw.Path),
                    }), ct));

                // 删之前记下大小和修改时间：之后按它找别处的痕迹（旧 id 的缩略图之类，docs/design/private-album.md 3.3）
                var movedFiles = new[] { src.FullPath, keepLive ? null : livePath, !keepRaw && raw.Path is not null && File.Exists(raw.Path) ? raw.Path : null }
                    .Select(MovedFile.Of).OfType<MovedFile>().ToList();

                // 原文件删得掉才算成功；主文件删不掉（被占用）→ 撤回，原文件不动
                try { File.Delete(src.FullPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    foreach (var a in added) await vault.RemoveAsync(a, CancellationToken.None);
                    problems.Add((name, L("无法删除原文件（可能已被其他程序打开），未移动")));
                    continue;
                }
                foreach (var extra in new[] { keepLive ? null : livePath, keepRaw ? null : raw.Path, SidecarFile.PathFor(src.FullPath), raw.Path is null || keepRaw ? null : SidecarFile.PathFor(raw.Path) })
                {
                    if (extra is null || !File.Exists(extra)) continue;
                    try { File.Delete(extra); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        problems.Add((Path.GetFileName(extra), L("已加密，但无法删除原文件，请手动删除")));
                    }
                }

                var ids = new List<long> { id };
                if (live.Path is not null && !keepLive) ids.Add(live.Id);
                if (raw.Path is not null && !keepRaw) ids.Add(raw.Id);
                db.DeletePhotoRecordsSecurely(ids);
                foreach (var gone in ids) DeleteThumbnails(gone);
                moved.AddRange(movedFiles);
                done++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultCryptoException or OperationCanceledException)
            {
                foreach (var a in added)
                {
                    try { await vault.RemoveAsync(a, CancellationToken.None); } catch (Exception) { }
                }
                if (ex is OperationCanceledException) { cancelled = true; break; }   // 这一张加密到一半：撤回，原文件不动
                problems.Add((name, L($"未移动：{ex.Message}")));
            }
        }
        // 都加密完了（界面可以改成「正在清理…」）；以前改记录时留在空闲空间里的旧副本（路径、位置、文字）一起清掉
        progress?.Report((photoIds.Count, photoIds.Count));
        // 在 VACUUM 之前（旧内容才不会留在空闲空间里）：
        //  - 同一个文件以前的记录（改名、挪动后标成已删除的，旧路径、位置、文字都在）
        //  - 手机导入记录里的保存路径
        db.DeleteMissingTwinsSecurely(moved.Select(m => (m.Size, m.MTimeTicks)));
        db.ClearImportDestPaths(moved.Select(m => m.Path));
        bool scrubbed = done == 0 || await Task.Run(db.ScrubFreeSpace, CancellationToken.None);
        return new VaultMoveResult(done, problems, [], scrubbed) { Moved = moved, Cancelled = cancelled };
    }

    /// <summary>
    /// 移出去：解密回原来的位置（文件夹还在时），否则放进 <paramref name="fallbackFolder"/>；同名的加「 (1)」。
    /// 核对 SHA-256，写回 sidecar（收藏、编辑、改过的日期位置），然后从保险库删掉。调用方扫描 <see cref="VaultMoveResult.RestoredPaths"/>。
    /// </summary>
    public async Task<VaultMoveResult> MoveOutAsync(IReadOnlyList<VaultItem> items, string fallbackFolder,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        int done = 0, i = 0;
        var problems = new List<(string, string)>();
        var restored = new List<string>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((i++, items.Count));
            var folder = item.OriginalPath is { } op && Path.GetDirectoryName(op) is { } dir && Directory.Exists(dir) ? dir : fallbackFolder;
            var written = new List<string>();
            try
            {
                Directory.CreateDirectory(folder);
                var (photoPath, livePath) = FreeNames(folder, item.OriginalName, item.LiveVideoName);
                await DecryptToAsync(item, VaultFileKind.Photo, photoPath, written, ct);
                if (livePath is not null) await DecryptToAsync(item, VaultFileKind.LiveVideo, livePath, written, ct);
                // 原来的文件时间：没有拍摄时间的视频、截图按它排日子（不还原就会变成「今天」）
                foreach (var p in new[] { photoPath, livePath })
                    if (p is not null) RestoreFileTimes(p, item);
                // 收藏、编辑、改过的日期位置只在这里：写不回去就不能删保险库里的副本（走下面的 catch，撤回已解密的文件）
                if (item.SidecarJson is { } json && SidecarFile.Parse(json) is (SidecarReadStatus.Ok, { } data))
                {
                    var sidecarPath = SidecarFile.PathFor(photoPath);
                    written.Add(sidecarPath);
                    if (!SidecarFile.TryWrite(photoPath, data, out _))
                    {
                        written.Remove(sidecarPath);   // 不是我们写的，不能删
                        throw new IOException(L("无法写回收藏和编辑记录"));
                    }
                }
                await vault.RemoveAsync(item, ct);
                restored.Add(photoPath);
                if (livePath is not null) restored.Add(livePath);
                done++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultCryptoException)
            {
                foreach (var w in written)
                {
                    try { File.Delete(w); } catch (Exception) { }
                }
                problems.Add((item.OriginalName, L($"未移出：{ex.Message}")));
            }
        }
        progress?.Report((items.Count, items.Count));
        return new VaultMoveResult(done, problems, restored);
    }

    /// <summary>先解密到隐藏的临时名（扫描器跳过隐藏文件），核对通过才改成正式名。</summary>
    private async Task DecryptToAsync(VaultItem item, VaultFileKind part, string path, List<string> written, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".restoring");
        written.Add(tmp);
        await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            File.SetAttributes(tmp, FileAttributes.Hidden);
            await vault.DecryptAsync(item, part, output, ct);
        }
        File.SetAttributes(tmp, FileAttributes.Normal);
        File.Move(tmp, path);
        written.Remove(tmp);
        written.Add(path);
    }

    /// <summary>还原修改 / 创建时间（没有记录的不动）。</summary>
    private static void RestoreFileTimes(string path, VaultItem item)
    {
        try
        {
            if (item.FileModifiedUtc is { } m) File.SetLastWriteTimeUtc(path, m);
            if (item.FileCreatedUtc is { } c) File.SetCreationTimeUtc(path, c);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>
    /// 找没被占用的名字；实况视频用同一个后缀（「IMG_1 (1).HEIC」+「IMG_1 (1).MOV」）。
    /// 照片旁边留着 sidecar 的名字也跳过：别人的 sidecar 会被新照片认领，读不懂的又写不回去。
    /// </summary>
    public static (string Photo, string? Live) FreeNames(string folder, string photoName, string? liveName)
    {
        var stem = Path.GetFileNameWithoutExtension(photoName);
        var ext = Path.GetExtension(photoName);
        var liveExt = liveName is null ? null : Path.GetExtension(liveName);
        for (int n = 0; n < 10_000; n++)
        {
            var suffix = n == 0 ? "" : $" ({n})";
            var photo = Path.Combine(folder, stem + suffix + ext);
            var live = liveExt is null ? null : Path.Combine(folder, stem + suffix + liveExt);
            if (!File.Exists(photo) && !File.Exists(SidecarFile.PathFor(photo)) && (live is null || !File.Exists(live)))
                return (photo, live);
        }
        throw new IOException(L($"{folder} 中同名文件过多：{photoName}"));
    }

    /// <summary>缩略图缓存里这张照片最新的一份（编辑过的是编辑后的样子）。</summary>
    private byte[]? ReadThumbnail(long id)
    {
        if (thumbnailCacheDir is null) return null;
        var files = ThumbnailFiles(id);
        var newest = files.OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
        try { return newest is null ? null : File.ReadAllBytes(newest.FullName); }
        catch (IOException) { return null; }
    }

    private void DeleteThumbnails(long id)
    {
        foreach (var f in ThumbnailFiles(id))
        {
            try { f.Delete(); } catch (IOException) { }
        }
    }

    /// <summary>缓存文件名是「&lt;id&gt;_…jpg」，放在 id 低 8 位的子文件夹里（ThumbnailService.GetCachePath）。</summary>
    private IEnumerable<FileInfo> ThumbnailFiles(long id)
    {
        if (thumbnailCacheDir is null) return [];
        var dir = new DirectoryInfo(Path.Combine(thumbnailCacheDir, (id & 0xFF).ToString("x2")));
        return dir.Exists ? dir.EnumerateFiles($"{id}_*.jpg") : [];
    }
}
