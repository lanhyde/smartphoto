using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Storage;

/// <summary>一张照片识别得怎样（face_scans.state）。存进数据库的值，不能改。</summary>
public enum FaceScanState { Done = 1, Failed = 2 }

/// <summary>数据库里的一张脸 / 一只猫狗。</summary>
public sealed record StoredFace(
    long Id, long PhotoId, FaceKind Kind, float X, float Y, float W, float H, float[] Landmarks,
    float Score, double Sharpness, bool Groupable, float[] Embedding, long? PersonId, bool UserAssigned);

/// <summary>设置 › 诊断 / 人物与宠物里的统计。Photos 是要识别的照片总数。</summary>
public sealed record FaceStats(int Photos, int Done, int Failed, int Faces, int GroupableFaces, int Pets, int People = 0, int PetGroups = 0)
{
    public int Pending => Math.Max(0, Photos - Done - Failed);
}

/// <summary>人物页用的：一个人 / 宠物的概况。</summary>
public sealed record PersonSummary(long Id, FaceKind Kind, string? Name, bool Hidden, long? CoverFaceId, int Faces, int Photos);

public sealed partial class LibraryDatabase
{
    // 式样书 docs/design/people-pets.md 8.2、8.3 节。

    /// <summary>要识别的照片的条件：时间线上的照片（不含视频、实况的视频、最近删除、网盘仅在线）。私密相册的照片不在 photos 里。</summary>
    private const string FaceCandidateSql =
        "p.is_deleted = 0 AND p.live_hidden = 0 AND p.trashed_at IS NULL AND p.media_type = 0 AND p.online_only = 0";

    /// <summary>
    /// 要识别的照片：还没识别过、或者是用旧版本模型识别的（失败的也按版本重试）。新照片优先（8.3 节）。
    /// </summary>
    public IReadOnlyList<(long Id, string FullPath, long FileSize, long MTimeTicks)> GetFacePending(int modelVersion, int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, f.path, p.rel_path, p.file_size, p.mtime
            FROM photos p JOIN folders f ON f.id = p.folder_id
            LEFT JOIN face_scans s ON s.photo_id = p.id
            WHERE {FaceCandidateSql} AND (s.photo_id IS NULL OR s.version <> $v)
            ORDER BY p.taken_at DESC, p.id DESC
            LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$v", modelVersion);
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<(long, string, long, long)>();
        while (r.Read()) list.Add((r.GetInt64(0), Path.Combine(r.GetString(1), r.GetString(2)), r.GetInt64(3), r.GetInt64(4)));
        return list;
    }

