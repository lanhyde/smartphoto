using Microsoft.Data.Sqlite;

namespace SmartPhoto.Core.Storage;

/// <summary>从备份恢复以后，合并进来了多少（docs/design/backup.md 第 4 节第 4 条）。</summary>
public sealed record RestoreMergeResult(int PhotosWithUserData, int Edits, int AlbumsCreated, int AlbumPhotos, int FacesCopied, int PeopleNamed);

public sealed partial class LibraryDatabase
{
    /// <summary>完整路径 → 图库里的照片 id（恢复以后扫描完，按拷到哪里对上）。找不到的不在结果里。</summary>
    public Dictionary<string, long> GetPhotoIdsByPath(IEnumerable<string> fullPaths)
    {
        var folders = GetFolders().Select(f => (f.Id, Path: Path.TrimEndingDirectorySeparator(f.Path) + "\\")).ToList();
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM photos WHERE folder_id = $f AND rel_path = $r AND is_deleted = 0;";
        var pf = cmd.Parameters.Add("$f", SqliteType.Integer);
        var pr = cmd.Parameters.Add("$r", SqliteType.Text);
        foreach (var path in fullPaths)
        {
            var folder = folders.Where(f => path.StartsWith(f.Path, StringComparison.OrdinalIgnoreCase)).MaxBy(f => f.Path.Length);
            if (folder.Path is null) continue;
            pf.Value = folder.Id;
            pr.Value = path[folder.Path.Length..];
            if (cmd.ExecuteScalar() is long id) result[path] = id;
        }
        return result;
    }

