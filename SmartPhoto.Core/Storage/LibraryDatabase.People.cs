using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Storage;

/// <summary>用户合并两个人以后，撤销要用的东西（MergePersons 返回，UndoMerge 用）。</summary>
public sealed record PersonMergeUndo(
    long From, long Into, FaceKind Kind, string? FromName, bool FromHidden, long? FromCover, long FromCreatedAt,
    string? IntoNameBefore, bool IntoHiddenBefore,
    IReadOnlyList<(long FaceId, int AssignedBy)> Faces, IReadOnlyList<(long FaceId, bool IntoHadIt)> RejectedFaces);

/// <summary>裁头像要的：照片文件、脸框（相对转正后的整张图）。</summary>
public sealed record FaceCropSource(long FaceId, long PhotoId, string FullPath, float X, float Y, float W, float H);

public sealed partial class LibraryDatabase
{
    // 人物页：起名字、藏起来、合并（式样书 docs/design/people-pets.md 第 6 节）。

    /// <summary>照片网格里看得到的照片（删了的、最近删除里的、实况照片藏起来的视频不算）。</summary>
    private const string VisiblePhotoSql = "ph.is_deleted = 0 AND ph.trashed_at IS NULL AND ph.live_hidden = 0";

    /// <summary>名字整理：去掉首尾空白，空的算没名字。</summary>
    public static string? NormalizePersonName(string? name)
    {
        var t = name?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    /// <summary>起名字（null 或空白 = 去掉名字）。返回这个人还在不在。</summary>
    public bool RenamePerson(long personId, string? name)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE persons SET name = $n WHERE id = $p;";
        cmd.Parameters.AddWithValue("$n", (object?)NormalizePersonName(name) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$p", personId);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>藏起来 / 显示。</summary>
    public bool SetPersonHidden(long personId, bool hidden)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE persons SET hidden = $h WHERE id = $p;";
        cmd.Parameters.AddWithValue("$h", hidden ? 1 : 0);
        cmd.Parameters.AddWithValue("$p", personId);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>同一类里叫这个名字的别的人（不分大小写），给「要合并吗？」用。按 id。</summary>
    public IReadOnlyList<long> FindPersonsByName(FaceKind kind, string name, long exceptId)
    {
        var n = NormalizePersonName(name);
        if (n is null) return [];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM persons WHERE kind = $k AND id <> $x AND name = $n COLLATE NOCASE ORDER BY id;";
        cmd.Parameters.AddWithValue("$k", (int)kind);
        cmd.Parameters.AddWithValue("$x", exceptId);
        cmd.Parameters.AddWithValue("$n", n);
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    /// <summary>这个人出现在哪些照片里（看得到的照片）。</summary>
    public HashSet<long> GetPersonPhotoIds(long personId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT DISTINCT f.photo_id FROM faces f JOIN photos ph ON ph.id = f.photo_id WHERE f.person_id = $p AND {VisiblePhotoSql};";
        cmd.Parameters.AddWithValue("$p", personId);
        using var r = cmd.ExecuteReader();
        var set = new HashSet<long>();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }

    /// <summary>一张脸所在的照片文件和框（裁头像用）。脸没了返回 null。</summary>
    public FaceCropSource? GetFaceCropSource(long faceId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.id, f.photo_id, fo.path, ph.rel_path, f.x, f.y, f.w, f.h
            FROM faces f JOIN photos ph ON ph.id = f.photo_id JOIN folders fo ON fo.id = ph.folder_id
            WHERE f.id = $f;
            """;
        cmd.Parameters.AddWithValue("$f", faceId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new FaceCropSource(r.GetInt64(0), r.GetInt64(1), Path.Combine(r.GetString(2), r.GetString(3)),
            r.GetFloat(4), r.GetFloat(5), r.GetFloat(6), r.GetFloat(7));
    }

    /// <summary>全部脸的 id（清头像缓存里没主的文件用）。</summary>
    public HashSet<long> GetAllFaceIds()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM faces;";
        using var r = cmd.ExecuteReader();
        var set = new HashSet<long>();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }

    /// <summary>
    /// 用户把 from 合并进 into（同一类）：脸、拒绝记录移过去，from 删掉。into 没名字时用 from 的名字；
    /// 两个都起了名字时留 into 的。移过去的脸记成用户确认过的。返回撤销用的记录；合并不了（不同类、没了、同一个）返回 null。
    /// </summary>
    public PersonMergeUndo? MergePersons(long from, long into)
    {
        if (from == into) return null;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        PersonMergeUndo? undo;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT a.kind, a.name, a.hidden, a.cover_face_id, a.created_at, b.name, b.hidden
                FROM persons a, persons b WHERE a.id = $from AND b.id = $into AND a.kind = b.kind;
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$into", into);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            undo = new PersonMergeUndo(from, into, (FaceKind)r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt32(2) != 0,
                r.IsDBNull(3) ? null : r.GetInt64(3), r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetInt32(6) != 0, [], []);
        }
        var faces = new List<(long, int)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT id, assigned_by FROM faces WHERE person_id = $from ORDER BY id;";
            cmd.Parameters.AddWithValue("$from", from);
            using var r = cmd.ExecuteReader();
            while (r.Read()) faces.Add((r.GetInt64(0), r.GetInt32(1)));
        }
        var rejected = new List<(long, bool)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT r.face_id, EXISTS(SELECT 1 FROM face_rejections r2 WHERE r2.face_id = r.face_id AND r2.person_id = $into)
                FROM face_rejections r WHERE r.person_id = $from ORDER BY r.face_id;
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$into", into);
            using var r = cmd.ExecuteReader();
            while (r.Read()) rejected.Add((r.GetInt64(0), r.GetInt64(1) != 0));
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // 被拒绝过 into 的脸（用户说过「这不是 into」）不移过去：从 from 拿出来，回到没分组
            cmd.CommandText = """
                UPDATE persons SET name = IFNULL(name, (SELECT name FROM persons WHERE id = $from)) WHERE id = $into;
                UPDATE faces SET person_id = NULL, assigned_by = 0
                    WHERE person_id = $from AND id IN (SELECT face_id FROM face_rejections WHERE person_id = $into);
                UPDATE faces SET person_id = $into, assigned_by = 1 WHERE person_id = $from;
                UPDATE OR IGNORE face_rejections SET person_id = $into WHERE person_id = $from;
                DELETE FROM persons WHERE id = $from;
                """;
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$into", into);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return undo with { Faces = faces, RejectedFaces = rejected };
    }

    /// <summary>
    /// 撤销用户的合并：from 按原来的 id、名字、头像回来，原来是它的脸（还在 into 里的、或者回到没分组的）回去，拒绝记录回去，into 的名字复原。
    /// into 已经没了、或者 from 的 id 被占了时撤销不了，返回 false。
    /// </summary>
    public bool UndoMerge(PersonMergeUndo u)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT (SELECT COUNT(*) FROM persons WHERE id = $into) - (SELECT COUNT(*) FROM persons WHERE id = $from);";
            cmd.Parameters.AddWithValue("$from", u.From);
            cmd.Parameters.AddWithValue("$into", u.Into);
            if (Convert.ToInt64(cmd.ExecuteScalar()) != 1) return false;
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO persons(id, kind, name, cover_face_id, hidden, created_at) VALUES($from, $k, $n, NULL, $h, $c);
                UPDATE persons SET name = $in, hidden = $ih WHERE id = $into;
                """;
            cmd.Parameters.AddWithValue("$from", u.From);
            cmd.Parameters.AddWithValue("$into", u.Into);
            cmd.Parameters.AddWithValue("$k", (int)u.Kind);
            cmd.Parameters.AddWithValue("$n", (object?)u.FromName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$h", u.FromHidden ? 1 : 0);
            cmd.Parameters.AddWithValue("$c", u.FromCreatedAt);
            cmd.Parameters.AddWithValue("$in", (object?)u.IntoNameBefore ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ih", u.IntoHiddenBefore ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE faces SET person_id = $from, assigned_by = $a WHERE id = $f AND (person_id = $into OR person_id IS NULL);";
            cmd.Parameters.AddWithValue("$from", u.From);
            cmd.Parameters.AddWithValue("$into", u.Into);
            var pF = cmd.Parameters.Add("$f", SqliteType.Integer);
            var pA = cmd.Parameters.Add("$a", SqliteType.Integer);
            foreach (var (f, a) in u.Faces)
            {
                (pF.Value, pA.Value) = (f, a);
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // 合并时移到 into 的拒绝记录移回来；合并前 into 自己就有的（同一张脸两边都拒绝过）留着
            cmd.CommandText = """
                INSERT OR IGNORE INTO face_rejections(face_id, person_id) SELECT $f, $from WHERE EXISTS(SELECT 1 FROM faces WHERE id = $f);
                """;
            cmd.Parameters.AddWithValue("$from", u.From);
            var pF = cmd.Parameters.Add("$f", SqliteType.Integer);
            foreach (var (f, _) in u.RejectedFaces)
            {
                pF.Value = f;
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // 合并前 into 没有、从 from 移过来的拒绝记录去掉
            cmd.CommandText = "DELETE FROM face_rejections WHERE person_id = $into AND face_id = $f;";
            cmd.Parameters.AddWithValue("$into", u.Into);
            var pF = cmd.Parameters.Add("$f", SqliteType.Integer);
            foreach (var (f, intoHadIt) in u.RejectedFaces)
            {
                if (intoHadIt) continue;
                pF.Value = f;
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE persons SET cover_face_id = $cover WHERE id = $from AND EXISTS(SELECT 1 FROM faces WHERE id = $cover AND person_id = $from);
                UPDATE persons SET cover_face_id = NULL WHERE id = $into AND cover_face_id IN (SELECT id FROM faces WHERE person_id <> $into OR person_id IS NULL);
                """;
            cmd.Parameters.AddWithValue("$from", u.From);
            cmd.Parameters.AddWithValue("$into", u.Into);
            cmd.Parameters.AddWithValue("$cover", (object?)u.FromCover ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        PickMissingCovers(conn, tx, u.Kind);
        tx.Commit();
        return true;
    }

    // 改错（第 5 步）：「这不是 ××」、「可能也是 ××」。

    /// <summary>
    /// 「这不是 ××」：这个人在这几张照片里的脸拿出来（回到没分组），记下「这张脸 ≠ 这个人」，以后自动归组也不会再放进去。
    /// 头像那张被拿掉时换一张。返回撤销用的记录（没有拿掉任何脸时 null）。
    /// </summary>
    public FaceRejectUndo? RejectFaces(long personId, IReadOnlyCollection<long> photoIds)
    {
        if (photoIds.Count == 0) return null;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        FaceKind kind;
        long? cover;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT kind, cover_face_id FROM persons WHERE id = $p;";
            cmd.Parameters.AddWithValue("$p", personId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            kind = (FaceKind)r.GetInt32(0);
            cover = r.IsDBNull(1) ? null : r.GetInt64(1);
        }
        var faces = new List<(long FaceId, int AssignedBy, bool NewRejection)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT f.id, f.assigned_by, NOT EXISTS(SELECT 1 FROM face_rejections r WHERE r.face_id = f.id AND r.person_id = $p)
                FROM faces f WHERE f.person_id = $p AND f.photo_id = $ph ORDER BY f.id;
                """;
            cmd.Parameters.AddWithValue("$p", personId);
            var ph = cmd.Parameters.Add("$ph", SqliteType.Integer);
            foreach (var photo in photoIds.Distinct())
            {
                ph.Value = photo;
                using var r = cmd.ExecuteReader();
                while (r.Read()) faces.Add((r.GetInt64(0), r.GetInt32(1), r.GetInt64(2) != 0));
            }
        }
        if (faces.Count == 0) return null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE faces SET person_id = NULL, assigned_by = 0 WHERE id = $f;
                INSERT OR IGNORE INTO face_rejections(face_id, person_id) VALUES ($f, $p);
                """;
            cmd.Parameters.AddWithValue("$p", personId);
            var pf = cmd.Parameters.Add("$f", SqliteType.Integer);
            foreach (var (f, _, _) in faces)
            {
                pf.Value = f;
                cmd.ExecuteNonQuery();
            }
        }
        PickMissingCovers(conn, tx, kind);
        tx.Commit();
        return new FaceRejectUndo(personId, kind, cover, faces);
    }

    /// <summary>撤销「这不是 ××」：还没被分到别处的脸回到这个人，新记的「这不是」去掉，头像复原。这个人没了时返回 false。</summary>
    public bool UndoRejectFaces(FaceRejectUndo u)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT COUNT(*) FROM persons WHERE id = $p;";
            cmd.Parameters.AddWithValue("$p", u.PersonId);
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return false;
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE faces SET person_id = $p, assigned_by = $a WHERE id = $f AND person_id IS NULL;
                DELETE FROM face_rejections WHERE face_id = $f AND person_id = $p AND $new = 1;
                """;
            cmd.Parameters.AddWithValue("$p", u.PersonId);
            var pf = cmd.Parameters.Add("$f", SqliteType.Integer);
            var pa = cmd.Parameters.Add("$a", SqliteType.Integer);
            var pn = cmd.Parameters.Add("$new", SqliteType.Integer);
            foreach (var (f, a, n) in u.Faces)
            {
                (pf.Value, pa.Value, pn.Value) = (f, a, n ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
        }
        if (u.Cover is { } cover)
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE persons SET cover_face_id = $c WHERE id = $p AND EXISTS(SELECT 1 FROM faces WHERE id = $c AND person_id = $p);";
                cmd.Parameters.AddWithValue("$p", u.PersonId);
                cmd.Parameters.AddWithValue("$c", cover);
                cmd.ExecuteNonQuery();
            }
        PickMissingCovers(conn, tx, u.Kind);
        tx.Commit();
        return true;
    }

    /// <summary>「可能也是 ××」里点了「是」：没分组的这张脸归进这个人（用户确认过的），之前的「这不是」去掉。脸已经有组、不同类时不动，返回 false。</summary>
    public bool ConfirmFace(long faceId, long personId)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE faces SET person_id = $p, assigned_by = 1
            WHERE id = $f AND person_id IS NULL AND kind = (SELECT kind FROM persons WHERE id = $p);
            """;
        cmd.Parameters.AddWithValue("$f", faceId);
        cmd.Parameters.AddWithValue("$p", personId);
        if (cmd.ExecuteNonQuery() == 0) return false;
        cmd.CommandText = "DELETE FROM face_rejections WHERE face_id = $f AND person_id = $p;";
        cmd.ExecuteNonQuery();
        PickMissingCoversFor(conn, tx, personId);
        tx.Commit();
        return true;
    }

    /// <summary>「可能也是 ××」里点了「不是」：记下「这张脸 ≠ 这个人」（以后不再问，也不会自动归进去）。</summary>
    public bool RejectFace(long faceId, long personId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO face_rejections(face_id, person_id)
            SELECT $f, $p WHERE EXISTS(SELECT 1 FROM faces WHERE id = $f) AND EXISTS(SELECT 1 FROM persons WHERE id = $p);
            """;
        cmd.Parameters.AddWithValue("$f", faceId);
        cmd.Parameters.AddWithValue("$p", personId);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>「可能也是 ××」的候选（按接近程度从高到低）：只看能分组的、没分组的脸。</summary>
    public List<(long FaceId, double Score)> SuggestFaces(long personId)
    {
        FaceKind kind;
        using (var conn = Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT kind FROM persons WHERE id = $p;";
            cmd.Parameters.AddWithValue("$p", personId);
            if (cmd.ExecuteScalar() is not long k) return [];
            kind = (FaceKind)k;
        }
        var (unassigned, persons, rejected) = GetClusterInput(kind);
        return persons.FirstOrDefault(p => p.Id == personId) is { } person
            ? FaceClustering.Suggest(person, unassigned, FaceClustering.OptionsOf(kind), rejected)
            : [];
    }

    // 搜索、大图（第 6 步）。

    /// <summary>
    /// 搜索名字：没藏起来、起了名字的人和宠物里，名字就是这个词的（不分大小写）；没有时名字里包含这个词的。
    /// 返回他们出现的照片（看得到的）；一个都没匹配上返回 null。
    /// </summary>
    public PersonNameMatch? SearchPersonNames(string term)
    {
        var t = NormalizePersonName(term);
        if (t is null) return null;
        using var conn = Open();
        var exact = new List<long>();
        var partial = new List<long>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name FROM persons WHERE name IS NOT NULL AND hidden = 0;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var name = r.GetString(1);
                if (string.Equals(name, t, StringComparison.OrdinalIgnoreCase)) exact.Add(r.GetInt64(0));
                else if (name.Contains(t, StringComparison.OrdinalIgnoreCase)) partial.Add(r.GetInt64(0));
            }
        }
        var ids = exact.Count > 0 ? exact : partial;
        if (ids.Count == 0) return null;
        var photos = new HashSet<long>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT DISTINCT f.photo_id FROM faces f JOIN photos ph ON ph.id = f.photo_id WHERE f.person_id = $p AND {VisiblePhotoSql};";
            var p = cmd.Parameters.Add("$p", SqliteType.Integer);
            foreach (var id in ids)
            {
                p.Value = id;
                using var r = cmd.ExecuteReader();
                while (r.Read()) photos.Add(r.GetInt64(0));
            }
        }
        return new PersonNameMatch(exact.Count > 0, photos);
    }

    /// <summary>这张照片里认出的人和宠物（能分组的脸所归的人，按脸的 id），不管藏没藏、照片够不够（调用方再筛）。</summary>
    public IReadOnlyList<long> GetPhotoPersonIds(long photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT person_id FROM faces WHERE photo_id = $ph AND person_id IS NOT NULL AND groupable = 1 GROUP BY person_id ORDER BY MIN(id);";
        cmd.Parameters.AddWithValue("$ph", photoId);
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    private static void PickMissingCoversFor(SqliteConnection conn, SqliteTransaction tx, long personId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT kind FROM persons WHERE id = $p;";
        cmd.Parameters.AddWithValue("$p", personId);
        if (cmd.ExecuteScalar() is long k) PickMissingCovers(conn, tx, (FaceKind)k);
    }
}

/// <summary>
/// 搜索框里的词和人 / 宠物名字的匹配（第 6 步）：Exact = 有人就叫这个名字（不分大小写），PhotoIds 只是叫这个名字的人的照片；
/// 否则是名字里包含这个词的人的照片。
/// </summary>
public sealed record PersonNameMatch(bool Exact, IReadOnlySet<long> PhotoIds);

/// <summary>「这不是 ××」撤销用的：拿掉的脸（原来的确认标记、「这不是」是不是这次新记的）、原来的头像。</summary>
public sealed record FaceRejectUndo(long PersonId, FaceKind Kind, long? Cover, IReadOnlyList<(long FaceId, int AssignedBy, bool NewRejection)> Faces);
