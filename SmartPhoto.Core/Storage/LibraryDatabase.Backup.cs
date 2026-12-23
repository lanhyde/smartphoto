using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Backup;

namespace SmartPhoto.Core.Storage;

public sealed partial class LibraryDatabase
{
    /// <summary>
    /// 图库里所有的文件（照片、视频、实况照片的视频部分、RAW），给备份挑（docs/design/backup.md 第 1 节）。
    /// 拍摄时间是生效的值（用户改过的优先），按年份选时用。「最近删除」里的也给，标出来由调用方决定要不要。
    /// </summary>
    public List<BackupCandidate> GetBackupCandidates()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.folder_id, f.path, p.rel_path, p.file_size, p.mtime, p.content_fp,
                   COALESCE(p.user_taken_at, p.taken_at), p.trashed_at IS NOT NULL, p.online_only
            FROM photos p JOIN folders f ON f.id = p.folder_id
            WHERE p.is_deleted = 0
            ORDER BY f.id, p.rel_path;
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<BackupCandidate>();
        while (r.Read())
            list.Add(new BackupCandidate(
                r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5),
                r.IsDBNull(6) ? null : (byte[])r.GetValue(6),
                new DateTime(r.GetInt64(7)), r.GetBoolean(8), r.GetBoolean(9)));
        return list;
    }

    /// <summary>
    /// 数据库快照里不带的表：识别结果，换了电脑会在后台重新算（第 10 节第 3 条；第 0 步实测：带上是 136 MB，不带约 10 MB）。
    /// 人脸位置留着：恢复人物名字要靠它对上。
    /// </summary>
    private static readonly string[] SnapshotDroppedTables =
        ["ocr_fts", "ocr", "scene_embeddings", "clip_frames", "lookup_scans", "lookup_tags"];

    /// <summary>
    /// 把图库数据库拷一份到 <paramref name="destination"/>（SQLite 在线备份：图库在用也能拷出一致的一份），
    /// 去掉识别结果再整理，返回文件大小。目标已经有文件时覆盖。
    /// </summary>
    public long WriteBackupSnapshot(string destination)
    {
        if (File.Exists(destination)) File.Delete(destination);
        var destCs = new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString();
        using (var src = Open())
        using (var dst = new SqliteConnection(destCs))
        {
            dst.Open();
            src.BackupDatabase(dst);
        }
        using (var dst = new SqliteConnection(destCs))
        {
            dst.Open();
            using var cmd = dst.CreateCommand();
            foreach (var t in SnapshotDroppedTables)
            {
                cmd.CommandText = $"DROP TABLE IF EXISTS \"{t}\";";
                cmd.ExecuteNonQuery();
            }
            // 每次启动都会变的「上次扫描时间」去掉：不然图库数据没改，快照也每次都不一样（指纹对不上就要重新打包）。恢复以后反正要重新扫描
            cmd.CommandText = "UPDATE folders SET last_scan_at = NULL;";
            cmd.ExecuteNonQuery();
            // 快照只读：去掉 WAL，一个文件就够
            cmd.CommandText = "PRAGMA journal_mode = DELETE; VACUUM;";
            cmd.ExecuteNonQuery();
        }
        return new FileInfo(destination).Length;
    }
}
