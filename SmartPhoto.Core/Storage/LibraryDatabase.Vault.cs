using Microsoft.Data.Sqlite;

namespace SmartPhoto.Core.Storage;

/// <summary>移进私密相册时从图库拿的信息（docs/design/private-album.md 3.1）。时间、位置是生效的值（包括用户改过的）。</summary>
public sealed record VaultPhotoSource(
    long Id, string FullPath, string Format, MediaType MediaType, long FileSize, long MTimeTicks,
    DateTime TakenAt, int TakenAtSource, int Width, int Height, int Orientation, int? DurationMs,
    double? Latitude, double? Longitude, string? CameraMake, string? CameraModel, string? ContentId,
    bool IsFavorite, bool IsTrashed);

public sealed partial class LibraryDatabase
{
    public VaultPhotoSource? GetVaultSource(long id)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.path, p.rel_path, p.format, p.media_type, p.file_size, p.mtime, p.taken_at, p.taken_at_source,
                   p.width, p.height, p.orientation, p.duration_ms, p.lat, p.lon, p.camera_make, p.camera_model,
                   p.content_id, p.is_favorite, p.trashed_at
            FROM photos p JOIN folders f ON f.id = p.folder_id
            WHERE p.id = $id AND p.is_deleted = 0;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new VaultPhotoSource(
            id, Path.Combine(r.GetString(0), r.GetString(1)), r.GetString(2), (MediaType)r.GetInt32(3), r.GetInt64(4), r.GetInt64(5),
            new DateTime(r.GetInt64(6), DateTimeKind.Unspecified), r.GetInt32(7),
            r.IsDBNull(8) ? 0 : r.GetInt32(8), r.IsDBNull(9) ? 0 : r.GetInt32(9), r.GetInt32(10),
            r.IsDBNull(11) ? null : r.GetInt32(11), r.IsDBNull(12) ? null : r.GetDouble(12), r.IsDBNull(13) ? null : r.GetDouble(13),
            r.IsDBNull(14) ? null : r.GetString(14), r.IsDBNull(15) ? null : r.GetString(15), r.IsDBNull(16) ? null : r.GetString(16),
            r.GetInt64(17) != 0, !r.IsDBNull(18));
    }

    /// <summary>编辑配方的原始 JSON（不解析，原样存进保险库）；没编辑过 null。</summary>
    public string? GetEditJson(long photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT recipe_json FROM edits WHERE photo_id = $id;";
        cmd.Parameters.AddWithValue("$id", photoId);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>藏着的搭档：实况照片的视频、RAW+JPEG 里的 RAW。返回 (id, 完整路径, 是不是实况视频)。</summary>
    public IReadOnlyList<(long Id, string Path, bool IsLiveVideo)> GetCompanions(long photoId)
    {
        var list = new List<(long, string, bool)>();
        foreach (var (path, live) in new[] { (FindLiveVideo(photoId), true), (FindRawCompanion(photoId), false) })
            if (path is not null && IdOfPath(path) is { } id && id != photoId) list.Add((id, path, live));
        return list;
    }

    /// <summary>
    /// 这个实况视频 / RAW 还有没有照片在用（除了 <paramref name="exceptPhotoId"/>）。删照片时要先问：
    /// 同一张实况照片可以有好几份、只有一个 MOV（按 ContentIdentifier 配对），删掉其中一份不能把留下那份的视频带走。
    /// 「最近删除」里的也算在用，它可能被恢复。
    /// </summary>
    public bool IsCompanionInUse(string companionPath, long exceptPhotoId = -1)
    {
        if (IdOfPath(companionPath) is not { } companion) return false;
        var users = new List<long>();
        using (var conn = Open())
        using (var cmd = conn.CreateCommand())
        {
            // 可能的照片：ID 相同的，或者同一文件夹里同名的；是不是真的用它，下面按 FindLiveVideo / FindRawCompanion 的规则定
            cmd.CommandText = """
                SELECT p.id FROM photos v JOIN photos p ON p.content_id = v.content_id
                WHERE v.id = $v AND p.is_deleted = 0 AND p.media_type = 0
                UNION
                SELECT p.id FROM photos v JOIN photos p ON p.folder_id = v.folder_id AND p.stem = v.stem
                WHERE v.id = $v AND p.is_deleted = 0 AND p.media_type = 0;
                """;
            cmd.Parameters.AddWithValue("$v", companion);
            using var r = cmd.ExecuteReader();
            while (r.Read()) users.Add(r.GetInt64(0));
        }
        return users.Any(id => id != companion && id != exceptPhotoId
            && (Same(FindLiveVideo(id)) || Same(FindRawCompanion(id))));

        bool Same(string? path) => string.Equals(path, companionPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>完整路径 → 照片 id（文件夹 + 相对路径，大小写不敏感）。</summary>
    public long? IdOfPath(string fullPath)
    {
        using var conn = Open();
        var folders = new List<(long Id, string Path)>();
        using (var f = conn.CreateCommand())
        {
            f.CommandText = "SELECT id, path FROM folders;";
            using var r = f.ExecuteReader();
            while (r.Read()) folders.Add((r.GetInt64(0), r.GetString(1)));
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM photos WHERE folder_id = $f AND rel_path = $rel AND is_deleted = 0;";
        var pf = cmd.Parameters.Add("$f", SqliteType.Integer);
        var pr = cmd.Parameters.Add("$rel", SqliteType.Text);
        foreach (var (id, path) in folders)
        {
            var rel = Path.GetRelativePath(path, fullPath);
            if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)) continue;
            pf.Value = id;
            pr.Value = rel;
            if (cmd.ExecuteScalar() is long found) return found;
        }
        return null;
    }

    /// <summary>
    /// 移进私密相册后删掉图库里的记录（连同编辑、相簿关系、文字识别、重复分析、人脸，都是 ON DELETE CASCADE）。
    /// 一张脸都不剩、也没起名字的人物一起删掉（docs/design/people-pets.md 第 7 节）。
    /// 连接开着 secure_delete，删掉的内容覆盖成 0。一批移完后再调 <see cref="ScrubFreeSpace"/>。
    /// </summary>
    public void DeletePhotoRecordsSecurely(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return;
        using var conn = Open();
        using (var tx = conn.BeginTransaction())
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM photos WHERE id = $id;";
            var p = cmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (var id in ids)
            {
                p.Value = id;
                cmd.ExecuteNonQuery();
            }
            DeleteEmptyUnnamedPersons(conn, tx);
            tx.Commit();
        }
    }

    /// <summary>
    /// 同一个文件以前的记录（docs/design/private-album.md 3.3）：文件改名、挪了文件夹、在资源管理器里删掉后，扫描只把旧记录标成
    /// is_deleted（文件回来时编辑、收藏还在），记录一直留着——旧路径、位置、相机、识别的文字都在。
    /// 移进私密相册时，大小和修改时间一样的这种记录一起删掉（改名、挪动都不改这两样）。只删 is_deleted 的，图库里看得到的不动。
    /// </summary>
    public int DeleteMissingTwinsSecurely(IEnumerable<(long Size, long MTimeTicks)> files)
    {
        var list = files.Distinct().ToList();
        if (list.Count == 0) return 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM photos WHERE is_deleted = 1 AND file_size = $s AND mtime = $m;";
        var s = cmd.Parameters.Add("$s", SqliteType.Integer);
        var m = cmd.Parameters.Add("$m", SqliteType.Integer);
        int n = 0;
        foreach (var (size, mtime) in list)
        {
            s.Value = size;
            m.Value = mtime;
            n += cmd.ExecuteNonQuery();
        }
        DeleteEmptyUnnamedPersons(conn, tx);
        tx.Commit();
        return n;
    }

    /// <summary>
    /// 移进私密相册的照片：手机导入记录里的保存路径清空（docs/design/private-album.md 3.3）。
    /// 设备上的文件名、大小留着去重：不然再插手机，它又算新照片、再导入一份不加密的。
    /// </summary>
    public int ClearImportDestPaths(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        if (list.Count == 0) return 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE import_history SET dest_path = '' WHERE dest_path = $p COLLATE NOCASE;";
        var p = cmd.Parameters.Add("$p", SqliteType.Text);
        int n = 0;
        foreach (var path in list)
        {
            p.Value = path;
            n += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return n;
    }

    /// <summary>
    /// 把以前留下的旧内容也清掉（一批照片移进私密相册之后调用，耗时和数据库大小成正比，几秒）：
    ///  - 文字识别的全文索引合并一次（删掉的文字的索引片段才真的消失）；
    ///  - VACUUM 重写整个数据库：以前改记录时留在空闲空间里的旧副本（那时还没开 secure_delete）一起消失；
    ///  - WAL 写回主文件并截断。
    /// 有别的连接正在用时 VACUUM 会失败，返回 false（下次再做）。
    /// </summary>
    public bool ScrubFreeSpace()
    {
        using var conn = Open();
        try
        {
            using (var fts = conn.CreateCommand())
            {
                fts.CommandText = "INSERT INTO ocr_fts(ocr_fts) VALUES('optimize');";
                fts.ExecuteNonQuery();
            }
            using (var vacuum = conn.CreateCommand())
            {
                vacuum.CommandText = "VACUUM;";
                vacuum.ExecuteNonQuery();
            }
            // WAL 模式下 VACUUM 写进的是 WAL，主文件里还是旧页（删之前的路径都在），要完整地写回主文件才算清干净。
            // 有别的连接开着读事务时写不完：wal_checkpoint 不抛异常，只在结果第一列报 busy。等一会儿重试，还不行就报没清成。
            for (int attempt = 0; attempt < 15; attempt++)
            {
                if (TryCheckpointTruncate(conn)) return true;
                Thread.Sleep(200);
            }
            return false;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    /// <summary>WAL 全部写回主文件并清空。成功（没有被读事务挡住）返回 true。</summary>
    private static bool TryCheckpointTruncate(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        using var r = cmd.ExecuteReader();
        // 结果：busy（1 = 被挡住）、WAL 里的帧数、写回了的帧数
        return r.Read() && r.GetInt32(0) == 0 && r.GetInt64(1) == r.GetInt64(2);
    }
}
