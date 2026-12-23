using Microsoft.Data.Sqlite;

namespace SmartPhoto.Core.Storage;

// 手动改地名（docs/design/place-override.md）：photos.user_place，NULL = 用自动算的地名。
public sealed partial class LibraryDatabase
{
    /// <summary>几张照片现在的 user_place（撤销时原样写回，<see cref="SetUserPlaces"/>）。</summary>
    public IReadOnlyList<(long Id, string? Place)> GetUserPlaces(IEnumerable<long> ids)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT user_place FROM photos WHERE id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var list = new List<(long, string?)>();
        foreach (var id in ids)
        {
            pId.Value = id;
            using var r = cmd.ExecuteReader();
            if (r.Read()) list.Add((id, r.IsDBNull(0) ? null : r.GetString(0)));
        }
        return list;
    }

    /// <summary>
    /// 改地名（null 或空 = 复原为自动地名）。只改有位置的照片；返回真正改了的 id（没有位置的跳过）。
    /// 名字按 <see cref="Geo.PlaceNameTable.Normalize"/> 整理。
    /// </summary>
    public IReadOnlyList<long> SetUserPlace(IEnumerable<long> ids, string? place)
    {
        place = Geo.PlaceNameTable.Normalize(place);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = place is null
            ? "UPDATE photos SET user_place = NULL WHERE id = $id;"
            : "UPDATE photos SET user_place = $p WHERE id = $id AND lat IS NOT NULL AND lon IS NOT NULL;";
        cmd.Parameters.AddWithValue("$p", (object?)place ?? DBNull.Value);
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var changed = new List<long>();
        foreach (var id in ids)
        {
            pId.Value = id;
            if (cmd.ExecuteNonQuery() > 0) changed.Add(id);
        }
        tx.Commit();
        return changed;
    }

    /// <summary>每张照片设成给的值（null = 自动地名；不整理名字、不看有没有位置）。撤销时把 <see cref="GetUserPlaces"/> 读出来的写回也用它。</summary>
    public void SetUserPlaces(IEnumerable<(long Id, string? Place)> values)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET user_place = $p WHERE id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pP = cmd.Parameters.Add("$p", SqliteType.Text);
        foreach (var (id, place) in values)
        {
            pId.Value = id;
            pP.Value = (object?)place ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>图库里用过的地名（不含已删除的照片），最近改过的在前，最多 <paramref name="max"/> 个。</summary>
    public IReadOnlyList<string> GetRecentUserPlaces(int max)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT user_place FROM photos
            WHERE user_place IS NOT NULL AND is_deleted = 0
            GROUP BY user_place ORDER BY MAX(IFNULL(user_data_at, 0)) DESC, user_place LIMIT $max;
            """;
        cmd.Parameters.AddWithValue("$max", max);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }
}
