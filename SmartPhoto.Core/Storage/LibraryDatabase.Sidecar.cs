using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Sidecar;

namespace SmartPhoto.Core.Storage;

/// <summary>要写出的 sidecar。<paramref name="Data"/> 为 null：数据库里的配方是新版本写的，表示不了，这次不碰文件。</summary>
public sealed record PendingSidecar(long Id, string PhotoPath, long UserDataAtTicks, SidecarData? Data);

/// <summary>扫描时比较用：这张照片在数据库里的 sidecar 状态。</summary>
public readonly record struct SidecarState(long Id, long? SidecarMTimeTicks, long? UserDataAtTicks, bool Dirty, bool HasUserData);

// 照片旁边的 sidecar（docs/design/sidecar.md）。「待写」由 v12 的触发器标，这里只负责查、记结果、读进来。
public sealed partial class LibraryDatabase
{
    private const string UserDataColumns = """
        p.is_favorite, p.user_taken_at, p.user_lat, p.user_lon, p.user_loc_state,
        (SELECT recipe_json FROM edits e WHERE e.photo_id = p.id), p.user_data_at, p.user_place
        """;

    /// <summary>从 <see cref="UserDataColumns"/>（从第 <paramref name="o"/> 列开始）拼出 sidecar 内容；配方是新版本写的时返回 null。</summary>
    private static SidecarData? ReadUserData(SqliteDataReader r, int o)
    {
        EditRecipe? edit = null;
        if (!r.IsDBNull(o + 5))
        {
            try { edit = EditRecipeJson.Parse(r.GetString(o + 5)); }
            catch (Exception ex) when (ex is NotSupportedException or FormatException or System.Text.Json.JsonException) { return null; }
        }
        var state = (UserLocationState)r.GetInt32(o + 4);
        SidecarLocation? location = state switch
        {
            UserLocationState.Removed => new SidecarLocation(UserLocationState.Removed),
            UserLocationState.Set or UserLocationState.Suggested when !r.IsDBNull(o + 2) && !r.IsDBNull(o + 3)
                => new SidecarLocation(state, r.GetDouble(o + 2), r.GetDouble(o + 3)),
            _ => null,
        };
        return new SidecarData(
            new DateTime(r.IsDBNull(o + 6) ? 0 : r.GetInt64(o + 6), DateTimeKind.Utc),
            Favorite: r.GetInt64(o) != 0,
            TakenAt: r.IsDBNull(o + 1) ? null : new DateTime(r.GetInt64(o + 1), DateTimeKind.Unspecified),
            Location: location,
            Edit: edit,
            Place: r.IsDBNull(o + 7) ? null : r.GetString(o + 7));
    }

    /// <summary>标着「待写」的照片（文件还在的），最多 <paramref name="limit"/> 张。</summary>
    public IReadOnlyList<PendingSidecar> GetPendingSidecars(int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, f.path, p.rel_path, {UserDataColumns}
            FROM photos p JOIN folders f ON f.id = p.folder_id
            WHERE p.sidecar_dirty = 1 AND p.is_deleted = 0
            ORDER BY p.id LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<PendingSidecar>();
        while (r.Read())
        {
            var data = ReadUserData(r, 3);
            list.Add(new PendingSidecar(r.GetInt64(0), Path.Combine(r.GetString(1), r.GetString(2)),
                r.IsDBNull(9) ? 0 : r.GetInt64(9), data));
        }
        return list;
    }

