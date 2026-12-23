using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;

namespace SmartPhoto.Core.Storage;

/// <summary>
/// 存在数据库里的一个回忆（docs/design/memories.md 第 6 节）。<see cref="PhotoIds"/> 是精选后的照片（放映顺序）；
/// <see cref="Mood"/> / <see cref="Track"/> 是生效的；<see cref="UserMood"/> 是用户在放映里换的，<see cref="Hidden"/> 是「不再推荐」。
/// </summary>
public sealed record StoredMemory(
    string Id,
    MemoryKind Kind,
    DateTime Start,
    DateTime End,
    string Title,
    string? Place,
    long? CoverId,
    IReadOnlyList<long> PhotoIds,
    int Candidates,
    MusicMood Mood,
    string? Track,
    string InputHash,
    DateTime ComputedAtUtc,
    MusicMood? UserMood = null,
    bool Hidden = false)
{
    /// <summary>精选前的全部候选（按时间）。「看全部照片」用；升级前算的为空，下次计算时填上。</summary>
    public IReadOnlyList<long> CandidateIds { get; init; } = [];

    /// <summary>年度回顾放映要的（<see cref="YearDetails"/> 的 JSON）；别的回忆为空。</summary>
    public string Details { get; init; } = "";
}

/// <summary>回忆 / 精选要读写的东西（docs/design/memories.md）。</summary>
public sealed partial class LibraryDatabase
{
    /// <summary>
    /// 文字识别的结果折算成「像不像拍文件」的两个数：认出的字数（不算空白和标点）、文字框占画面的比例（0–1，框的面积加起来，最多 1）。
    /// 没识别过、没认出字的照片不在结果里（当 0）。用大图里显示的那一份（一种语言），不会把两种语言的字数加在一起。
    /// </summary>
    public Dictionary<long, (int Chars, double Area)> GetOcrTextStats()
    {
        var result = new Dictionary<long, (int, double)>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT photo_id, lines FROM ocr WHERE state = 1 AND lines IS NOT NULL;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var lines = Ocr.OcrLinesJson.Parse(r.GetString(1));
            if (lines.Count == 0) continue;
            int chars = lines.Sum(l => l.Text.Count(char.IsLetterOrDigit));
            double area = Math.Min(1, lines.Sum(l => Math.Clamp((double)l.Width, 0, 1) * Math.Clamp((double)l.Height, 0, 1)));
            result[r.GetInt64(0)] = (chars, area);
        }
        return result;
    }

    /// <summary>
    /// 找回忆要的、重复项候选里没有的：位置（生效的：用户设的、按时间补上的、文件里的，都已经写在 lat/lon 里；删了位置的为空）、
    /// 是不是实况。只含图库里看得到的照片。
    /// </summary>
    /// <remarks>UserPlace：手动改过的地名（docs/design/place-override.md），回忆标题优先用它。</remarks>
    public Dictionary<long, (double? Lat, double? Lon, bool IsLive, string? UserPlace)> GetMemoryPhotoInfo()
    {
        var result = new Dictionary<long, (double?, double?, bool, string?)>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, lat, lon, {IsLiveSql}, user_place
            FROM photos
            WHERE is_deleted = 0 AND trashed_at IS NULL AND live_hidden = 0;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result[r.GetInt64(0)] = (r.IsDBNull(1) ? null : r.GetDouble(1), r.IsDBNull(2) ? null : r.GetDouble(2), r.GetInt64(3) != 0,
                r.IsDBNull(4) ? null : r.GetString(4));
        return result;
    }

    /// <summary>剪过头尾的视频 → 剪头尾（docs/design/video-edit.md 第 8 节：回忆只在剪后那一段里挑片段）。</summary>
    public Dictionary<long, Editing.VideoSettings> GetVideoTrims()
    {
        var result = new Dictionary<long, Editing.VideoSettings>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, json_extract(e.recipe_json, '$.video.trimStartMs'), json_extract(e.recipe_json, '$.video.trimEndMs')
            FROM photos p JOIN edits e ON e.photo_id = p.id
            WHERE p.media_type = {(int)MediaType.Video} AND p.is_deleted = 0
              AND (json_extract(e.recipe_json, '$.video.trimStartMs') IS NOT NULL OR json_extract(e.recipe_json, '$.video.trimEndMs') IS NOT NULL);
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result[r.GetInt64(0)] = new Editing.VideoSettings
            {
                TrimStartMs = r.IsDBNull(1) ? null : r.GetInt32(1),
                TrimEndMs = r.IsDBNull(2) ? null : r.GetInt32(2),
            };
        return result;
    }

    /// <summary>
    /// 回忆里放视频片段要的（docs/design/memory-clips.md 第 8 节）：图库里看得到的视频（不含实况照片的那半个视频）→ 时长（秒）。
    /// 没有时长的不在结果里。
    /// </summary>
    public Dictionary<long, double> GetVideoDurations()
    {
        var result = new Dictionary<long, double>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, duration_ms
            FROM photos
            WHERE media_type = {(int)MediaType.Video} AND duration_ms > 0
              AND is_deleted = 0 AND trashed_at IS NULL AND live_hidden = 0;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetInt64(0)] = r.GetInt64(1) / 1000.0;
        return result;
    }

    /// <summary>
    /// 人物回忆的输入（docs/design/person-memories.md 第 6 节）：起了名字、没藏起来的人物 / 宠物组，和他们出现的照片 →
    /// 脸框宽度占画面宽度的比例（一张里有两个框时取大的）。照片看不看得到（删了、在最近删除里）由调用的一方按图库过滤。
    /// </summary>
    public IReadOnlyList<PersonMemorySubject> GetPersonMemorySubjects()
    {
        var subjects = new Dictionary<long, (Faces.FaceKind Kind, string Name, Dictionary<long, double> Shares)>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.kind, p.name, f.photo_id, MAX(f.w)
            FROM persons p JOIN faces f ON f.person_id = p.id
            WHERE p.name IS NOT NULL AND TRIM(p.name) <> '' AND p.hidden = 0
            GROUP BY p.id, f.photo_id;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long id = r.GetInt64(0);
            if (!subjects.TryGetValue(id, out var s))
                subjects[id] = s = ((Faces.FaceKind)r.GetInt32(1), r.GetString(2), []);
            s.Shares[r.GetInt64(3)] = Math.Clamp(r.GetDouble(4), 0, 1);
        }
        return subjects.OrderBy(kv => kv.Key).Select(kv => new PersonMemorySubject(kv.Key, kv.Value.Kind, kv.Value.Name, kv.Value.Shares)).ToList();
    }

    // ---------------- 回忆 ----------------

    public IReadOnlyList<StoredMemory> GetMemories()
    {
        var list = new List<StoredMemory>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, start_ticks, end_ticks, title, place, cover_id, photo_ids, candidates, mood, track,
                   input_hash, computed_at, user_mood, hidden, candidate_ids, details
            FROM memories ORDER BY start_ticks DESC, id;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new StoredMemory(
                r.GetString(0), (MemoryKind)r.GetInt32(1), new DateTime(r.GetInt64(2)), new DateTime(r.GetInt64(3)),
                r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6),
                ParseIds(r.GetString(7)), r.GetInt32(8), (MusicMood)r.GetInt32(9), r.IsDBNull(10) ? null : r.GetString(10),
                r.GetString(11), new DateTime(r.GetInt64(12), DateTimeKind.Utc),
                r.IsDBNull(13) ? null : (MusicMood)r.GetInt32(13), r.GetInt64(14) != 0) { CandidateIds = ParseIds(r.GetString(15)), Details = r.GetString(16) });
        }
        return list;
    }

    /// <summary>
    /// 换成新算的这一批：不在里面的回忆删掉（照片不够了、图库变了）；在里面的更新算出来的那些列，
    /// 用户的「不再推荐」和换过的情绪保留（<see cref="StoredMemory.UserMood"/>、<see cref="StoredMemory.Hidden"/> 这里不写）。
    /// </summary>
    public void ReplaceMemories(IReadOnlyCollection<StoredMemory> memories)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        var keep = memories.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var existing = new List<string>();
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT id FROM memories;";
            using var r = sel.ExecuteReader();
            while (r.Read()) existing.Add(r.GetString(0));
        }
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM memories WHERE id = $id;";
            var p = del.Parameters.Add("$id", SqliteType.Text);
            foreach (var id in existing.Where(id => !keep.Contains(id)))
            {
                p.Value = id;
                del.ExecuteNonQuery();
            }
        }
        using (var up = conn.CreateCommand())
        {
            up.Transaction = tx;
            up.CommandText = """
                INSERT INTO memories(id, kind, start_ticks, end_ticks, title, place, cover_id, photo_ids, candidates, mood, track, input_hash, computed_at, candidate_ids, details)
                VALUES ($id, $kind, $start, $end, $title, $place, $cover, $photos, $cand, $mood, $track, $hash, $at, $candIds, $details)
                ON CONFLICT(id) DO UPDATE SET
                    kind = excluded.kind, start_ticks = excluded.start_ticks, end_ticks = excluded.end_ticks, title = excluded.title,
                    place = excluded.place, cover_id = excluded.cover_id, photo_ids = excluded.photo_ids, candidates = excluded.candidates,
                    mood = excluded.mood, track = excluded.track, input_hash = excluded.input_hash, computed_at = excluded.computed_at,
                    candidate_ids = excluded.candidate_ids, details = excluded.details;
                """;
            var pId = up.Parameters.Add("$id", SqliteType.Text);
            var pKind = up.Parameters.Add("$kind", SqliteType.Integer);
            var pStart = up.Parameters.Add("$start", SqliteType.Integer);
            var pEnd = up.Parameters.Add("$end", SqliteType.Integer);
            var pTitle = up.Parameters.Add("$title", SqliteType.Text);
            var pPlace = up.Parameters.Add("$place", SqliteType.Text);
            var pCover = up.Parameters.Add("$cover", SqliteType.Integer);
            var pPhotos = up.Parameters.Add("$photos", SqliteType.Text);
            var pCand = up.Parameters.Add("$cand", SqliteType.Integer);
            var pMood = up.Parameters.Add("$mood", SqliteType.Integer);
            var pTrack = up.Parameters.Add("$track", SqliteType.Text);
            var pHash = up.Parameters.Add("$hash", SqliteType.Text);
            var pAt = up.Parameters.Add("$at", SqliteType.Integer);
            var pCandIds = up.Parameters.Add("$candIds", SqliteType.Text);
            var pDetails = up.Parameters.Add("$details", SqliteType.Text);
            foreach (var m in memories)
            {
                pId.Value = m.Id;
                pKind.Value = (int)m.Kind;
                pStart.Value = m.Start.Ticks;
                pEnd.Value = m.End.Ticks;
                pTitle.Value = m.Title;
                pPlace.Value = (object?)m.Place ?? DBNull.Value;
                pCover.Value = (object?)m.CoverId ?? DBNull.Value;
                pPhotos.Value = string.Join(',', m.PhotoIds);
                pCand.Value = m.Candidates;
                pMood.Value = (int)m.Mood;
                pTrack.Value = (object?)m.Track ?? DBNull.Value;
                pHash.Value = m.InputHash;
                pAt.Value = m.ComputedAtUtc.Ticks;
                pCandIds.Value = string.Join(',', m.CandidateIds);
                pDetails.Value = m.Details;
                up.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    /// <summary>「不再推荐」（false = 恢复）。</summary>
    public void SetMemoryHidden(string id, bool hidden) =>
        Exec("UPDATE memories SET hidden = $v WHERE id = $id;", ("$id", id), ("$v", hidden ? 1 : 0));

    /// <summary>放映里换了情绪（null = 回到默认）。下次计算时按它挑曲子。</summary>
    public void SetMemoryUserMood(string id, MusicMood? mood) =>
        Exec("UPDATE memories SET user_mood = $v WHERE id = $id;", ("$id", id), ("$v", mood is { } m ? (int)m : DBNull.Value));

    /// <summary>放映里「不要这张」：以后这个回忆不再挑它。</summary>
    public void AddMemoryRemovedPhoto(string memoryId, long photoId) =>
        Exec("INSERT OR IGNORE INTO memory_removed(memory_id, photo_id) VALUES ($id, $p);", ("$id", memoryId), ("$p", photoId));

    /// <summary>每个回忆里用户去掉的照片。</summary>
    public Dictionary<string, HashSet<long>> GetMemoryRemovedPhotos()
    {
        var map = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT memory_id, photo_id FROM memory_removed;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = r.GetString(0);
            if (!map.TryGetValue(id, out var set)) map[id] = set = [];
            set.Add(r.GetInt64(1));
        }
        return map;
    }

    private void Exec(string sql, params (string Name, object Value)[] args)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private static IReadOnlyList<long> ParseIds(string s) =>
        s.Length == 0 ? [] : s.Split(',').Select(long.Parse).ToList();
}
