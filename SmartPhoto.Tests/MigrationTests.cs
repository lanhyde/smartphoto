using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>
/// 数据库升级：手工建一个 v3 结构的库（第 ② 步实况照片之后、视频和编辑之前的样子），
/// 用当前程序打开，检查升级到最新版本后数据完好。
/// </summary>
public sealed class MigrationTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    /// <summary>v3 的表结构（和 LibraryDatabase 里 v1–v3 的迁移语句一致）。</summary>
    private const string V3Schema = """
        CREATE TABLE folders(
            id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE,
            added_at INTEGER NOT NULL, last_scan_at INTEGER);
        CREATE TABLE photos(
            id INTEGER PRIMARY KEY,
            folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
            rel_path TEXT NOT NULL COLLATE NOCASE, file_size INTEGER NOT NULL, mtime INTEGER NOT NULL,
            taken_at INTEGER NOT NULL, taken_at_source INTEGER NOT NULL, width INTEGER, height INTEGER,
            orientation INTEGER NOT NULL DEFAULT 1, format TEXT NOT NULL, camera_make TEXT, camera_model TEXT,
            lat REAL, lon REAL, thumb_state INTEGER NOT NULL DEFAULT 0, is_deleted INTEGER NOT NULL DEFAULT 0,
            indexed_at INTEGER NOT NULL, content_id TEXT, meta_rev INTEGER NOT NULL DEFAULT 0,
            UNIQUE(folder_id, rel_path));
        CREATE INDEX ix_photos_taken ON photos(taken_at DESC) WHERE is_deleted = 0;
        CREATE INDEX ix_photos_thumb_pending ON photos(taken_at DESC, id DESC) WHERE thumb_state = 0 AND is_deleted = 0;
        CREATE TABLE live_videos(
            id INTEGER PRIMARY KEY, folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
            rel_path TEXT NOT NULL COLLATE NOCASE, stem TEXT NOT NULL COLLATE NOCASE,
            file_size INTEGER NOT NULL, mtime INTEGER NOT NULL, content_id TEXT,
            is_deleted INTEGER NOT NULL DEFAULT 0, UNIQUE(folder_id, rel_path));
        PRAGMA user_version = 3;
        """;

    private string CreateV3Database()
    {
        var path = _dir.File("old.db");
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = V3Schema + """
            INSERT INTO folders VALUES (1, 'D:\Photos', 0, NULL);
            INSERT INTO photos(id, folder_id, rel_path, file_size, mtime, taken_at, taken_at_source, width, height,
                               format, camera_make, thumb_state, indexed_at, content_id, meta_rev)
            VALUES (1, 1, '2019\IMG_0001.HEIC', 100, 1, 638000000000000000, 1, 4032, 3024, 'heic', 'Apple', 1, 0, 'CID-1', 1),
                   (2, 1, 'IMG_0002.photo.JPG', 200, 1, 637000000000000000, 1, 3000, 2000, 'jpg', NULL, 1, 0, NULL, 1),
                   (3, 1, 'noext', 300, 1, 636000000000000000, 0, NULL, NULL, 'jpg', NULL, 2, 0, NULL, 1);
            INSERT INTO live_videos VALUES (1, 1, '2019\IMG_0001.MOV', '2019\IMG_0001', 50, 1, 'CID-1', 0);
            """;
        cmd.ExecuteNonQuery();
        return path;
    }

    private static long Scalar(string db, string sql)
    {
        using var c = new SqliteConnection($"Data Source={db};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string? Text(string db, string sql)
    {
        using var c = new SqliteConnection($"Data Source={db};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    [Fact]
    public void V3_UpgradesToLatest_KeepingData()
    {
        var path = CreateV3Database();
        var db = new LibraryDatabase(path);

        Assert.Equal(21, Scalar(path, "PRAGMA user_version;"));
        // live_videos 并进了 photos（下次扫描时 MOV 作为视频重新读入），旧表删掉
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'live_videos';"));
        Assert.Equal(1, Scalar(path, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'edits';"));
        // 缩略图状态原样保留（升级不应该让 2 万张缩略图重新生成）
        Assert.Equal(1, Scalar(path, "SELECT thumb_state FROM photos WHERE id = 1;"));
        Assert.Equal(2, Scalar(path, "SELECT thumb_state FROM photos WHERE id = 3;"));
        // 新列：都是照片；stem = 去掉最后一个扩展名
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM photos WHERE media_type <> 0 OR live_hidden <> 0;"));
        Assert.Equal(@"2019\IMG_0001", Text(path, "SELECT stem FROM photos WHERE id = 1;"));
        Assert.Equal("IMG_0002.photo", Text(path, "SELECT stem FROM photos WHERE id = 2;"));
        Assert.Equal("noext", Text(path, "SELECT stem FROM photos WHERE id = 3;"));
        // v9：重复分析的列都是「还没算」，「不是重复」表是空的
        Assert.Equal(3, Scalar(path, "SELECT COUNT(*) FROM photos WHERE phash IS NULL AND phash_state = 0 AND content_fp IS NULL AND sharpness IS NULL;"));
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM dup_ignored;"));
        // v16：人物与宠物的表都在、都是空的（全部照片待识别）
        Assert.Equal(0, Scalar(path, "SELECT (SELECT COUNT(*) FROM faces) + (SELECT COUNT(*) FROM persons) + (SELECT COUNT(*) FROM face_rejections) + (SELECT COUNT(*) FROM face_scans);"));
        // v17：内容特征的表在、是空的
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM scene_embeddings;"));
        // v18：改过的地名都是空的
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM photos WHERE user_place IS NOT NULL;"));
        // v19：视频片段看过的结果的表在、是空的（全部视频待看）
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM clip_frames;"));
        // v20：回忆的 details 列在（年度回顾用），没有回忆
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM memories WHERE details <> '';"));
        // v21：视觉查询的三张表在、都是空的（全部照片待认）
        Assert.Equal(0, Scalar(path, "SELECT (SELECT COUNT(*) FROM lookup_scans) + (SELECT COUNT(*) FROM lookup_tags) + (SELECT COUNT(*) FROM lookup_rejects);"));

        var tl = TimelineIndex.Load(db);
        Assert.Equal(3, tl.Count);
        Assert.All(tl.Photos, p => Assert.Null(p.RecipeHash));
        Assert.Equal(1, tl.IndexOf(2));   // 按拍摄时间倒序
    }

    [Fact]
    public void Favorite_RoundTripsAndFilters()
    {
        var path = CreateV3Database();
        var db = new LibraryDatabase(path);
        Assert.All(TimelineIndex.Load(db).Photos, p => Assert.False(p.IsFavorite));

        db.SetFavorite(2, true);
        var tl = TimelineIndex.Load(db);
        Assert.True(tl.Photos[tl.IndexOf(2)].IsFavorite);
        Assert.Equal(1, tl.CountWhere(p => p.IsFavorite));
        var favs = tl.Filter(p => p.IsFavorite);
        Assert.Equal(1, favs.Count);
        Assert.Equal(0, favs.IndexOf(2));
        Assert.Equal(tl.GetFullPath(tl.IndexOf(2)), favs.GetFullPath(0));

        db.SetFavorite(2, false);
        Assert.Equal(0, TimelineIndex.Load(db).CountWhere(p => p.IsFavorite));
    }

    [Fact]
    public void Upgrade_IsIdempotent()
    {
        var path = CreateV3Database();
        _ = new LibraryDatabase(path);
        _ = new LibraryDatabase(path);   // 再打开一次不会重复迁移、不会报错
        Assert.Equal(21, Scalar(path, "PRAGMA user_version;"));
        Assert.Equal(3, Scalar(path, "SELECT COUNT(*) FROM photos;"));
    }

    [Fact]
    public void NewDatabase_StartsAtLatestVersion()
    {
        var path = _dir.File("new.db");
        _ = new LibraryDatabase(path);
        Assert.Equal(21, Scalar(path, "PRAGMA user_version;"));
    }

    [Fact]
    public void NewerDatabase_IsRefused()
    {
        // 用新版程序打开过的库：旧程序不能乱改
        var path = _dir.File("future.db");
        Scalar(path, "PRAGMA user_version = 99; SELECT 0;");
        var ex = Assert.Throws<InvalidOperationException>(() => new LibraryDatabase(path));
        Assert.Contains("99", ex.Message);
    }
}