    /// <summary>
    /// 准备好备份里的数据库快照：比程序旧的升级到现在的格式（升级时删掉的识别结果表不影响），比程序新的不读。
    /// 返回出错原因；能用时 null。
    /// </summary>
    public string? PrepareBackupDatabase(string backupDb)
    {
        long theirs = UserVersion(backupDb), ours;
        using (var conn = Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA user_version;";
            ours = (long)cmd.ExecuteScalar()!;
        }
        if (theirs > ours) return L("此备份由更新版本的 SmartPhoto 创建。请将 SmartPhoto 更新至最新版本，然后再恢复相簿、人物名称等数据。");
        if (theirs < ours)
        {
            try { _ = new LibraryDatabase(backupDb); }
            catch (SqliteException ex) { return L("无法读取备份中的图库数据：") + ex.Message; }
            finally { SqliteConnection.ClearAllPools(); }
        }
        return null;

        static long UserVersion(string path)
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            return (long)cmd.ExecuteScalar()!;
        }
    }

    /// <summary>
    /// 把备份里的数据库的用户数据合并进现在的图库（第 4 节第 4 条）。<paramref name="map"/>：备份里的照片 id → 现在的照片 id。
    /// <list type="bullet">
    /// <item>收藏、改过的日期、位置、地名、编辑：只给现在<b>没有</b>用户数据的照片（有 sidecar 的扫描时已经读回来了；现在改过的以现在的为准）。</item>
    /// <item>相簿：同名的合并，没有的新建。</item>
    /// <item>人脸、人物：现在还没识别过人脸的照片，把备份里的人脸和人物整个拿过来（不用再算）；已经识别过的，
    ///   按位置对上同一张脸，把名字给现在的人物——现在的人物已经有名字的不改。</item>
    /// </list>
    /// 先用 <see cref="PrepareBackupDatabase"/> 检查、升级过。
    /// </summary>
    public RestoreMergeResult MergeFromBackup(string backupDb, IReadOnlyDictionary<long, long> map)
    {
        using var conn = Open();
        using (var attach = conn.CreateCommand())
        {
            attach.CommandText = "ATTACH DATABASE $p AS b;";
            attach.Parameters.AddWithValue("$p", backupDb);
            attach.ExecuteNonQuery();
        }
        try
        {
            using var tx = conn.BeginTransaction();
            SqliteCommand Cmd(string sql)
            {
                var c = conn.CreateCommand();
                c.Transaction = tx;
                c.CommandText = sql;
                return c;
            }

            using (var c = Cmd("CREATE TEMP TABLE IF NOT EXISTS rmap(b INTEGER PRIMARY KEY, c INTEGER NOT NULL); DELETE FROM rmap;"))
                c.ExecuteNonQuery();
            using (var c = Cmd("INSERT OR IGNORE INTO rmap(b, c) SELECT $b, $c WHERE EXISTS(SELECT 1 FROM photos WHERE id = $c);"))
            {
                var pb = c.Parameters.Add("$b", SqliteType.Integer);
                var pc = c.Parameters.Add("$c", SqliteType.Integer);
                foreach (var (b, cur) in map) { pb.Value = b; pc.Value = cur; c.ExecuteNonQuery(); }
            }

            // ---- 收藏、日期、位置、地名、编辑：现在完全没有用户数据的才给 ----
            using (var c = Cmd("""
                CREATE TEMP TABLE IF NOT EXISTS rfresh(c INTEGER PRIMARY KEY, b INTEGER NOT NULL); DELETE FROM rfresh;
                INSERT INTO rfresh(c, b)
                SELECT m.c, m.b FROM rmap m JOIN photos p ON p.id = m.c
                WHERE p.user_data_at IS NULL AND NOT EXISTS(SELECT 1 FROM edits e WHERE e.photo_id = m.c);
                """)) c.ExecuteNonQuery();
            int userData;
            using (var c = Cmd($"""
                UPDATE photos AS p SET
                    is_favorite = bp.is_favorite,
                    user_taken_at = bp.user_taken_at,
                    taken_at = COALESCE(bp.user_taken_at, p.taken_at),
                    taken_at_source = CASE WHEN bp.user_taken_at IS NOT NULL THEN {(int)TakenAtSource.UserSet} ELSE p.taken_at_source END,
                    user_lat = bp.user_lat, user_lon = bp.user_lon, user_loc_state = bp.user_loc_state, user_place = bp.user_place,
                    lat = CASE WHEN bp.user_loc_state <> 0 THEN bp.user_lat ELSE p.lat END,
                    lon = CASE WHEN bp.user_loc_state <> 0 THEN bp.user_lon ELSE p.lon END
                FROM rfresh r JOIN b.photos bp ON bp.id = r.b
                WHERE p.id = r.c
                  AND (bp.is_favorite <> 0 OR bp.user_taken_at IS NOT NULL OR bp.user_loc_state <> 0 OR bp.user_place IS NOT NULL);
                """)) userData = c.ExecuteNonQuery();
            int edits;
            using (var c = Cmd("""
                INSERT INTO edits(photo_id, version, recipe_json, recipe_hash, updated_at)
                SELECT r.c, e.version, e.recipe_json, e.recipe_hash, e.updated_at
                FROM rfresh r JOIN b.edits e ON e.photo_id = r.b;
                """)) edits = c.ExecuteNonQuery();
            using (var c = Cmd("""
                UPDATE photos SET thumb_state = 0, phash = NULL, phash_fine = NULL, phash_state = 0, sharpness = NULL
                WHERE id IN (SELECT r.c FROM rfresh r JOIN b.edits e ON e.photo_id = r.b);
                """)) c.ExecuteNonQuery();

            // ---- 相簿：只管有照片恢复了的相簿 ----
            int albumsCreated = 0, albumPhotos = 0;
            var bAlbums = new List<(long Id, string Name, long Created)>();
            using (var c = Cmd("""
                SELECT a.id, a.name, a.created_at FROM b.albums a
                WHERE EXISTS(SELECT 1 FROM b.album_photos ap JOIN rmap m ON m.b = ap.photo_id WHERE ap.album_id = a.id)
                ORDER BY a.id;
                """))
            using (var r = c.ExecuteReader())
                while (r.Read()) bAlbums.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2)));
            foreach (var (bId, name, created) in bAlbums)
            {
                long albumId;
                using (var c = Cmd("SELECT id FROM albums WHERE name = $n COLLATE NOCASE ORDER BY id LIMIT 1;"))
                {
                    c.Parameters.AddWithValue("$n", name);
                    if (c.ExecuteScalar() is long existing) albumId = existing;
                    else
                    {
                        using var ins = Cmd("INSERT INTO albums(name, created_at) VALUES ($n, $t) RETURNING id;");
                        ins.Parameters.AddWithValue("$n", name);
                        ins.Parameters.AddWithValue("$t", created);
                        albumId = (long)ins.ExecuteScalar()!;
                        albumsCreated++;
                    }
                }
                using var add = Cmd("""
                    INSERT OR IGNORE INTO album_photos(album_id, photo_id, added_at)
                    SELECT $a, m.c, ap.added_at FROM b.album_photos ap JOIN rmap m ON m.b = ap.photo_id WHERE ap.album_id = $ba;
                    """);
                add.Parameters.AddWithValue("$a", albumId);
                add.Parameters.AddWithValue("$ba", bId);
                albumPhotos += add.ExecuteNonQuery();
            }

            var (facesCopied, peopleNamed) = MergeFaces(Cmd);

            tx.Commit();
            return new RestoreMergeResult(userData, edits, albumsCreated, albumPhotos, facesCopied, peopleNamed);
        }
        finally
        {
            using var detach = conn.CreateCommand();
            detach.CommandText = "DETACH DATABASE b;";
            detach.ExecuteNonQuery();
        }
    }

    private sealed record BackupFace(long Id, long PhotoId, int Kind, double X, double Y, double W, double H, long? PersonId);

    /// <summary>人脸、人物（见 <see cref="MergeFromBackup"/>）。返回（拿过来的人脸数，起了名字的人物 / 人脸数）。</summary>
    private static (int FacesCopied, int PeopleNamed) MergeFaces(Func<string, SqliteCommand> Cmd)
    {
        // 备份里的人物
        var bPersons = new Dictionary<long, (int Kind, string? Name, bool Hidden, long Created, long? Cover)>();
        using (var c = Cmd("SELECT id, kind, name, hidden, created_at, cover_face_id FROM b.persons;"))
        using (var r = c.ExecuteReader())
            while (r.Read())
                bPersons[r.GetInt64(0)] = (r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetBoolean(3), r.GetInt64(4), r.IsDBNull(5) ? null : r.GetInt64(5));

        var personMap = new Dictionary<long, long>();   // 备份里的人物 → 现在的
        var created = new HashSet<long>();
        long? FindNamed(int kind, string name)
        {
            using var c = Cmd("SELECT id FROM persons WHERE kind = $k AND name = $n COLLATE NOCASE ORDER BY id LIMIT 1;");
            c.Parameters.AddWithValue("$k", kind);
            c.Parameters.AddWithValue("$n", name);
            return c.ExecuteScalar() as long?;
        }
        long Create(int kind, string? name, bool hidden, long createdAt)
        {
            using var c = Cmd("INSERT INTO persons(kind, name, hidden, created_at) VALUES ($k, $n, $h, $t) RETURNING id;");
            c.Parameters.AddWithValue("$k", kind);
            c.Parameters.AddWithValue("$n", (object?)name ?? DBNull.Value);
            c.Parameters.AddWithValue("$h", hidden ? 1 : 0);
            c.Parameters.AddWithValue("$t", createdAt);
            var id = (long)c.ExecuteScalar()!;
            created.Add(id);
            return id;
        }
        long MapPerson(long bId)
        {
            if (personMap.TryGetValue(bId, out var cur)) return cur;
            var p = bPersons[bId];
            cur = p.Name is not null && FindNamed(p.Kind, p.Name) is { } named ? named : Create(p.Kind, p.Name, p.Hidden, p.Created);
            personMap[bId] = cur;
            return cur;
        }

        // 哪些照片：现在识别过没有、备份里识别过没有
        var pairs = new List<(long B, long C, bool CurrentScanned)>();
        using (var c = Cmd("""
            SELECT m.b, m.c, EXISTS(SELECT 1 FROM face_scans s WHERE s.photo_id = m.c)
            FROM rmap m WHERE EXISTS(SELECT 1 FROM b.face_scans s WHERE s.photo_id = m.b);
            """))
        using (var r = c.ExecuteReader())
            while (r.Read()) pairs.Add((r.GetInt64(0), r.GetInt64(1), r.GetBoolean(2)));

        int copied = 0, named = 0;
        var faceMap = new Dictionary<long, long>();
        foreach (var (b, cur, scanned) in pairs)
        {
            if (!scanned)
            {
                // 整个拿过来：识别结果 + 人脸 + 人物
                using (var c = Cmd("INSERT INTO face_scans(photo_id, version, state, done_at) SELECT $c, version, state, done_at FROM b.face_scans WHERE photo_id = $b;"))
                {
                    c.Parameters.AddWithValue("$c", cur);
                    c.Parameters.AddWithValue("$b", b);
                    c.ExecuteNonQuery();
                }
                var faces = new List<(long Id, long? Person)>();
                using (var c = Cmd("SELECT id, person_id FROM b.faces WHERE photo_id = $b ORDER BY id;"))
                {
                    c.Parameters.AddWithValue("$b", b);
                    using var r = c.ExecuteReader();
                    while (r.Read()) faces.Add((r.GetInt64(0), r.IsDBNull(1) ? null : r.GetInt64(1)));
                }
                foreach (var (faceId, person) in faces)
                {
                    using var c = Cmd("""
                        INSERT INTO faces(photo_id, kind, x, y, w, h, landmarks, score, sharpness, groupable, embedding, person_id, assigned_by)
                        SELECT $c, kind, x, y, w, h, landmarks, score, sharpness, groupable, embedding, $p, assigned_by FROM b.faces WHERE id = $f
                        RETURNING id;
                        """);
                    c.Parameters.AddWithValue("$c", cur);
                    c.Parameters.AddWithValue("$f", faceId);
                    c.Parameters.AddWithValue("$p", person is { } bp && bPersons.ContainsKey(bp) ? MapPerson(bp) : DBNull.Value);
                    faceMap[faceId] = (long)c.ExecuteScalar()!;
                    copied++;
                }
                continue;
            }

            // 现在已经识别过：按位置对上同一张脸，只给名字
            var bFaces = ReadFaces(Cmd, "b.faces", b).Where(f => f.PersonId is { } p && bPersons.TryGetValue(p, out var bp) && bp.Name is not null).ToList();
            if (bFaces.Count == 0) continue;
            var cFaces = ReadFaces(Cmd, "faces", cur);
            foreach (var bf in bFaces)
            {
                var best = cFaces.Where(f => f.Kind == bf.Kind).Select(f => (Face: f, IoU: IoU(f, bf))).Where(x => x.IoU >= 0.5).MaxBy(x => x.IoU).Face;
                if (best is null) continue;
                var (kind, name) = (bPersons[bf.PersonId!.Value].Kind, bPersons[bf.PersonId!.Value].Name!);
                string? currentName = null;
                if (best.PersonId is { } cp)
                {
                    using var c = Cmd("SELECT name FROM persons WHERE id = $p;");
                    c.Parameters.AddWithValue("$p", cp);
                    currentName = c.ExecuteScalar() as string;
                }
                if (currentName is not null) continue;   // 现在的人物已经有名字：不改
                var target = FindNamed(kind, name);
                if (target is null && best.PersonId is { } unnamed)
                {
                    // 现在这张脸在一个没名字的人物里：给这个人物起名字（同一个人的其他照片一起有了名字）
                    using var c = Cmd("UPDATE persons SET name = $n WHERE id = $p;");
                    c.Parameters.AddWithValue("$n", name);
                    c.Parameters.AddWithValue("$p", unnamed);
                    c.ExecuteNonQuery();
                    named++;
                    continue;
                }
                target ??= Create(kind, name, bPersons[bf.PersonId!.Value].Hidden, bPersons[bf.PersonId!.Value].Created);
                using (var c = Cmd("UPDATE faces SET person_id = $p, assigned_by = 1 WHERE id = $f;"))
                {
                    c.Parameters.AddWithValue("$p", target);
                    c.Parameters.AddWithValue("$f", best.Id);
                    c.ExecuteNonQuery();
                }
                named++;
            }
        }

        // 新建的人物：封面用备份里的那张（拿过来了的话），不然用他随便一张脸
        foreach (var (bId, cur) in personMap)
        {
            if (!created.Contains(cur)) continue;
            long? cover = bPersons[bId].Cover is { } bc && faceMap.TryGetValue(bc, out var f) ? f : null;
            using var c = Cmd("UPDATE persons SET cover_face_id = COALESCE($f, (SELECT id FROM faces WHERE person_id = $p ORDER BY score DESC LIMIT 1)) WHERE id = $p;");
            c.Parameters.AddWithValue("$f", (object?)cover ?? DBNull.Value);
            c.Parameters.AddWithValue("$p", cur);
            c.ExecuteNonQuery();
        }
        named += personMap.Where(kv => created.Contains(kv.Value) && bPersons[kv.Key].Name is not null).Select(kv => kv.Value).Distinct().Count();
        return (copied, named);
    }

    private static List<BackupFace> ReadFaces(Func<string, SqliteCommand> Cmd, string table, long photoId)
    {
        using var c = Cmd($"SELECT id, photo_id, kind, x, y, w, h, person_id FROM {table} WHERE photo_id = $id;");
        c.Parameters.AddWithValue("$id", photoId);
        using var r = c.ExecuteReader();
        var list = new List<BackupFace>();
        while (r.Read())
            list.Add(new BackupFace(r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5), r.GetDouble(6), r.IsDBNull(7) ? null : r.GetInt64(7)));
        return list;
    }

    private static double IoU(BackupFace a, BackupFace b)
    {
        double x1 = Math.Max(a.X, b.X), y1 = Math.Max(a.Y, b.Y);
        double x2 = Math.Min(a.X + a.W, b.X + b.W), y2 = Math.Min(a.Y + a.H, b.Y + b.H);
        double inter = Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
        double union = a.W * a.H + b.W * b.H - inter;
        return union <= 0 ? 0 : inter / union;
    }
}