    /// <summary>
    /// 写一张照片的识别结果（替换这张照片原来的脸）。只在照片还是识别时那个文件（大小、修改时间相同）时才写；返回是否写了。
    /// 原来的脸归了哪个人、用户确认过的，第 3 步分组时按位置对应回去；现在（第一版只有一个模型版本）重做的照片都是没归组的。
    /// </summary>
    public bool SaveFaces(long photoId, long fileSize, long mtimeTicks, int modelVersion, FaceScanState state,
        IReadOnlyList<RecognizedFace> faces, DateTime nowUtc)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT 1 FROM photos WHERE id = $id AND file_size = $size AND mtime = $mtime;";
            check.Parameters.AddWithValue("$id", photoId);
            check.Parameters.AddWithValue("$size", fileSize);
            check.Parameters.AddWithValue("$mtime", mtimeTicks);
            if (check.ExecuteScalar() is null) return false;
        }
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM faces WHERE photo_id = $id;";
            del.Parameters.AddWithValue("$id", photoId);
            del.ExecuteNonQuery();
        }
        if (faces.Count > 0)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO faces(photo_id, kind, x, y, w, h, landmarks, score, sharpness, groupable, embedding)
                VALUES ($photo, $kind, $x, $y, $w, $h, $lm, $score, $sharp, $g, $emb);
                """;
            var pPhoto = ins.Parameters.Add("$photo", SqliteType.Integer);
            var pKind = ins.Parameters.Add("$kind", SqliteType.Integer);
            var pX = ins.Parameters.Add("$x", SqliteType.Real);
            var pY = ins.Parameters.Add("$y", SqliteType.Real);
            var pW = ins.Parameters.Add("$w", SqliteType.Real);
            var pH = ins.Parameters.Add("$h", SqliteType.Real);
            var pLm = ins.Parameters.Add("$lm", SqliteType.Blob);
            var pScore = ins.Parameters.Add("$score", SqliteType.Real);
            var pSharp = ins.Parameters.Add("$sharp", SqliteType.Real);
            var pG = ins.Parameters.Add("$g", SqliteType.Integer);
            var pEmb = ins.Parameters.Add("$emb", SqliteType.Blob);
            foreach (var f in faces)
            {
                pPhoto.Value = photoId;
                pKind.Value = (int)f.Kind;
                (pX.Value, pY.Value, pW.Value, pH.Value) = (f.X, f.Y, f.W, f.H);
                pLm.Value = (object?)FaceVectors.EncodeLandmarks(f.Landmarks) ?? DBNull.Value;
                pScore.Value = f.Score;
                pSharp.Value = f.Quality.Sharpness;
                pG.Value = f.Quality.Groupable ? 1 : 0;
                pEmb.Value = FaceVectors.EncodeEmbedding(f.Kind, f.Embedding);
                ins.ExecuteNonQuery();
            }
        }
        using (var scan = conn.CreateCommand())
        {
            scan.Transaction = tx;
            scan.CommandText = """
                INSERT INTO face_scans(photo_id, version, state, done_at) VALUES ($id, $v, $state, $now)
                ON CONFLICT(photo_id) DO UPDATE SET version = excluded.version, state = excluded.state, done_at = excluded.done_at;
                """;
            scan.Parameters.AddWithValue("$id", photoId);
            scan.Parameters.AddWithValue("$v", modelVersion);
            scan.Parameters.AddWithValue("$state", (int)state);
            scan.Parameters.AddWithValue("$now", nowUtc.Ticks);
            scan.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    /// <summary>一张照片里认出的脸和猫狗（按 id）。</summary>
    public IReadOnlyList<StoredFace> GetFaces(long photoId) => ReadFaces("WHERE photo_id = $p ORDER BY id", ("$p", photoId));

    /// <summary>全部的脸（分组用；<paramref name="groupableOnly"/> 时只要能分组的）。</summary>
    public IReadOnlyList<StoredFace> GetAllFaces(bool groupableOnly = false) =>
        ReadFaces(groupableOnly ? "WHERE groupable = 1 ORDER BY id" : "ORDER BY id");

    /// <summary>有这种脸的照片 id（<paramref name="groupableOnly"/> 时只算能分组的，也就是够大、够清楚的）。</summary>
    public HashSet<long> GetPhotoIdsWithFaces(FaceKind kind, bool groupableOnly)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT DISTINCT photo_id FROM faces WHERE kind = $k{(groupableOnly ? " AND groupable = 1" : "")};";
        cmd.Parameters.AddWithValue("$k", (int)kind);
        using var r = cmd.ExecuteReader();
        var ids = new HashSet<long>();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    private List<StoredFace> ReadFaces(string where, params (string Name, object Value)[] args)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, photo_id, kind, x, y, w, h, landmarks, score, sharpness, groupable, embedding, person_id, assigned_by FROM faces {where};";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<StoredFace>();
        while (r.Read())
        {
            var kind = (FaceKind)r.GetInt32(2);
            list.Add(new StoredFace(r.GetInt64(0), r.GetInt64(1), kind, r.GetFloat(3), r.GetFloat(4), r.GetFloat(5), r.GetFloat(6),
                r.IsDBNull(7) ? [] : FaceVectors.DecodeLandmarks((byte[])r[7]), r.GetFloat(8), r.GetDouble(9), r.GetInt32(10) != 0,
                FaceVectors.DecodeEmbedding(kind, (byte[])r[11]), r.IsDBNull(12) ? null : r.GetInt64(12), r.GetInt32(13) == 1));
        }
        return list;
    }

    public FaceStats GetFaceStats(int modelVersion)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*), IFNULL(SUM(s.state = 1 AND s.version = $v), 0), IFNULL(SUM(s.state = 2 AND s.version = $v), 0)
            FROM photos p LEFT JOIN face_scans s ON s.photo_id = p.id WHERE {FaceCandidateSql};
            SELECT IFNULL(SUM(kind = 0), 0), IFNULL(SUM(kind = 0 AND groupable = 1), 0), IFNULL(SUM(kind <> 0), 0) FROM faces;
            SELECT IFNULL(SUM(kind = 0), 0), IFNULL(SUM(kind <> 0), 0) FROM persons;
            """;
        cmd.Parameters.AddWithValue("$v", modelVersion);
        using var r = cmd.ExecuteReader();
        r.Read();
        int photos = r.GetInt32(0), done = r.GetInt32(1), failed = r.GetInt32(2);
        r.NextResult();
        r.Read();
        int faces = r.GetInt32(0), groupable = r.GetInt32(1), pets = r.GetInt32(2);
        r.NextResult();
        r.Read();
        return new FaceStats(photos, done, failed, faces, groupable, pets, r.GetInt32(0), r.GetInt32(1));
    }

    /// <summary>
    /// 关掉「识别人物和宠物」：删掉全部人脸、宠物数据和名字（docs/design/people-pets.md 第 7 节）。
    /// 连接开着 secure_delete，删掉的内容覆盖成 0；之后再 <see cref="ScrubFreeSpace"/> 清掉 WAL 里的旧页。
    /// </summary>
    public void DeleteAllFaceData()
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM face_rejections;
            UPDATE persons SET cover_face_id = NULL;
            DELETE FROM faces;
            DELETE FROM persons;
            DELETE FROM face_scans;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>
    /// 分组要用的（第 5 节）：<paramref name="kind"/> 这一类里没分组的能分组的脸、拒绝记录，和已有的人（含藏起来的）各自的能分组的脸。
    /// </summary>
    public (List<ClusterFace> Unassigned, List<ClusterPerson> Persons, Dictionary<long, IReadOnlySet<long>> Rejected) GetClusterInput(FaceKind kind)
    {
        using var conn = Open();
        var unassigned = new List<ClusterFace>();
        var byPerson = new SortedDictionary<long, List<float[]>>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, embedding, person_id FROM faces WHERE kind = $k AND groupable = 1 ORDER BY id;";
            cmd.Parameters.AddWithValue("$k", (int)kind);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var v = FaceVectors.DecodeEmbedding(kind, (byte[])r[1]);
                if (r.IsDBNull(2)) unassigned.Add(new ClusterFace(r.GetInt64(0), v));
                else
                {
                    var pid = r.GetInt64(2);
                    if (!byPerson.TryGetValue(pid, out var list)) byPerson[pid] = list = [];
                    list.Add(v);
                }
            }
        }
        var rejected = new Dictionary<long, IReadOnlySet<long>>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT r.face_id, r.person_id FROM face_rejections r JOIN faces f ON f.id = r.face_id
                WHERE f.kind = $k AND f.person_id IS NULL;
                """;
            cmd.Parameters.AddWithValue("$k", (int)kind);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long fid = r.GetInt64(0);
                if (!rejected.TryGetValue(fid, out var set)) rejected[fid] = set = new HashSet<long>();
                ((HashSet<long>)set).Add(r.GetInt64(1));
            }
        }
        return (unassigned, byPerson.Select(kv => new ClusterPerson(kv.Key, kv.Value)).ToList(), rejected);
    }

    /// <summary>
    /// 写一次分组的结果（一个事务）。算的时候用户可能改过（起名字、拿掉、合并）：只动还没分组的脸，
    /// 归进去的人必须还在、没被这张脸拒绝；新组里还没分组的脸不够 <paramref name="minGroupSize"/> 张就不建。
    /// 最后给没有头像的人挑一张（最清楚、最大的）。返回归了组的脸数。
    /// </summary>
    public int ApplyClusterPlan(FaceKind kind, ClusterPlan plan, DateTime nowUtc, int minGroupSize = FaceClustering.MinGroupSize)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        int changed = 0;
        using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE faces SET person_id = $p, assigned_by = 0
                WHERE id = $f AND kind = $k AND person_id IS NULL
                  AND EXISTS(SELECT 1 FROM persons WHERE id = $p AND kind = $k)
                  AND NOT EXISTS(SELECT 1 FROM face_rejections WHERE face_id = $f AND person_id = $p);
                """;
            var pF = upd.Parameters.Add("$f", SqliteType.Integer);
            var pP = upd.Parameters.Add("$p", SqliteType.Integer);
            upd.Parameters.AddWithValue("$k", (int)kind);
            foreach (var (faceId, personId) in plan.Assignments)
            {
                (pF.Value, pP.Value) = (faceId, personId);
                changed += upd.ExecuteNonQuery();
            }

            using var free = conn.CreateCommand();
            free.Transaction = tx;
            free.CommandText = "SELECT 1 FROM faces WHERE id = $f AND kind = $k AND person_id IS NULL;";
            var fF = free.Parameters.Add("$f", SqliteType.Integer);
            free.Parameters.AddWithValue("$k", (int)kind);
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO persons(kind, created_at) VALUES ($k, $now) RETURNING id;";
            ins.Parameters.AddWithValue("$k", (int)kind);
            ins.Parameters.AddWithValue("$now", nowUtc.Ticks);
            foreach (var group in plan.NewGroups)
            {
                var ids = group.Where(id => { fF.Value = id; return free.ExecuteScalar() is not null; }).ToList();
                if (ids.Count < minGroupSize) continue;
                var pid = (long)ins.ExecuteScalar()!;
                pP.Value = pid;
                foreach (var id in ids)
                {
                    pF.Value = id;
                    changed += upd.ExecuteNonQuery();
                }
            }
        }
        PickMissingCovers(conn, tx, kind);
        tx.Commit();
        return changed;
    }

    /// <summary>合并组时的限制：起了名字的人；有脸被用户说过「这不是」对方的组对（脸现在所在的组, 拒绝的组）。</summary>
    public (HashSet<long> Named, HashSet<(long, long)> Forbidden) GetMergeConstraints(FaceKind kind)
    {
        using var conn = Open();
        var named = new HashSet<long>();
        var forbidden = new HashSet<(long, long)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM persons WHERE kind = $k AND name IS NOT NULL;";
            cmd.Parameters.AddWithValue("$k", (int)kind);
            using var r = cmd.ExecuteReader();
            while (r.Read()) named.Add(r.GetInt64(0));
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT DISTINCT f.person_id, r.person_id FROM face_rejections r JOIN faces f ON f.id = r.face_id
                WHERE f.kind = $k AND f.person_id IS NOT NULL;
                """;
            cmd.Parameters.AddWithValue("$k", (int)kind);
            using var r = cmd.ExecuteReader();
            while (r.Read()) forbidden.Add((r.GetInt64(0), r.GetInt64(1)));
        }
        return (named, forbidden);
    }

    /// <summary>
    /// 自动合并组（一个事务）：脸、拒绝记录移到并进的组，删掉原来的组。两个都起了名字的、或者其中一个已经没了的跳过。
    /// 返回合并了几个组。
    /// </summary>
    public int ApplyMerges(FaceKind kind, IReadOnlyList<(long From, long Into)> merges)
    {
        if (merges.Count == 0) return 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        int done = 0;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COUNT(*) FROM persons a, persons b
            WHERE a.id = $from AND b.id = $into AND a.kind = $k AND b.kind = $k AND (a.name IS NULL OR b.name IS NULL);
            """;
        var pFrom = cmd.Parameters.Add("$from", SqliteType.Integer);
        var pInto = cmd.Parameters.Add("$into", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$k", (int)kind);
        using var move = conn.CreateCommand();
        move.Transaction = tx;
        move.CommandText = """
            UPDATE persons SET name = IFNULL(name, (SELECT name FROM persons WHERE id = $from)) WHERE id = $into;
            UPDATE faces SET person_id = $into WHERE person_id = $from;
            UPDATE OR IGNORE face_rejections SET person_id = $into WHERE person_id = $from;
            DELETE FROM persons WHERE id = $from;
            """;
        var mFrom = move.Parameters.Add("$from", SqliteType.Integer);
        var mInto = move.Parameters.Add("$into", SqliteType.Integer);
        foreach (var (from, into) in merges)
        {
            (pFrom.Value, pInto.Value) = (from, into);
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) continue;
            (mFrom.Value, mInto.Value) = (from, into);
            move.ExecuteNonQuery();
            done++;
        }
        tx.Commit();
        return done;
    }

    /// <summary>给没有头像的人挑头像（分组每次都调：照片删了、进了最近删除以后换一张）。</summary>
    public void PickMissingCovers(FaceKind kind)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        PickMissingCovers(conn, tx, kind);
        tx.Commit();
    }

    /// <summary>
    /// 没有头像的人（新组、头像那张脸被删了）挑一张：能分组的里按「清晰度（封顶 100；猫狗没有清晰度算 100）× 分数 × 框的像素面积」最大的，平局按 id。
    /// </summary>
    private static void PickMissingCovers(SqliteConnection conn, SqliteTransaction tx, FaceKind kind)
    {
        var best = new Dictionary<long, (double Q, long Id)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // 头像那张脸的照片进了最近删除、或者被拿出这个人了：重新挑
            cmd.CommandText = $"""
                UPDATE persons SET cover_face_id = NULL
                WHERE kind = $k AND cover_face_id IS NOT NULL AND NOT EXISTS(
                    SELECT 1 FROM faces f JOIN photos ph ON ph.id = f.photo_id
                    WHERE f.id = persons.cover_face_id AND f.person_id = persons.id AND {VisiblePhotoSql});
                """;
            cmd.Parameters.AddWithValue("$k", (int)kind);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                SELECT f.person_id, f.id, f.sharpness, f.score, f.w * f.h * IFNULL(ph.width * ph.height, 1)
                FROM faces f JOIN persons p ON p.id = f.person_id JOIN photos ph ON ph.id = f.photo_id
                WHERE p.kind = $k AND p.cover_face_id IS NULL AND f.groupable = 1 AND {VisiblePhotoSql}
                ORDER BY f.id;
                """;
            cmd.Parameters.AddWithValue("$k", (int)kind);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long pid = r.GetInt64(0), fid = r.GetInt64(1);
                double sharp = r.GetDouble(2);
                double q = (sharp > 0 ? Math.Min(sharp, 100) : 100) * r.GetDouble(3) * r.GetDouble(4);
                if (!best.TryGetValue(pid, out var b) || q > b.Q) best[pid] = (q, fid);
            }
        }
        using var set = conn.CreateCommand();
        set.Transaction = tx;
        set.CommandText = "UPDATE persons SET cover_face_id = $f WHERE id = $p;";
        var sF = set.Parameters.Add("$f", SqliteType.Integer);
        var sP = set.Parameters.Add("$p", SqliteType.Integer);
        foreach (var (pid, (_, fid)) in best)
        {
            (sF.Value, sP.Value) = (fid, pid);
            set.ExecuteNonQuery();
        }
    }

    /// <summary>全部的人和宠物（按照片多少，平局按 id）。</summary>
    public IReadOnlyList<PersonSummary> GetPersons()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, p.kind, p.name, p.hidden, p.cover_face_id, COUNT(f.id), COUNT(DISTINCT f.photo_id)
            FROM persons p LEFT JOIN (SELECT f.id, f.photo_id, f.person_id FROM faces f JOIN photos ph ON ph.id = f.photo_id
                                      WHERE {VisiblePhotoSql}) f ON f.person_id = p.id
            GROUP BY p.id ORDER BY COUNT(DISTINCT f.photo_id) DESC, p.id;
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<PersonSummary>();
        while (r.Read())
            list.Add(new PersonSummary(r.GetInt64(0), (FaceKind)r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3) != 0,
                r.IsDBNull(4) ? null : r.GetInt64(4), r.GetInt32(5), r.GetInt32(6)));
        return list;
    }

    /// <summary>一张脸都不剩、也没起名字的人物（照片删了、移进私密相册以后）。名字起了的留着：以后又有照片时回来（第 6 节）。</summary>
    private static void DeleteEmptyUnnamedPersons(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM persons WHERE name IS NULL AND NOT EXISTS(SELECT 1 FROM faces WHERE faces.person_id = persons.id);";
        cmd.ExecuteNonQuery();
    }
}
