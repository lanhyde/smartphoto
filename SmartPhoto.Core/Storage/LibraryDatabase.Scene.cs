using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Scene;
using SmartPhoto.Core.Thumbnails;

namespace SmartPhoto.Core.Storage;

/// <summary>一张照片按内容分析得怎样（scene_embeddings.state）。存进数据库的值，不能改。</summary>
public enum SceneScanState { Done = 1, Failed = 2 }

/// <summary>设置 › 诊断里的统计。Photos 是要分析的照片总数（缩略图生成失败的不算）。</summary>
public sealed record SceneStats(int Photos, int Done, int Failed)
{
    public int Pending => Math.Max(0, Photos - Done - Failed);
}

public sealed partial class LibraryDatabase
{
    // 式样书 docs/design/scene-search.md 第 6、7 节、8.2 节。

    /// <summary>
    /// 要分析的照片的条件：时间线上的照片和视频（不含实况的视频、RAW+JPEG 里藏起来的 RAW、最近删除、网盘仅在线），
    /// 缩略图生成失败的不算。私密相册的照片不在 photos 里。
    /// </summary>
    private const string SceneCandidateSql =
        "p.is_deleted = 0 AND p.live_hidden = 0 AND p.trashed_at IS NULL AND p.online_only = 0 AND p.thumb_state <> 2";

    /// <summary>这张照片现在的编辑配方（没编辑过为 NULL）。</summary>
    private const string CurrentRecipeSql = "(SELECT e.recipe_hash FROM edits e WHERE e.photo_id = p.id)";

    /// <summary>
    /// 要分析的照片：还没分析过、模型版本不同、或者分析以后编辑配方变了（缩略图变了）。缩略图已经生成的才给（第 6 节）；
    /// 失败的同一版本、同一配方不再重试。新照片优先。
    /// </summary>
    public IReadOnlyList<ThumbnailKey> GetScenePending(int modelVersion, int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, f.path, p.rel_path, p.file_size, p.mtime, {CurrentRecipeSql} AS recipe
            FROM photos p JOIN folders f ON f.id = p.folder_id
            LEFT JOIN scene_embeddings s ON s.photo_id = p.id
            WHERE {SceneCandidateSql} AND p.thumb_state = 1
              AND (s.photo_id IS NULL OR s.version <> $v OR s.recipe_hash IS NOT {CurrentRecipeSql})
            ORDER BY p.taken_at DESC, p.id DESC
            LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$v", modelVersion);
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<ThumbnailKey>();
        while (r.Read())
            list.Add(new ThumbnailKey(r.GetInt64(0), Path.Combine(r.GetString(1), r.GetString(2)), r.GetInt64(3), r.GetInt64(4),
                r.IsDBNull(5) ? null : r.GetString(5)));
        return list;
    }

    /// <summary>
    /// 写一张照片的分析结果。只在照片还是分析时那个文件、编辑配方也没变时才写（分析用的是那时的缩略图）；返回是否写了。
    /// <paramref name="embedding"/> 是归一化的特征（失败时 null）。
    /// </summary>
    public bool SaveSceneEmbedding(in ThumbnailKey key, int modelVersion, SceneScanState state, float[]? embedding, DateTime nowUtc)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = $"SELECT 1 FROM photos p WHERE p.id = $id AND p.file_size = $size AND p.mtime = $mtime AND {CurrentRecipeSql} IS $recipe;";
            check.Parameters.AddWithValue("$id", key.Id);
            check.Parameters.AddWithValue("$size", key.FileSize);
            check.Parameters.AddWithValue("$mtime", key.MTimeTicks);
            check.Parameters.AddWithValue("$recipe", (object?)key.RecipeHash ?? DBNull.Value);
            if (check.ExecuteScalar() is null) return false;
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO scene_embeddings(photo_id, version, recipe_hash, state, embedding, done_at)
                VALUES ($id, $v, $recipe, $state, $emb, $now)
                ON CONFLICT(photo_id) DO UPDATE SET version = excluded.version, recipe_hash = excluded.recipe_hash,
                    state = excluded.state, embedding = excluded.embedding, done_at = excluded.done_at;
                """;
            cmd.Parameters.AddWithValue("$id", key.Id);
            cmd.Parameters.AddWithValue("$v", modelVersion);
            cmd.Parameters.AddWithValue("$recipe", (object?)key.RecipeHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$state", (int)state);
            cmd.Parameters.Add("$emb", SqliteType.Blob).Value = embedding is null ? DBNull.Value : SceneVectors.Encode(embedding);
            cmd.Parameters.AddWithValue("$now", nowUtc.Ticks);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    /// <summary>
    /// 搜索用的特征：这个模型版本分析完的、还在时间线上的照片。编辑以后还没重做的照片先用旧的特征（编辑前的样子，第 9 节）。
    /// </summary>
    public List<(long PhotoId, float[] Vector)> GetSceneEmbeddings(int modelVersion)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.photo_id, s.embedding FROM scene_embeddings s JOIN photos p ON p.id = s.photo_id
            WHERE {SceneCandidateSql} AND s.version = $v AND s.state = 1 AND s.embedding IS NOT NULL
            ORDER BY s.photo_id;
            """;
        cmd.Parameters.AddWithValue("$v", modelVersion);
        using var r = cmd.ExecuteReader();
        var list = new List<(long, float[])>();
        while (r.Read()) list.Add((r.GetInt64(0), SceneVectors.Decode((byte[])r[1])));
        return list;
    }

    public SceneStats GetSceneStats(int modelVersion)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*),
                   IFNULL(SUM(s.state = 1 AND s.version = $v AND s.recipe_hash IS {CurrentRecipeSql}), 0),
                   IFNULL(SUM(s.state = 2 AND s.version = $v AND s.recipe_hash IS {CurrentRecipeSql}), 0)
            FROM photos p LEFT JOIN scene_embeddings s ON s.photo_id = p.id WHERE {SceneCandidateSql};
            """;
        cmd.Parameters.AddWithValue("$v", modelVersion);
        using var r = cmd.ExecuteReader();
        r.Read();
        return new SceneStats(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
    }

    /// <summary>
    /// 关掉「按照片内容搜索」：删掉全部特征（第 7 节），视觉查询的标签跟着删（docs/design/visual-lookup.md 第 6 节）。
    /// 连接开着 secure_delete；之后再 <see cref="ScrubFreeSpace"/>。
    /// </summary>
    public void DeleteAllSceneData()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM scene_embeddings; DELETE FROM lookup_scans; DELETE FROM lookup_tags; DELETE FROM lookup_rejects;";
        cmd.ExecuteNonQuery();
    }
}
