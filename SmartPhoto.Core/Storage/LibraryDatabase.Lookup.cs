using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Scene;

namespace SmartPhoto.Core.Storage;

/// <summary>
/// 后台要认的一张：场景特征（单位长度）、那时的配方、生效的位置、点过「不是这个」的名字；
/// 原图路径，能不能从原图裁框（照片、没编辑过：编辑过的原图和特征对不上）。
/// </summary>
public sealed record LookupPending(long PhotoId, string? RecipeHash, float[] Embedding, GeoPoint? Location, IReadOnlySet<string> Rejected,
    string FullPath = "", bool CanCrop = false);

/// <summary>一个标签：名字表里的编号 + 把握（softmax 占比）。</summary>
public readonly record struct LookupTag(string LabelId, float Score);

public sealed partial class LibraryDatabase
{
    // 视觉查询（docs/design/visual-lookup.md 第 6、7 节）。只用已经算好的场景特征，所以候选照片和场景搜索一样。

    /// <summary>
    /// 要认的照片：场景特征是 <paramref name="sceneVersion"/> 的、分析完的，而且还没认过、认的时候表或规则不一样
    /// （<paramref name="tagVersion"/>）、或者场景特征的配方变了。新照片优先。
    /// </summary>
    public IReadOnlyList<LookupPending> GetLookupPending(int sceneVersion, int tagVersion, int limit) =>
        ReadLookupInputs("(l.photo_id IS NULL OR l.version <> $tv OR l.recipe_hash IS NOT s.recipe_hash)", sceneVersion, tagVersion, limit, null);

    /// <summary>一张照片认东西要的东西（大图里现查用）；没有分析完的场景特征时为 null。</summary>
    public LookupPending? GetLookupInput(long photoId, int sceneVersion) =>
        ReadLookupInputs("p.id = $id", sceneVersion, 0, 1, photoId) is [var one] ? one : null;

