using Microsoft.Data.Sqlite;

namespace SmartPhoto.Core.Storage;

/// <summary>一段视频看过的结果（docs/design/clip-quality.md 第 5 节）。<paramref name="Seconds"/>：每秒一个 <see cref="Memories.ClipSecond"/>；看不了（读不出来）时为 null。</summary>
public sealed record ClipFramesRow(long PhotoId, int Version, bool WithModel, byte[]? Seconds);

public sealed partial class LibraryDatabase
{
    /// <summary>全部看过的视频（任何版本；调用方按 <see cref="Memories.ClipQuality.Version"/> 和有没有用模型判断要不要重看）。</summary>
    public Dictionary<long, ClipFramesRow> GetClipFrames()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT photo_id, version, with_model, seconds FROM clip_frames;";
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<long, ClipFramesRow>();
        while (r.Read())
            map[r.GetInt64(0)] = new ClipFramesRow(r.GetInt64(0), r.GetInt32(1), r.GetInt64(2) != 0,
                r.IsDBNull(3) ? null : (byte[])r["seconds"]);
        return map;
    }

    /// <summary>
    /// 写一段视频看过的结果。只在视频还是看的时候那个文件时才写（大小、修改时间一样）；返回是否写了。
    /// <paramref name="seconds"/> 为 null = 看不了（读不出来），不当片段。
    /// </summary>
    public bool SaveClipFrames(long photoId, long fileSize, long mtimeTicks, int version, bool withModel, byte[]? seconds, DateTime nowUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO clip_frames(photo_id, version, with_model, seconds, done_at)
            SELECT id, $v, $m, $s, $now FROM photos WHERE id = $id AND file_size = $size AND mtime = $mtime
            ON CONFLICT(photo_id) DO UPDATE SET version = excluded.version, with_model = excluded.with_model,
                seconds = excluded.seconds, done_at = excluded.done_at;
            """;
        cmd.Parameters.AddWithValue("$id", photoId);
        cmd.Parameters.AddWithValue("$size", fileSize);
        cmd.Parameters.AddWithValue("$mtime", mtimeTicks);
        cmd.Parameters.AddWithValue("$v", version);
        cmd.Parameters.AddWithValue("$m", withModel ? 1 : 0);
        cmd.Parameters.Add("$s", SqliteType.Blob).Value = (object?)seconds ?? DBNull.Value;
        cmd.Parameters.AddWithValue("$now", nowUtc.Ticks);
        return cmd.ExecuteNonQuery() > 0;
    }
}
