namespace SmartPhoto.Core.Storage;

/// <summary>
/// 把「最近删除」里到期（或用户点了「立即删除」）的照片真正删掉：文件交给 <c>send</c>（移到 Windows 回收站），成功的删记录。
/// 实况视频和 RAW 是跟着照片走的，但它们可能还属于别的照片：同一张实况照片有两份、只有一个 MOV，
/// 或者 JPG 和 HEIC 同名、共用一个 RAW。还有照片在用的就留下（包括还在「最近删除」里、没到期的：它可能被恢复）。
/// </summary>
public static class TrashPurger
{
    /// <param name="send">删一个文件；删掉了或者本来就不在返回 true，删不掉返回 false。</param>
    /// <param name="onPurged">照片删掉以后：照片路径，和一起删掉的实况视频路径（没删是 null）。清缓存用。</param>
    public static (int Done, int Kept) Purge(LibraryDatabase db,
        IReadOnlyList<(long Id, string Path, string? LiveVideoPath, string? RawPath)> items,
        Func<string, bool> send, Action<string, string?>? onPurged = null)
    {
        int done = 0, kept = 0;
        foreach (var (id, path, live, raw) in items)
        {
            if (!send(path)) { kept++; continue; }
            // 先删这张的记录，再问搭档还有没有别的照片在用；同一批里的几张共用一个时，删到最后一张才带走它
            db.DeletePhotoRecords([id]);
            done++;
            bool dropLive = live is not null && !db.IsCompanionInUse(live);
            if (dropLive) send(live!);   // 失败了也无妨：下次扫描它会作为普通视频出现
            if (raw is not null && !db.IsCompanionInUse(raw)) send(raw);   // 同上，单独出现
            // 照片旁边的 sidecar 一起走（docs/design/sidecar.md 3.3）
            send(Sidecar.SidecarFile.PathFor(path));
            onPurged?.Invoke(path, dropLive ? live : null);
        }
        return (done, kept);
    }
}