    private List<LookupPending> ReadLookupInputs(string where, int sceneVersion, int tagVersion, int limit, long? photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, s.recipe_hash, s.embedding, p.lat, p.lon,
                   (SELECT GROUP_CONCAT(r.label_id, char(31)) FROM lookup_rejects r WHERE r.photo_id = p.id),
                   f.path, p.rel_path, p.media_type, {CurrentRecipeSql}
            FROM photos p JOIN scene_embeddings s ON s.photo_id = p.id
            JOIN folders f ON f.id = p.folder_id
            LEFT JOIN lookup_scans l ON l.photo_id = p.id
            WHERE {SceneCandidateSql} AND s.version = $sv AND s.state = 1 AND s.embedding IS NOT NULL AND {where}
            ORDER BY p.taken_at DESC, p.id DESC
            LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$sv", sceneVersion);
        cmd.Parameters.AddWithValue("$tv", tagVersion);
        cmd.Parameters.AddWithValue("$n", limit);
        cmd.Parameters.AddWithValue("$id", photoId ?? 0);
        using var r = cmd.ExecuteReader();
        var list = new List<LookupPending>();
        while (r.Read())
        {
            GeoPoint? at = r.IsDBNull(3) || r.IsDBNull(4) ? null : new GeoPoint(r.GetDouble(3), r.GetDouble(4));
            var rejected = r.IsDBNull(5) ? new HashSet<string>() : r.GetString(5).Split('\u001f').ToHashSet(StringComparer.Ordinal);
            bool canCrop = r.GetInt32(8) == 0 && r.IsDBNull(9);
            list.Add(new LookupPending(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), SceneVectors.Decode((byte[])r[2]), at, rejected,
                Path.Combine(r.GetString(6), r.GetString(7)), canCrop));
        }
        return list;
    }

    /// <summary>
    /// 写一张照片认的结果（<paramref name="tags"/> 可以是空的：认过、没有「很像」的）。只在场景特征还是认的时候那份
    /// （配方没变）时才写；点过「不是这个」的名字不写。返回是否写了。
    /// </summary>
    public bool SaveLookupResult(long photoId, int tagVersion, string? recipeHash, bool crop, IReadOnlyList<LookupTag> tags, DateTime nowUtc)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT 1 FROM scene_embeddings WHERE photo_id = $id AND state = 1 AND recipe_hash IS $recipe;";
            check.Parameters.AddWithValue("$id", photoId);
            check.Parameters.AddWithValue("$recipe", (object?)recipeHash ?? DBNull.Value);
            if (check.ExecuteScalar() is null) return false;
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO lookup_scans(photo_id, version, recipe_hash, crop, done_at) VALUES ($id, $v, $recipe, $crop, $now)
                ON CONFLICT(photo_id) DO UPDATE SET version = excluded.version, recipe_hash = excluded.recipe_hash,
                    crop = excluded.crop, done_at = excluded.done_at;
                DELETE FROM lookup_tags WHERE photo_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", photoId);
            cmd.Parameters.AddWithValue("$v", tagVersion);
            cmd.Parameters.AddWithValue("$recipe", (object?)recipeHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$crop", crop ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", nowUtc.Ticks);
            cmd.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO lookup_tags(photo_id, label_id, score)
                SELECT $id, $label, $score WHERE NOT EXISTS (SELECT 1 FROM lookup_rejects WHERE photo_id = $id AND label_id = $label);
                """;
            ins.Parameters.AddWithValue("$id", photoId);
            var pLabel = ins.Parameters.Add("$label", SqliteType.Text);
            var pScore = ins.Parameters.Add("$score", SqliteType.Real);
            foreach (var t in tags.Take(MaxLookupTags))
            {
                pLabel.Value = t.LabelId;
                pScore.Value = (double)t.Score;
                ins.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return true;
    }

    /// <summary>一张照片最多记几个标签（第 10 节第 6 条）。</summary>
    public const int MaxLookupTags = 2;

    /// <summary>一张照片的标签（把握从高到低）。</summary>
    public IReadOnlyList<LookupTag> GetLookupTags(long photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT label_id, score FROM lookup_tags WHERE photo_id = $id ORDER BY score DESC, label_id;";
        cmd.Parameters.AddWithValue("$id", photoId);
        using var r = cmd.ExecuteReader();
        var list = new List<LookupTag>();
        while (r.Read()) list.Add(new LookupTag(r.GetString(0), (float)r.GetDouble(1)));
        return list;
    }

    /// <summary>一张照片上点过「不是这个」的名字。</summary>
    public IReadOnlySet<string> GetLookupRejects(long photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT label_id FROM lookup_rejects WHERE photo_id = $id;";
        cmd.Parameters.AddWithValue("$id", photoId);
        using var r = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    /// <summary>
    /// 「不是这个」（第 9 节）：记下来、删掉这个标签，并让这张照片重认一遍（下一个候选可能够「很像」）。
    /// </summary>
    public void RejectLookupLabel(long photoId, string labelId, DateTime nowUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO lookup_rejects(photo_id, label_id, at) VALUES ($id, $label, $now);
            DELETE FROM lookup_tags WHERE photo_id = $id AND label_id = $label;
            DELETE FROM lookup_scans WHERE photo_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", photoId);
        cmd.Parameters.AddWithValue("$label", labelId);
        cmd.Parameters.AddWithValue("$now", nowUtc.Ticks);
        cmd.ExecuteNonQuery();
    }

    /// <summary>撤销「不是这个」：删掉记录，这张照片重认一遍。</summary>
    public void UndoLookupReject(long photoId, string labelId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM lookup_rejects WHERE photo_id = $id AND label_id = $label;
            DELETE FROM lookup_scans WHERE photo_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", photoId);
        cmd.Parameters.AddWithValue("$label", labelId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>搜索（第 6 节）：带这些标签的、还在时间线上的照片，把握高的在前。</summary>
    public IReadOnlyList<long> FindPhotosByLookupLabels(IReadOnlyCollection<string> labelIds)
    {
        if (labelIds.Count == 0) return [];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        var names = labelIds.Select((_, i) => "$l" + i).ToList();
        cmd.CommandText = $"""
            SELECT t.photo_id, MAX(t.score) AS s FROM lookup_tags t JOIN photos p ON p.id = t.photo_id
            WHERE {SceneCandidateSql} AND t.label_id IN ({string.Join(", ", names)})
            GROUP BY t.photo_id ORDER BY s DESC, p.taken_at DESC;
            """;
        int k = 0;
        foreach (var id in labelIds) cmd.Parameters.AddWithValue(names[k++], id);
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    /// <summary>设置 › 诊断：这个版本认过多少张、有标签的多少张。</summary>
    public (int Scanned, int Tagged) GetLookupStats(int tagVersion)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM lookup_scans WHERE version = $v),
                   (SELECT COUNT(DISTINCT t.photo_id) FROM lookup_tags t JOIN lookup_scans l ON l.photo_id = t.photo_id WHERE l.version = $v);
            """;
        cmd.Parameters.AddWithValue("$v", tagVersion);
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1));
    }
}