    /// <summary>
    /// 写好了（或删掉了，<paramref name="mtimeTicks"/> 为 null）。只有用户数据在读出来之后没再改过才清掉「待写」，
    /// 否则留着下次再写新的。
    /// </summary>
    public void MarkSidecarWritten(long id, long userDataAtTicks, long? mtimeTicks)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE photos SET sidecar_dirty = 0, sidecar_mtime = $m WHERE id = $id AND IFNULL(user_data_at, 0) = $u;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$u", userDataAtTicks);
        cmd.Parameters.AddWithValue("$m", (object?)mtimeTicks ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>设置里重新打开时：所有有用户数据的照片都重新写一遍。</summary>
    public void MarkAllSidecarsDirty()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE photos SET sidecar_dirty = 1
            WHERE is_deleted = 0 AND (is_favorite = 1 OR user_taken_at IS NOT NULL OR user_loc_state <> 0 OR user_place IS NOT NULL
                                      OR id IN (SELECT photo_id FROM edits) OR sidecar_mtime IS NOT NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>诊断用：待写的、已经写出去的。</summary>
    public (int Pending, int Written) CountSidecars()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT IFNULL(SUM(sidecar_dirty = 1), 0), IFNULL(SUM(sidecar_dirty = 0 AND sidecar_mtime IS NOT NULL), 0)
            FROM photos WHERE is_deleted = 0;
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1));
    }

    /// <summary>一个文件夹里（还在的）照片的 sidecar 状态，按相对路径（不分大小写）。</summary>
    public Dictionary<string, SidecarState> LoadSidecarStates(long folderId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, rel_path, sidecar_mtime, user_data_at, sidecar_dirty,
                   (is_favorite = 1 OR user_taken_at IS NOT NULL OR user_loc_state <> 0 OR user_place IS NOT NULL
                    OR id IN (SELECT photo_id FROM edits))
            FROM photos WHERE folder_id = $f AND is_deleted = 0;
            """;
        cmd.Parameters.AddWithValue("$f", folderId);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, SidecarState>(StringComparer.OrdinalIgnoreCase);
        while (r.Read())
            map[r.GetString(1)] = new SidecarState(r.GetInt64(0), r.IsDBNull(2) ? null : r.GetInt64(2),
                r.IsDBNull(3) ? null : r.GetInt64(3), r.GetInt64(4) != 0, r.GetInt64(5) != 0);
        return map;
    }

    /// <summary>这张照片现在的用户数据（和 sidecar 比较用）；配方是新版本写的时 null。</summary>
    public SidecarData? GetUserData(long id)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {UserDataColumns} FROM photos p WHERE p.id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadUserData(r, 0) : null;
    }

    /// <summary>sidecar 和数据库一样：只记下它的修改时间，下次扫描不再读。</summary>
    public void MarkSidecarSeen(long id, long mtimeTicks)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE photos SET sidecar_mtime = $m WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$m", mtimeTicks);
        cmd.ExecuteNonQuery();
    }

    /// <summary>数据库的更新：标「待写」，用数据库的覆盖回去。</summary>
    public void MarkSidecarDirty(long id)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE photos SET sidecar_dirty = 1 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 用 sidecar 的整份替换这张照片的用户数据（收藏、日期、位置、地名、配方），记下 sidecar 的修改时间和 updatedAt，
    /// 不标「待写」（是从文件读进来的）。
    /// 返回 true：原来改过的日期或位置被清掉了，生效的值要按文件重读（调用方 <c>LibraryScanner.ReadRecord</c> + <see cref="UpsertPhotos"/>）。
    /// </summary>
    public bool ApplySidecar(long id, SidecarData data, long mtimeTicks)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        SqliteCommand Cmd(string sql)
        {
            var c = conn.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            c.Parameters.AddWithValue("$id", id);
            return c;
        }

        long? userTaken; UserLocationState locState; string? oldHash;
        using (var q = Cmd("SELECT user_taken_at, user_loc_state, (SELECT recipe_hash FROM edits WHERE photo_id = $id) FROM photos WHERE id = $id;"))
        using (var r = q.ExecuteReader())
        {
            if (!r.Read()) return false;
            userTaken = r.IsDBNull(0) ? null : r.GetInt64(0);
            locState = (UserLocationState)r.GetInt32(1);
            oldHash = r.IsDBNull(2) ? null : r.GetString(2);
        }
        bool reread = false;

        using (var c = Cmd("UPDATE photos SET is_favorite = $f WHERE id = $id;"))
        {
            c.Parameters.AddWithValue("$f", data.Favorite ? 1 : 0);
            c.ExecuteNonQuery();
        }

        if (data.TakenAt is { } t)
        {
            using var c = Cmd($"UPDATE photos SET user_taken_at = $t, taken_at = $t, taken_at_source = {(int)TakenAtSource.UserSet} WHERE id = $id;");
            c.Parameters.AddWithValue("$t", t.Ticks);
            c.ExecuteNonQuery();
        }
        else if (userTaken is not null)
        {
            using var c = Cmd("UPDATE photos SET user_taken_at = NULL, meta_rev = 0 WHERE id = $id;");
            c.ExecuteNonQuery();
            reread = true;
        }

        if (data.Location is { } loc)
        {
            using var c = loc.State == UserLocationState.Removed
                ? Cmd($"UPDATE photos SET user_lat = NULL, user_lon = NULL, lat = NULL, lon = NULL, user_loc_state = {(int)UserLocationState.Removed} WHERE id = $id;")
                : Cmd("UPDATE photos SET user_lat = $lat, user_lon = $lon, lat = $lat, lon = $lon, user_loc_state = $s WHERE id = $id;");
            if (loc.State != UserLocationState.Removed)
            {
                c.Parameters.AddWithValue("$lat", loc.Latitude);
                c.Parameters.AddWithValue("$lon", loc.Longitude);
                c.Parameters.AddWithValue("$s", (int)loc.State);
            }
            c.ExecuteNonQuery();
        }
        else if (locState != UserLocationState.None)
        {
            using var c = Cmd("UPDATE photos SET user_lat = NULL, user_lon = NULL, user_loc_state = 0, meta_rev = 0 WHERE id = $id;");
            c.ExecuteNonQuery();
            reread = true;
        }

        // 地名在位置之后写（改位置的 SQL 不碰 user_place，这里整份替换）
        using (var c = Cmd("UPDATE photos SET user_place = $p WHERE id = $id;"))
        {
            c.Parameters.AddWithValue("$p", (object?)Geo.PlaceNameTable.Normalize(data.Place) ?? DBNull.Value);
            c.ExecuteNonQuery();
        }

        var recipe = data.Edit?.Normalized();
        if (recipe is { IsIdentity: false })
        {
            var json = EditRecipeJson.Serialize(recipe);
            var hash = EditRecipeJson.Hash(json);
            if (hash != oldHash)
            {
                using var c = Cmd("""
                    INSERT INTO edits(photo_id, version, recipe_json, recipe_hash, updated_at)
                    VALUES ($id, $v, $json, $hash, $now)
                    ON CONFLICT(photo_id) DO UPDATE SET
                        version = excluded.version, recipe_json = excluded.recipe_json,
                        recipe_hash = excluded.recipe_hash, updated_at = excluded.updated_at;
                    UPDATE photos SET thumb_state = 0, phash = NULL, phash_fine = NULL, phash_state = 0, sharpness = NULL WHERE id = $id;
                    """);
                c.Parameters.AddWithValue("$v", EditRecipeJson.VersionOf(recipe));
                c.Parameters.AddWithValue("$json", json);
                c.Parameters.AddWithValue("$hash", hash);
                c.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
                c.ExecuteNonQuery();
            }
        }
        else if (oldHash is not null)
        {
            using var c = Cmd("""
                DELETE FROM edits WHERE photo_id = $id;
                UPDATE photos SET thumb_state = 0, phash = NULL, phash_fine = NULL, phash_state = 0, sharpness = NULL WHERE id = $id;
                """);
            c.ExecuteNonQuery();
        }

        // 上面的改动触发器会标「待写」：这是从文件读进来的，清掉，修改时间用 sidecar 的
        using (var c = Cmd("UPDATE photos SET sidecar_dirty = 0, sidecar_mtime = $m, user_data_at = $u WHERE id = $id;"))
        {
            c.Parameters.AddWithValue("$m", mtimeTicks);
            c.Parameters.AddWithValue("$u", data.UpdatedAtUtc.Ticks);
            c.ExecuteNonQuery();
        }
        tx.Commit();
        return reread;
    }
}
