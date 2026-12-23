using Microsoft.Data.Sqlite;

namespace SmartPhoto.Core.Storage;

/// <summary>
/// SQLite 索引库。每次操作都开一个新连接（连接池会复用），所以可以被多个线程调用；
/// 但写操作应该集中在一个线程上（扫描器的写线程），避免锁竞争。
/// </summary>
public sealed partial class LibraryDatabase
{
    private const int SchemaVersion = 21;

    /// <summary>实况照片的视频一般 3 秒左右。只靠同名配对时（没有 ContentIdentifier），超过这个长度的 MOV 当普通视频。</summary>
    public const int LiveVideoMaxDurationMs = 6000;
    private readonly string _connectionString;

    public string DatabasePath { get; }

    public LibraryDatabase(string databasePath)
    {
        DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();

        Migrate();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        // foreign_keys、synchronous、secure_delete 是连接级设置，每次打开都要设。
        // secure_delete：删掉、改掉的内容用 0 覆盖，移进私密相册的照片的路径、位置、文字不会留在数据库文件的空闲空间里
        // （docs/design/private-album.md 3.1）
        cmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL; PRAGMA secure_delete = ON;";
        cmd.ExecuteNonQuery();
        return conn;
    }

    private void Migrate()
    {
        using var conn = Open();
        using (var wal = conn.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            wal.ExecuteNonQuery();
        }

        long version;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA user_version;";
            version = (long)cmd.ExecuteScalar()!;
        }

        if (version > SchemaVersion)
            throw new InvalidOperationException(L($"数据库版本 {version} 高于程序支持的版本 {SchemaVersion}，请升级程序。"));

        if (version < 1)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE folders(
                    id            INTEGER PRIMARY KEY,
                    path          TEXT    NOT NULL UNIQUE COLLATE NOCASE,
                    added_at      INTEGER NOT NULL,   -- UTC ticks
                    last_scan_at  INTEGER             -- UTC ticks
                );

                CREATE TABLE photos(
                    id               INTEGER PRIMARY KEY,
                    folder_id        INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
                    rel_path         TEXT    NOT NULL COLLATE NOCASE,
                    file_size        INTEGER NOT NULL,
                    mtime            INTEGER NOT NULL,  -- 文件修改时间，UTC ticks
                    taken_at         INTEGER NOT NULL,  -- 拍摄墙上时间 ticks（无时区）
                    taken_at_source  INTEGER NOT NULL,
                    width            INTEGER,
                    height           INTEGER,
                    orientation      INTEGER NOT NULL DEFAULT 1,
                    format           TEXT    NOT NULL,
                    camera_make      TEXT,
                    camera_model     TEXT,
                    lat              REAL,
                    lon              REAL,
                    thumb_state      INTEGER NOT NULL DEFAULT 0,  -- 0 待生成，第 2 步用
                    is_deleted       INTEGER NOT NULL DEFAULT 0,
                    indexed_at       INTEGER NOT NULL,  -- UTC ticks
                    UNIQUE(folder_id, rel_path)
                );

                CREATE INDEX ix_photos_taken ON photos(taken_at DESC) WHERE is_deleted = 0;

                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 2)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 后台补缩略图时按"新照片优先"分页取待生成的
            cmd.CommandText = """
                CREATE INDEX ix_photos_thumb_pending ON photos(taken_at DESC, id DESC)
                    WHERE thumb_state = 0 AND is_deleted = 0;
                PRAGMA user_version = 2;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 3)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 实况照片：照片记下 ContentIdentifier；MOV 单独一张表，按 ContentIdentifier 或同目录同名配对。
            // meta_rev = 读元数据时的读取逻辑版本。以前入库的苹果设备照片标成 0，下次扫描重读一遍拿到 ContentIdentifier；
            // 其它照片没有这个字段，直接标成当前版本，不用重读。
            cmd.CommandText = """
                ALTER TABLE photos ADD COLUMN content_id TEXT;
                ALTER TABLE photos ADD COLUMN meta_rev INTEGER NOT NULL DEFAULT 0;
                UPDATE photos SET meta_rev = 1 WHERE camera_make IS NULL OR camera_make <> 'Apple';

                CREATE TABLE live_videos(
                    id          INTEGER PRIMARY KEY,
                    folder_id   INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
                    rel_path    TEXT    NOT NULL COLLATE NOCASE,
                    stem        TEXT    NOT NULL COLLATE NOCASE,   -- 去掉扩展名的相对路径，同名配对用
                    file_size   INTEGER NOT NULL,
                    mtime       INTEGER NOT NULL,
                    content_id  TEXT,
                    is_deleted  INTEGER NOT NULL DEFAULT 0,
                    UNIQUE(folder_id, rel_path)
                );
                CREATE INDEX ix_live_videos_stem ON live_videos(folder_id, stem) WHERE is_deleted = 0;
                CREATE INDEX ix_live_videos_cid ON live_videos(content_id) WHERE content_id IS NOT NULL AND is_deleted = 0;

                PRAGMA user_version = 3;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 4)
        {
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                // 视频和照片放在同一张表里（时间线、缩略图、查看器都按一种"媒体"处理）：
                //   media_type   0 照片 / 1 视频
                //   duration_ms  视频时长
                //   stem         去掉扩展名的相对路径，实况照片同名配对用
                //   live_hidden  这个 MOV 是某张实况照片的视频部分：不进时间线，只在查看器里随照片播放
                // 原来单独的 live_videos 表删掉：里面的 MOV 下次扫描时会作为视频重新读进 photos（只读 moov，很快）。
                cmd.CommandText = """
                    ALTER TABLE photos ADD COLUMN media_type INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE photos ADD COLUMN duration_ms INTEGER;
                    ALTER TABLE photos ADD COLUMN stem TEXT COLLATE NOCASE;
                    ALTER TABLE photos ADD COLUMN live_hidden INTEGER NOT NULL DEFAULT 0;
                    DROP TABLE IF EXISTS live_videos;
                    """;
                cmd.ExecuteNonQuery();
            }

            // stem 在 SQL 里不好算（要找最后一个点），在这里补
            var stems = new List<(long Id, string Stem)>();
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT id, rel_path FROM photos;";
                using var r = sel.ExecuteReader();
                while (r.Read()) stems.Add((r.GetInt64(0), StemOf(r.GetString(1))));
            }
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE photos SET stem = $s WHERE id = $id;";
                var pS = upd.Parameters.Add("$s", SqliteType.Text);
                var pId = upd.Parameters.Add("$id", SqliteType.Integer);
                upd.Prepare();
                foreach (var (id, stem) in stems)
                {
                    pS.Value = stem;
                    pId.Value = id;
                    upd.ExecuteNonQuery();
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    CREATE INDEX ix_photos_stem ON photos(folder_id, stem) WHERE is_deleted = 0;
                    CREATE INDEX ix_photos_cid ON photos(content_id) WHERE content_id IS NOT NULL AND is_deleted = 0;
                    PRAGMA user_version = 4;
                    """;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        if (version < 5)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 非破坏性编辑：每张照片最多一份配方。原图不动；删掉这一行就是"复原"。
            //   version      配方 JSON 里的版本号（也冗余一列，方便查有没有比程序新的配方）
            //   recipe_hash  配方的哈希，参与缩略图缓存文件名
            cmd.CommandText = """
                CREATE TABLE edits(
                    photo_id     INTEGER PRIMARY KEY REFERENCES photos(id) ON DELETE CASCADE,
                    version      INTEGER NOT NULL,
                    recipe_json  TEXT    NOT NULL,
                    recipe_hash  TEXT    NOT NULL,
                    updated_at   INTEGER NOT NULL   -- UTC ticks
                );
                PRAGMA user_version = 5;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 6)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 收藏（侧边栏「收藏」智能相簿、格子左下角的心形）。重新扫描走 UPSERT，不会清掉它。
            cmd.CommandText = """
                ALTER TABLE photos ADD COLUMN is_favorite INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 6;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 7)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 最近删除：trashed_at 不为空 = 在应用自己的回收站里（文件原地不动，时间线上不显示），
            //   30 天后文件移到 Windows 回收站、删掉这一行。重新扫描走 UPSERT，不会清掉它。
            // 用户相簿：相簿 + 相簿里的照片（多对多）。照片行被删（移除文件夹、回收站到期）时自动移出相簿。
            cmd.CommandText = """
                ALTER TABLE photos ADD COLUMN trashed_at INTEGER;   -- UTC ticks
                CREATE INDEX ix_photos_trashed ON photos(trashed_at) WHERE trashed_at IS NOT NULL;

                CREATE TABLE albums(
                    id          INTEGER PRIMARY KEY,
                    name        TEXT    NOT NULL,
                    created_at  INTEGER NOT NULL   -- UTC ticks
                );
                CREATE TABLE album_photos(
                    album_id  INTEGER NOT NULL REFERENCES albums(id) ON DELETE CASCADE,
                    photo_id  INTEGER NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
                    added_at  INTEGER NOT NULL,   -- UTC ticks
                    PRIMARY KEY(album_id, photo_id)
                ) WITHOUT ROWID;
                CREATE INDEX ix_album_photos_photo ON album_photos(photo_id);

                PRAGMA user_version = 7;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 8)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 从手机导入的记录（式样书 docs/design/phone-import.md 第 4 节）。
            // 和 photos 没有外键：照片以后被删、被移走，记录还在，避免同一张照片被重复导入。
            //   device_date  设备给的日期（墙上时间 ticks），去重规则 2 用
            cmd.CommandText = """
                CREATE TABLE import_history(
                    id           INTEGER PRIMARY KEY,
                    device_id    TEXT    NOT NULL,
                    device_name  TEXT    NOT NULL,
                    item_key     TEXT    NOT NULL,
                    file_name    TEXT    NOT NULL COLLATE NOCASE,
                    file_size    INTEGER NOT NULL,
                    device_date  INTEGER,
                    dest_path    TEXT    NOT NULL,
                    imported_at  INTEGER NOT NULL   -- UTC ticks
                );
                CREATE UNIQUE INDEX ix_import_device_item ON import_history(device_id, item_key);
                CREATE INDEX ix_import_name_size ON import_history(file_name, file_size);
                PRAGMA user_version = 8;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 9)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 重复和相似照片清理（式样书 docs/design/duplicates.md 第 6 节）。分组结果不存，每次重算。
            //   phash        64 位粗 pHash（按 long 存），从缓存里的缩略图算
            //   phash_fine   256 位细 pHash（32 字节），确认「不同版本」用
            //   phash_state  0 没算，1 有效，2 不可比较，3 失败（见 PhashState）
            //   content_fp   快速指纹（头 / 中 / 尾各 64 KB 的 SHA-256），只给大小和别的照片相同的算
            //   sharpness    拉普拉斯方差，只给「相似」组里的算
            //   dup_ignored  「不是重复」：成对记照片 id（小的在前）；照片行删掉时一起删
            cmd.CommandText = """
                ALTER TABLE photos ADD COLUMN phash INTEGER;
                ALTER TABLE photos ADD COLUMN phash_fine BLOB;
                ALTER TABLE photos ADD COLUMN phash_state INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE photos ADD COLUMN content_fp BLOB;
                ALTER TABLE photos ADD COLUMN sharpness REAL;

                CREATE INDEX ix_photos_phash_pending ON photos(taken_at DESC, id DESC)
                    WHERE phash_state = 0 AND thumb_state = 1 AND is_deleted = 0;
                CREATE INDEX ix_photos_size ON photos(file_size) WHERE is_deleted = 0;

                CREATE TABLE dup_ignored(
                    photo_a INTEGER NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
                    photo_b INTEGER NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
                    PRIMARY KEY(photo_a, photo_b)
                ) WITHOUT ROWID;
                CREATE INDEX ix_dup_ignored_b ON dup_ignored(photo_b);

                PRAGMA user_version = 9;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 10)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 文字识别（式样书 docs/design/ocr.md 第 4 节）。没有记录 = 还没识别；文件变了时删掉这一行。
            //   langs    用了哪几种语言（"zh-Hans-CN,ja"），改了识别语言就重新识别
            //   text     整理后的文字，各语言一段（搜索用）；没认出文字为空串
            //   display  大图里显示哪种语言那份；lines 是那一份的行（JSON：文字 + 相对外框）
            //   ocr_fts  trigram 全文索引（3 个字以上按子串查），由触发器跟着 ocr 走
            cmd.CommandText = """
                CREATE TABLE ocr(
                    photo_id  INTEGER PRIMARY KEY REFERENCES photos(id) ON DELETE CASCADE,
                    langs     TEXT    NOT NULL,
                    text      TEXT    NOT NULL,
                    display   TEXT,
                    lines     TEXT,
                    state     INTEGER NOT NULL,   -- 1 完成，2 失败
                    done_at   INTEGER NOT NULL    -- UTC ticks
                );
                CREATE VIRTUAL TABLE ocr_fts USING fts5(text, content='ocr', content_rowid='photo_id', tokenize='trigram');
                CREATE TRIGGER ocr_ai AFTER INSERT ON ocr BEGIN
                    INSERT INTO ocr_fts(rowid, text) VALUES (new.photo_id, new.text);
                END;
                CREATE TRIGGER ocr_ad AFTER DELETE ON ocr BEGIN
                    INSERT INTO ocr_fts(ocr_fts, rowid, text) VALUES ('delete', old.photo_id, old.text);
                END;
                CREATE TRIGGER ocr_au AFTER UPDATE ON ocr BEGIN
                    INSERT INTO ocr_fts(ocr_fts, rowid, text) VALUES ('delete', old.photo_id, old.text);
                    INSERT INTO ocr_fts(rowid, text) VALUES (new.photo_id, new.text);
                END;

                PRAGMA user_version = 10;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 11)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 修改拍摄日期和位置（docs/design/date-location.md 3.1）：用户改的值单独记着，taken_at / lat / lon 永远是生效的值。
            //   user_taken_at   改过的拍摄时间；NULL = 没改
            //   user_loc_state  0 没改，1 改成了 user_lat/user_lon，2 删除了位置，3 按时间补上的（也在 user_lat/user_lon）
            // 读元数据的逻辑升到 2（文件名里的日期）：只有「用的是文件修改时间」的要重读，其它直接标成 2。
            cmd.CommandText = """
                ALTER TABLE photos ADD COLUMN user_taken_at INTEGER;
                ALTER TABLE photos ADD COLUMN user_lat REAL;
                ALTER TABLE photos ADD COLUMN user_lon REAL;
                ALTER TABLE photos ADD COLUMN user_loc_state INTEGER NOT NULL DEFAULT 0;
                CREATE TABLE loc_suggest_skipped(
                    photo_id INTEGER PRIMARY KEY REFERENCES photos(id) ON DELETE CASCADE
                );
                UPDATE photos SET meta_rev = 2 WHERE taken_at_source <> 0 AND meta_rev >= 1;
                PRAGMA user_version = 11;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 12)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 照片旁边的 sidecar（docs/design/sidecar.md 第 5 节）：
            //   sidecar_dirty  1 = 要写（或删）sidecar
            //   sidecar_mtime  最后一次自己写出 / 读进的 sidecar 的修改时间（UTC ticks）；扫描时用来认出"是自己写的"
            //   user_data_at   用户数据（收藏、改过的日期位置、配方）最后一次改的时间（UTC ticks），和 sidecar 的 updatedAt 比新旧
            // 用触发器标「待写」：改收藏、日期、位置、配方的地方（包括合并重复、撤销）都不用自己管。
            cmd.CommandText = $"""
                ALTER TABLE photos ADD COLUMN sidecar_dirty INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE photos ADD COLUMN sidecar_mtime INTEGER;
                ALTER TABLE photos ADD COLUMN user_data_at INTEGER;
                CREATE INDEX ix_photos_sidecar_dirty ON photos(id) WHERE sidecar_dirty = 1;
                CREATE TRIGGER tr_photos_user_data AFTER UPDATE OF is_favorite, user_taken_at, user_lat, user_lon, user_loc_state ON photos
                WHEN OLD.is_favorite IS NOT NEW.is_favorite OR OLD.user_taken_at IS NOT NEW.user_taken_at
                  OR OLD.user_lat IS NOT NEW.user_lat OR OLD.user_lon IS NOT NEW.user_lon OR OLD.user_loc_state IS NOT NEW.user_loc_state
                BEGIN
                    UPDATE photos SET sidecar_dirty = 1, user_data_at = {NowTicksSql} WHERE id = NEW.id;
                END;
                CREATE TRIGGER tr_edits_insert AFTER INSERT ON edits BEGIN
                    UPDATE photos SET sidecar_dirty = 1, user_data_at = {NowTicksSql} WHERE id = NEW.photo_id;
                END;
                CREATE TRIGGER tr_edits_update AFTER UPDATE ON edits WHEN OLD.recipe_hash IS NOT NEW.recipe_hash BEGIN
                    UPDATE photos SET sidecar_dirty = 1, user_data_at = {NowTicksSql} WHERE id = NEW.photo_id;
                END;
                CREATE TRIGGER tr_edits_delete AFTER DELETE ON edits BEGIN
                    UPDATE photos SET sidecar_dirty = 1, user_data_at = {NowTicksSql} WHERE id = OLD.photo_id;
                END;
                UPDATE photos SET sidecar_dirty = 1, user_data_at = {NowTicksSql}
                WHERE is_favorite = 1 OR user_taken_at IS NOT NULL OR user_loc_state <> 0 OR id IN (SELECT photo_id FROM edits);
                PRAGMA user_version = 12;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 13)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 网盘「仅在线」的文件（docs/design/folder-watch.md）：入库但不读内容（读了就会整个下载下来）。
            // 后台任务（缩略图、重复分析、文字识别）都跳过它们；变成本地文件后扫描时补读。
            cmd.CommandText = """
                ALTER TABLE photos ADD COLUMN online_only INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 13;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 14)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 回忆 / 精选（docs/design/memories.md 第 6 节）：后台算好的回忆，下次打开直接用。
            //   id          类 + 日期（「trip:2019-04-05..2019-04-07」），重新计算不变
            //   photo_ids   精选的照片，按放映顺序，逗号分隔
            //   mood/track  生效的情绪和曲子；user_mood 是用户在放映里换过的（NULL = 没换）
            //   hidden      「不再推荐」；input_hash 候选和状态没变就不重算
            // memory_removed：放映里「不要这张」。照片被删（或移进私密相册）时跟着删。
            cmd.CommandText = """
                CREATE TABLE memories(
                    id           TEXT    PRIMARY KEY,
                    kind         INTEGER NOT NULL,
                    start_ticks  INTEGER NOT NULL,
                    end_ticks    INTEGER NOT NULL,
                    title        TEXT    NOT NULL,
                    place        TEXT,
                    cover_id     INTEGER,
                    photo_ids    TEXT    NOT NULL,
                    candidates   INTEGER NOT NULL,
                    mood         INTEGER NOT NULL,
                    track        TEXT,
                    user_mood    INTEGER,
                    hidden       INTEGER NOT NULL DEFAULT 0,
                    input_hash   TEXT    NOT NULL,
                    computed_at  INTEGER NOT NULL
                ) WITHOUT ROWID;
                CREATE TABLE memory_removed(
                    memory_id TEXT    NOT NULL,
                    photo_id  INTEGER NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
                    PRIMARY KEY(memory_id, photo_id)
                ) WITHOUT ROWID;
                CREATE INDEX ix_memory_removed_photo ON memory_removed(photo_id);
                PRAGMA user_version = 14;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 15)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 回忆的全部候选（精选前，按时间，逗号分隔）：「看全部照片」用。重新计算时填上
            cmd.CommandText = """
                ALTER TABLE memories ADD COLUMN candidate_ids TEXT NOT NULL DEFAULT '';
                PRAGMA user_version = 15;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 16)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 人物与宠物（docs/design/people-pets.md 8.2 节）。人脸特征是生物识别数据：只在这个数据库里，
            // 不写进照片文件、sidecar，导出不带；照片删掉、移进私密相册时跟着删（ON DELETE CASCADE + secure_delete）。
            //   face_scans   一张照片识别过没有：version 是模型清单的版本（换了模型要重做），state 1 完成、2 失败。
            //                没有记录 = 还没识别；文件变了时删掉这一行和这张照片的脸（和 ocr 一样）
            //   faces        认出的一张脸 / 一只猫狗：kind 0 人、1 猫、2 狗；x/y/w/h 和 landmarks（10 个 float32，只有人有）
            //                是相对转正后整张图的坐标；embedding 人是 128 × float32，猫狗是 384 × float16，都是单位长度；
            //                groupable 能不能拿来分组；person_id 归到哪个人 / 宠物，assigned_by 0 自动、1 用户确认
            //   persons      一个人 / 一只宠物：name 没起名字为 NULL；hidden「藏起来」
            //   face_rejections「这不是 ××」：以后自动归组也不会再把这张脸放进这个人
            // faces、persons 的 id 用 AUTOINCREMENT，删掉以后不重用：拒绝记录、头像、名字不会落到新的脸 / 新的组上。
            // 归了组的脸以后分组时不动，所以组的 id 不变（第 5 节）
            cmd.CommandText = $"""
                CREATE TABLE persons(
                    id             INTEGER PRIMARY KEY AUTOINCREMENT,
                    kind           INTEGER NOT NULL,
                    name           TEXT,
                    cover_face_id  INTEGER REFERENCES faces(id) ON DELETE SET NULL,
                    hidden         INTEGER NOT NULL DEFAULT 0,
                    created_at     INTEGER NOT NULL
                );
                CREATE TABLE faces(
                    id           INTEGER PRIMARY KEY AUTOINCREMENT,
                    photo_id     INTEGER NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
                    kind         INTEGER NOT NULL,
                    x            REAL    NOT NULL,
                    y            REAL    NOT NULL,
                    w            REAL    NOT NULL,
                    h            REAL    NOT NULL,
                    landmarks    BLOB,
                    score        REAL    NOT NULL,
                    sharpness    REAL    NOT NULL,
                    groupable    INTEGER NOT NULL,
                    embedding    BLOB    NOT NULL,
                    person_id    INTEGER REFERENCES persons(id) ON DELETE SET NULL,
                    assigned_by  INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX ix_faces_photo ON faces(photo_id);
                CREATE INDEX ix_faces_person ON faces(person_id) WHERE person_id IS NOT NULL;
                CREATE TABLE face_rejections(
                    face_id    INTEGER NOT NULL REFERENCES faces(id) ON DELETE CASCADE,
                    person_id  INTEGER NOT NULL REFERENCES persons(id) ON DELETE CASCADE,
                    PRIMARY KEY(face_id, person_id)
                ) WITHOUT ROWID;
                CREATE INDEX ix_face_rejections_person ON face_rejections(person_id);
                CREATE TABLE face_scans(
                    photo_id  INTEGER PRIMARY KEY REFERENCES photos(id) ON DELETE CASCADE,
                    version   INTEGER NOT NULL,
                    state     INTEGER NOT NULL,
                    done_at   INTEGER NOT NULL
                );
                PRAGMA user_version = 16;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 17)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 场景 / 物体搜索（docs/design/scene-search.md 8.2 节）：一张照片的内容特征。只在这个数据库里，不写进照片文件、
            // sidecar，导出不带；照片删掉、移进私密相册时跟着删（ON DELETE CASCADE + secure_delete）。
            //   version      模型清单的版本（换了模型要重做）
            //   recipe_hash  分析时的编辑配方（用的是编辑后的缩略图；配方变了要重做），没编辑过为 NULL
            //   state        1 完成、2 失败；embedding 512 × float16，单位长度（失败时 NULL）
            // 没有记录 = 还没分析；文件变了时删掉这一行（和 ocr、face_scans 一样）
            cmd.CommandText = """
                CREATE TABLE scene_embeddings(
                    photo_id     INTEGER PRIMARY KEY REFERENCES photos(id) ON DELETE CASCADE,
                    version      INTEGER NOT NULL,
                    recipe_hash  TEXT,
                    state        INTEGER NOT NULL,
                    embedding    BLOB,
                    done_at      INTEGER NOT NULL
                );
                PRAGMA user_version = 17;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 18)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 手动改地名（docs/design/place-override.md）：user_place 是你起的地名，NULL = 用自动算的。坐标不动；
            // 改坐标（调整位置、删除位置、补位置、复原位置）时清掉。和收藏、改过的位置一样写进 sidecar，所以触发器重建。
            cmd.CommandText = $"""
                ALTER TABLE photos ADD COLUMN user_place TEXT;
                DROP TRIGGER tr_photos_user_data;
                CREATE TRIGGER tr_photos_user_data AFTER UPDATE OF is_favorite, user_taken_at, user_lat, user_lon, user_loc_state, user_place ON photos
                WHEN OLD.is_favorite IS NOT NEW.is_favorite OR OLD.user_taken_at IS NOT NEW.user_taken_at
                  OR OLD.user_lat IS NOT NEW.user_lat OR OLD.user_lon IS NOT NEW.user_lon OR OLD.user_loc_state IS NOT NEW.user_loc_state
                  OR OLD.user_place IS NOT NEW.user_place
                BEGIN
                    UPDATE photos SET sidecar_dirty = 1, user_data_at = {NowTicksSql} WHERE id = NEW.id;
                END;
                PRAGMA user_version = 18;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 19)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 回忆片段挑掉误拍和太暗的（docs/design/clip-quality.md 第 5 节）：一段视频每秒能不能用。
            //   version     判断规则的版本（ClipQuality.Version）
            //   with_model  看的时候有没有用场景搜索的模型认误拍（没用的话模型下载以后重看）
            //   seconds     每秒一个字节（ClipSecond：0 能用、1 太暗、2 误拍）；NULL = 读不出来
            // 只在这个数据库里，不进 sidecar；视频删掉、移进私密相册时跟着删；文件变了时删掉这一行
            cmd.CommandText = """
                CREATE TABLE clip_frames(
                    photo_id    INTEGER PRIMARY KEY REFERENCES photos(id) ON DELETE CASCADE,
                    version     INTEGER NOT NULL,
                    with_model  INTEGER NOT NULL,
                    seconds     BLOB,
                    done_at     INTEGER NOT NULL
                );
                PRAGMA user_version = 19;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 20)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 年度回顾（docs/design/year-review.md 第 6 节）：放映要的章节字幕、结尾卡的数（YearDetails 的 JSON）；别的回忆为空
            cmd.CommandText = """
                ALTER TABLE memories ADD COLUMN details TEXT NOT NULL DEFAULT '';
                PRAGMA user_version = 20;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        if (version < 21)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // 视觉查询（docs/design/visual-lookup.md 第 6、7 节）：只在这个数据库里，不进 sidecar；照片删掉、移进私密相册时
            // 跟着删（ON DELETE CASCADE + secure_delete）；文件变了、关掉按内容搜索时删掉。
            //   lookup_scans    认过哪些照片：version = 名字表版本 × 1000 + 规则版本（LookupMatcher.TagVersion），
            //                   recipe_hash = 认的时候场景特征的配方，crop = 有没有裁框认过
            //   lookup_tags     「很像」的标签（名字表里的编号 + 把握），一张最多 2 个
            //   lookup_rejects  点过「不是这个」的（重认时也不再给这个标签；能撤销）
            cmd.CommandText = """
                CREATE TABLE lookup_scans(
                    photo_id     INTEGER PRIMARY KEY REFERENCES photos(id) ON DELETE CASCADE,
                    version      INTEGER NOT NULL,
                    recipe_hash  TEXT,
                    crop         INTEGER NOT NULL,
                    done_at      INTEGER NOT NULL
                );
                CREATE TABLE lookup_tags(
                    photo_id  INTEGER NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
                    label_id  TEXT    NOT NULL,
                    score     REAL    NOT NULL,
                    PRIMARY KEY(photo_id, label_id)
                );
                CREATE INDEX ix_lookup_tags_label ON lookup_tags(label_id);
                CREATE TABLE lookup_rejects(
                    photo_id  INTEGER NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
                    label_id  TEXT    NOT NULL,
                    at        INTEGER NOT NULL,
                    PRIMARY KEY(photo_id, label_id)
                );
                PRAGMA user_version = 21;
                """;
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    /// <summary>SQL 里的"现在"，换成 .NET 的 UTC ticks（julianday 精确到毫秒左右）。</summary>
    private const string NowTicksSql = "(CAST((julianday('now') - 2440587.5) * 864000000000.0 AS INTEGER) + 621355968000000000)";

    // ---------------- 文件夹 ----------------

    public IReadOnlyList<LibraryFolder> GetFolders()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, path, added_at, last_scan_at FROM folders ORDER BY path;";
        using var r = cmd.ExecuteReader();
        var list = new List<LibraryFolder>();
        while (r.Read())
        {
            list.Add(new LibraryFolder(
                r.GetInt64(0),
                r.GetString(1),
                new DateTime(r.GetInt64(2), DateTimeKind.Utc),
                r.IsDBNull(3) ? null : new DateTime(r.GetInt64(3), DateTimeKind.Utc)));
        }
        return list;
    }

    public LibraryFolder AddFolder(string path)
    {
        var now = DateTime.UtcNow;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO folders(path, added_at) VALUES ($p, $t) RETURNING id;";
        cmd.Parameters.AddWithValue("$p", path);
        cmd.Parameters.AddWithValue("$t", now.Ticks);
        var id = (long)cmd.ExecuteScalar()!;
        return new LibraryFolder(id, path, now, null);
    }

    /// <summary>删除文件夹及其下所有照片记录（不会动磁盘上的文件）。</summary>
    public void RemoveFolder(long folderId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM folders WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.ExecuteNonQuery();
    }

    public void SetFolderScanned(long folderId, DateTime whenUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE folders SET last_scan_at = $t WHERE id = $id;";
        cmd.Parameters.AddWithValue("$t", whenUtc.Ticks);
        cmd.Parameters.AddWithValue("$id", folderId);
        cmd.ExecuteNonQuery();
    }

    // ---------------- 扫描用 ----------------

    public readonly record struct FileState(long Id, long Size, long MTimeTicks, bool IsDeleted, int MetaRev = 0, bool OnlineOnly = false);

    /// <summary>读出某个文件夹下已索引文件的状态，用于增量对比。键是相对路径，忽略大小写。</summary>
    public Dictionary<string, FileState> LoadFileStates(long folderId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, rel_path, file_size, mtime, is_deleted, meta_rev, online_only FROM photos WHERE folder_id = $f;";
        cmd.Parameters.AddWithValue("$f", folderId);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
        while (r.Read())
            map[r.GetString(1)] = new FileState(r.GetInt64(0), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4) != 0, r.GetInt32(5), r.GetInt64(6) != 0);
        return map;
    }

    /// <summary>
    /// 只改「仅在线」标记（文件内容没变：网盘下载下来了，或者「释放空间」又变回仅在线）。
    /// 已经读过的元数据、缩略图都保留。
    /// </summary>
    public void SetOnlineOnly(IReadOnlyCollection<(long Id, bool OnlineOnly)> changes)
    {
        if (changes.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET online_only = $o WHERE id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pO = cmd.Parameters.Add("$o", SqliteType.Integer);
        foreach (var (id, online) in changes)
        {
            (pId.Value, pO.Value) = (id, online ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// 在一个事务里批量插入或更新。文件有变化时缩略图状态和重复分析的结果（pHash、快速指纹、清晰度）会重置；
    /// 文件没变、只是因为读取逻辑升级而重读元数据的，都保留。
    /// </summary>
    public void UpsertPhotos(IReadOnlyList<PhotoFileRecord> batch)
    {
        if (batch.Count == 0) return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO photos(folder_id, rel_path, file_size, mtime, taken_at, taken_at_source,
                               width, height, orientation, format, camera_make, camera_model,
                               lat, lon, thumb_state, is_deleted, indexed_at, content_id, meta_rev,
                               media_type, duration_ms, stem, live_hidden, online_only)
            VALUES ($folder, $rel, $size, $mtime, $taken, $src,
                    $w, $h, $orient, $fmt, $make, $model,
                    $lat, $lon, 0, 0, $now, $cid, $rev,
                    $mt, $dur, $stem, $hidden, $online)
            ON CONFLICT(folder_id, rel_path) DO UPDATE SET
                thumb_state = CASE WHEN photos.file_size = excluded.file_size AND photos.mtime = excluded.mtime
                                   THEN photos.thumb_state ELSE 0 END,
                phash = CASE WHEN photos.file_size = excluded.file_size AND photos.mtime = excluded.mtime THEN photos.phash ELSE NULL END,
                phash_fine = CASE WHEN photos.file_size = excluded.file_size AND photos.mtime = excluded.mtime THEN photos.phash_fine ELSE NULL END,
                phash_state = CASE WHEN photos.file_size = excluded.file_size AND photos.mtime = excluded.mtime THEN photos.phash_state ELSE 0 END,
                content_fp = CASE WHEN photos.file_size = excluded.file_size AND photos.mtime = excluded.mtime THEN photos.content_fp ELSE NULL END,
                sharpness = CASE WHEN photos.file_size = excluded.file_size AND photos.mtime = excluded.mtime THEN photos.sharpness ELSE NULL END,
                file_size = excluded.file_size,
                mtime = excluded.mtime,
                taken_at = COALESCE(photos.user_taken_at, excluded.taken_at),
                taken_at_source = CASE WHEN photos.user_taken_at IS NOT NULL THEN 7 ELSE excluded.taken_at_source END,
                width = excluded.width,
                height = excluded.height,
                orientation = excluded.orientation,
                format = excluded.format,
                camera_make = excluded.camera_make,
                camera_model = excluded.camera_model,
                lat = CASE photos.user_loc_state WHEN 0 THEN excluded.lat WHEN 2 THEN NULL ELSE photos.user_lat END,
                lon = CASE photos.user_loc_state WHEN 0 THEN excluded.lon WHEN 2 THEN NULL ELSE photos.user_lon END,
                is_deleted = 0,
                indexed_at = excluded.indexed_at,
                content_id = excluded.content_id,
                meta_rev = excluded.meta_rev,
                media_type = excluded.media_type,
                duration_ms = excluded.duration_ms,
                stem = excluded.stem,
                online_only = excluded.online_only;
            """;
        // live_hidden：新入库的 MOV 先按"像不像实况视频"猜一个，免得扫描途中在时间线上闪一下；
        // 已有的保持不变。扫描结束后 RefreshCompanions 统一算准。

        var pFolder = cmd.Parameters.Add("$folder", SqliteType.Integer);
        var pRel = cmd.Parameters.Add("$rel", SqliteType.Text);
        var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
        var pMtime = cmd.Parameters.Add("$mtime", SqliteType.Integer);
        var pTaken = cmd.Parameters.Add("$taken", SqliteType.Integer);
        var pSrc = cmd.Parameters.Add("$src", SqliteType.Integer);
        var pW = cmd.Parameters.Add("$w", SqliteType.Integer);
        var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
        var pOrient = cmd.Parameters.Add("$orient", SqliteType.Integer);
        var pFmt = cmd.Parameters.Add("$fmt", SqliteType.Text);
        var pMake = cmd.Parameters.Add("$make", SqliteType.Text);
        var pModel = cmd.Parameters.Add("$model", SqliteType.Text);
        var pLat = cmd.Parameters.Add("$lat", SqliteType.Real);
        var pLon = cmd.Parameters.Add("$lon", SqliteType.Real);
        var pNow = cmd.Parameters.Add("$now", SqliteType.Integer);
        var pCid = cmd.Parameters.Add("$cid", SqliteType.Text);
        var pRev = cmd.Parameters.Add("$rev", SqliteType.Integer);
        var pMt = cmd.Parameters.Add("$mt", SqliteType.Integer);
        var pDur = cmd.Parameters.Add("$dur", SqliteType.Integer);
        var pStem = cmd.Parameters.Add("$stem", SqliteType.Text);
        var pHidden = cmd.Parameters.Add("$hidden", SqliteType.Integer);
        var pOnline = cmd.Parameters.Add("$online", SqliteType.Integer);
        cmd.Prepare();

        // 文件变了：文字识别、人脸识别、内容分析、视频片段看过的、视觉查询的结果作废（要在 UPSERT 之前比，之后就看不到旧的大小和修改时间了）
        using var dropOcr = conn.CreateCommand();
        dropOcr.Transaction = tx;
        dropOcr.CommandText = """
            DELETE FROM ocr WHERE photo_id IN (
                SELECT id FROM photos WHERE folder_id = $folder AND rel_path = $rel AND (file_size <> $size OR mtime <> $mtime));
            DELETE FROM faces WHERE photo_id IN (
                SELECT id FROM photos WHERE folder_id = $folder AND rel_path = $rel AND (file_size <> $size OR mtime <> $mtime));
            DELETE FROM face_scans WHERE photo_id IN (
                SELECT id FROM photos WHERE folder_id = $folder AND rel_path = $rel AND (file_size <> $size OR mtime <> $mtime));
            DELETE FROM scene_embeddings WHERE photo_id IN (
                SELECT id FROM photos WHERE folder_id = $folder AND rel_path = $rel AND (file_size <> $size OR mtime <> $mtime));
            DELETE FROM clip_frames WHERE photo_id IN (
                SELECT id FROM photos WHERE folder_id = $folder AND rel_path = $rel AND (file_size <> $size OR mtime <> $mtime));
            DELETE FROM lookup_scans WHERE photo_id IN (
                SELECT id FROM photos WHERE folder_id = $folder AND rel_path = $rel AND (file_size <> $size OR mtime <> $mtime));
            DELETE FROM lookup_tags WHERE photo_id IN (
                SELECT id FROM photos WHERE folder_id = $folder AND rel_path = $rel AND (file_size <> $size OR mtime <> $mtime));
            DELETE FROM lookup_rejects WHERE photo_id IN (
                SELECT id FROM photos WHERE folder_id = $folder AND rel_path = $rel AND (file_size <> $size OR mtime <> $mtime));
            """;
        var dFolder = dropOcr.Parameters.Add("$folder", SqliteType.Integer);
        var dRel = dropOcr.Parameters.Add("$rel", SqliteType.Text);
        var dSize = dropOcr.Parameters.Add("$size", SqliteType.Integer);
        var dMtime = dropOcr.Parameters.Add("$mtime", SqliteType.Integer);
        dropOcr.Prepare();

        var now = DateTime.UtcNow.Ticks;
        foreach (var rec in batch)
        {
            dFolder.Value = rec.FolderId;
            dRel.Value = rec.RelativePath;
            dSize.Value = rec.FileSize;
            dMtime.Value = rec.ModifiedUtc.Ticks;
            dropOcr.ExecuteNonQuery();

            var m = rec.Metadata;
            pFolder.Value = rec.FolderId;
            pRel.Value = rec.RelativePath;
            pSize.Value = rec.FileSize;
            pMtime.Value = rec.ModifiedUtc.Ticks;
            pTaken.Value = m.TakenAt.Ticks;
            pSrc.Value = (int)m.TakenAtSource;
            pW.Value = (object?)m.Width ?? DBNull.Value;
            pH.Value = (object?)m.Height ?? DBNull.Value;
            pOrient.Value = m.Orientation;
            pFmt.Value = rec.Format;
            pMake.Value = (object?)m.CameraMake ?? DBNull.Value;
            pModel.Value = (object?)m.CameraModel ?? DBNull.Value;
            pLat.Value = (object?)m.Latitude ?? DBNull.Value;
            pLon.Value = (object?)m.Longitude ?? DBNull.Value;
            pNow.Value = now;
            pCid.Value = (object?)m.ContentId ?? DBNull.Value;
            pRev.Value = rec.MetadataRevision;
            pMt.Value = (int)rec.MediaType;
            pDur.Value = (object?)m.DurationMs ?? DBNull.Value;
            pStem.Value = StemOf(rec.RelativePath);
            pHidden.Value = LooksLikeLiveVideo(rec) ? 1 : 0;
            pOnline.Value = rec.OnlineOnly ? 1 : 0;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    /// <summary>软删除：保留 id，文件回来时（同一路径）会被 Upsert 恢复。</summary>
    public void MarkDeleted(IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET is_deleted = 1 WHERE id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        cmd.Prepare();
        foreach (var id in ids)
        {
            pId.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---------------- 实况照片 ----------------

    private static bool LooksLikeLiveVideo(PhotoFileRecord rec) =>
        rec.Format == "mov" && (rec.Metadata.ContentId is not null
            || rec.Metadata.DurationMs is null or <= LiveVideoMaxDurationMs);

    /// <summary>
    /// 一个 MOV 算不算某张实况照片的视频部分（是的话不进时间线），和 <see cref="FindLiveVideo"/> 用同一套规则：
    ///   1) 有照片和它的 ContentIdentifier 相同；
    ///   2) 或者同一文件夹里有同名照片，至少一边没有 ContentIdentifier，并且视频够短（像实况）。
    /// RAW 也在这里（docs/design/raw.md 2.4）：同一文件夹里有同名的非 RAW 照片（RAW+JPEG）时，RAW 藏起来，只显示 JPEG。
    /// 扫描结束后调用（照片、视频都可能在这次扫描里新增或消失）。返回状态有变化的个数。
    /// </summary>
    public int RefreshCompanions()
    {
        using var conn = Open();
        using var raw = conn.CreateCommand();
        raw.CommandText = $"""
            WITH pairs AS (
                SELECT r.id AS id, r.live_hidden AS old,
                       EXISTS(SELECT 1 FROM photos p
                              WHERE p.folder_id = r.folder_id AND p.stem = r.stem AND p.is_deleted = 0
                                AND p.media_type = 0 AND p.format NOT IN ({RawSqlList})) AS hidden
                FROM photos r
                WHERE r.format IN ({RawSqlList}) AND r.is_deleted = 0
            )
            UPDATE photos SET live_hidden = (SELECT hidden FROM pairs WHERE pairs.id = photos.id)
            WHERE id IN (SELECT id FROM pairs WHERE hidden <> old);
            """;
        int changed = raw.ExecuteNonQuery();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH pairs AS (
                SELECT v.id AS id, v.live_hidden AS old,
                       (v.content_id IS NOT NULL AND EXISTS(
                            SELECT 1 FROM photos p
                            WHERE p.content_id = v.content_id AND p.is_deleted = 0 AND p.media_type = 0))
                    OR ((v.duration_ms IS NULL OR v.duration_ms <= {LiveVideoMaxDurationMs}) AND EXISTS(
                            SELECT 1 FROM photos p
                            WHERE p.folder_id = v.folder_id AND p.stem = v.stem AND p.is_deleted = 0
                              AND p.media_type = 0 AND (p.content_id IS NULL OR v.content_id IS NULL))) AS hidden
                FROM photos v
                WHERE v.media_type = 1 AND v.format = 'mov' AND v.is_deleted = 0
            )
            UPDATE photos SET live_hidden = (SELECT hidden FROM pairs WHERE pairs.id = photos.id)
            WHERE id IN (SELECT id FROM pairs WHERE hidden <> old);
            """;
        return changed + cmd.ExecuteNonQuery();
    }

    /// <summary>SQL 里的 RAW 格式列表（「'cr2','cr3',…」，常量，不是用户输入）。</summary>
    private static readonly string RawSqlList = string.Join(",", SupportedFormats.RawFormats.Select(f => $"'{f}'"));

    /// <summary>时间线上能看到的、要「RAW 图像扩展」才能解的 RAW 张数（RAW+JPEG 里藏起来的不算，DNG 不算）。</summary>
    public int CountVisibleRawNeedingExtension()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM photos WHERE is_deleted = 0 AND live_hidden = 0 AND format IN ({RawSqlList}) AND format <> 'dng';";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>RAW 生成失败的缩略图重新排队（刚装好「RAW 图像扩展」之后）。返回影响的行数。</summary>
    public int ResetFailedRawThumbnails()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"UPDATE photos SET thumb_state = 0 WHERE thumb_state = 2 AND format IN ({RawSqlList});";
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 这张照片藏起来的 RAW 搭档（RAW+JPEG 里的 RAW）的完整路径；没有返回 null。
    /// </summary>
    public string? FindRawCompanion(long photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT f.path, r.rel_path FROM photos p
            JOIN photos r ON r.folder_id = p.folder_id AND r.stem = p.stem AND r.id <> p.id
            JOIN folders f ON f.id = r.folder_id
            WHERE p.id = $id AND p.is_deleted = 0 AND p.format NOT IN ({RawSqlList})
              AND r.is_deleted = 0 AND r.live_hidden = 1 AND r.format IN ({RawSqlList})
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", photoId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? Path.Combine(r.GetString(0), r.GetString(1)) : null;
    }

    /// <summary>去掉扩展名的相对路径：「2024\IMG_0001.HEIC」→「2024\IMG_0001」。</summary>
    public static string StemOf(string relativePath)
    {
        var ext = Path.GetExtension(relativePath);
        return ext.Length == 0 ? relativePath : relativePath[..^ext.Length];
    }

    /// <summary>
    /// 找这张照片的实况视频，返回完整路径；不是实况照片（或者它本身是视频）时返回 null。
    ///   1) 照片有 ContentIdentifier：找 ContentIdentifier 相同的 MOV（改名、换文件夹都能对上），同文件夹、同名的优先；
    ///   2) 找不到再退到同一文件夹里同名、够短的 MOV（导出工具丢了 MakerNote 的情况）。
    ///      但两边都有 ContentIdentifier 却不一样时，说明只是碰巧同名，不算。
    /// </summary>
    public string? FindLiveVideo(long photoId)
    {
        using var conn = Open();
        long folderId;
        string rel;
        string? cid;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT folder_id, rel_path, content_id FROM photos WHERE id = $id AND is_deleted = 0 AND media_type = 0;";
            cmd.Parameters.AddWithValue("$id", photoId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            folderId = r.GetInt64(0);
            rel = r.GetString(1);
            cid = r.IsDBNull(2) ? null : r.GetString(2);
        }
        var stem = StemOf(rel);

        if (cid is not null)
        {
            using var byId = conn.CreateCommand();
            byId.CommandText = """
                SELECT f.path, v.rel_path FROM photos v JOIN folders f ON f.id = v.folder_id
                WHERE v.content_id = $cid AND v.is_deleted = 0 AND v.media_type = 1 AND v.format = 'mov'
                ORDER BY (v.folder_id = $f) DESC, (v.stem = $stem) DESC
                LIMIT 1;
                """;
            byId.Parameters.AddWithValue("$cid", cid);
            byId.Parameters.AddWithValue("$f", folderId);
            byId.Parameters.AddWithValue("$stem", stem);
            using var r = byId.ExecuteReader();
            if (r.Read()) return Path.Combine(r.GetString(0), r.GetString(1));
        }

        using var byName = conn.CreateCommand();
        byName.CommandText = $"""
            SELECT f.path, v.rel_path FROM photos v JOIN folders f ON f.id = v.folder_id
            WHERE v.folder_id = $f AND v.stem = $stem AND v.is_deleted = 0 AND v.media_type = 1 AND v.format = 'mov'
              AND (v.duration_ms IS NULL OR v.duration_ms <= {LiveVideoMaxDurationMs})
              AND (v.content_id IS NULL OR $cid IS NULL)
            LIMIT 1;
            """;
        byName.Parameters.AddWithValue("$f", folderId);
        byName.Parameters.AddWithValue("$stem", stem);
        byName.Parameters.AddWithValue("$cid", (object?)cid ?? DBNull.Value);
        using (var r = byName.ExecuteReader())
            return r.Read() ? Path.Combine(r.GetString(0), r.GetString(1)) : null;
    }

    /// <summary>作为实况照片视频部分、不在时间线上显示的 MOV 个数。</summary>
    public int CountLiveVideos()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos WHERE is_deleted = 0 AND live_hidden = 1;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // ---------------- 编辑 ----------------

    /// <summary>
    /// 读这张照片的编辑配方；没编辑过返回 null。
    /// 配方版本比程序新时抛 <see cref="NotSupportedException"/>（调用方显示原图，且不能覆盖它）。
    /// </summary>
    public Editing.EditRecipe? GetEdit(long photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT recipe_json FROM edits WHERE photo_id = $id;";
        cmd.Parameters.AddWithValue("$id", photoId);
        return cmd.ExecuteScalar() is string json ? Editing.EditRecipeJson.Parse(json) : null;
    }

    /// <summary>
    /// 保存编辑（配方等于"什么都没改"时就是复原）。返回新的配方哈希（复原时为 null）。
    /// 缩略图状态重置为待生成：缓存文件名里有配方哈希，旧缩略图自然不会再被用到。
    /// pHash 按编辑后的缩略图算，所以也清掉，生成新缩略图时重新算；清晰度一起清掉。
    /// </summary>
    public string? SaveEdit(long photoId, Editing.EditRecipe recipe)
    {
        recipe = recipe.Normalized();
        if (recipe.IsIdentity)
        {
            DeleteEdit(photoId);
            return null;
        }
        var json = Editing.EditRecipeJson.Serialize(recipe);
        var hash = Editing.EditRecipeJson.Hash(json);
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO edits(photo_id, version, recipe_json, recipe_hash, updated_at)
                VALUES ($id, $v, $json, $hash, $now)
                ON CONFLICT(photo_id) DO UPDATE SET
                    version = excluded.version, recipe_json = excluded.recipe_json,
                    recipe_hash = excluded.recipe_hash, updated_at = excluded.updated_at;
                UPDATE photos SET thumb_state = 0, phash = NULL, phash_fine = NULL, phash_state = 0, sharpness = NULL WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", photoId);
            cmd.Parameters.AddWithValue("$v", Editing.EditRecipeJson.VersionOf(recipe));
            cmd.Parameters.AddWithValue("$json", json);
            cmd.Parameters.AddWithValue("$hash", hash);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return hash;
    }

    /// <summary>复原：删掉配方。原图本来就没动过。</summary>
    public void DeleteEdit(long photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM edits WHERE photo_id = $id;
            UPDATE photos SET thumb_state = 0, phash = NULL, phash_fine = NULL, phash_state = 0, sharpness = NULL
            WHERE id = $id AND changes() > 0;
            """;
        cmd.Parameters.AddWithValue("$id", photoId);
        cmd.ExecuteNonQuery();
    }

    public int CountEdits()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM edits;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // ---------------- 收藏 ----------------

    public void SetFavorite(long photoId, bool favorite)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE photos SET is_favorite = $f WHERE id = $id;";
        cmd.Parameters.AddWithValue("$f", favorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", photoId);
        cmd.ExecuteNonQuery();
    }

    // ---------------- 最近删除 ----------------

    /// <summary>照片在「最近删除」里保留多少天，过期后文件移到 Windows 回收站。</summary>
    public const int TrashRetentionDays = 30;

    /// <summary>移到「最近删除」：文件不动，只是从时间线和相簿视图里藏起来。已经在里面的保持原来的时间。</summary>
    public void TrashPhotos(IReadOnlyCollection<long> ids, DateTime nowUtc) =>
        RunForEach(ids, "UPDATE photos SET trashed_at = $now WHERE id = $id AND trashed_at IS NULL;",
            cmd => cmd.Parameters.AddWithValue("$now", nowUtc.Ticks));

    /// <summary>从「最近删除」恢复（收藏、编辑、相簿都还在）。</summary>
    public void RestorePhotos(IReadOnlyCollection<long> ids) =>
        RunForEach(ids, "UPDATE photos SET trashed_at = NULL WHERE id = $id;");

    public int CountTrash()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos WHERE is_deleted = 0 AND live_hidden = 0 AND trashed_at IS NOT NULL;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// 回收站里要真正删掉的照片：<paramref name="ids"/> 为 null 时是放进来早于 <paramref name="cutoffUtc"/> 的全部，
    /// 否则是指定的这些（「立即删除」）。返回完整路径、实况视频路径和 RAW 搭档路径（都要一起删）；文件已经不在的也返回（只删记录）。
    /// </summary>
    public IReadOnlyList<(long Id, string Path, string? LiveVideoPath, string? RawPath)> GetTrashToPurge(DateTime cutoffUtc, IReadOnlyCollection<long>? ids = null)
    {
        var rows = new List<(long Id, string Path)>();
        var wanted = ids is null ? null : new HashSet<long>(ids);
        using (var conn = Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT p.id, f.path, p.rel_path FROM photos p JOIN folders f ON f.id = p.folder_id
                WHERE p.trashed_at IS NOT NULL AND p.trashed_at < $cutoff;
                """;
            cmd.Parameters.AddWithValue("$cutoff", wanted is null ? cutoffUtc.Ticks : long.MaxValue);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long id = r.GetInt64(0);
                if (wanted is null || wanted.Contains(id)) rows.Add((id, Path.Combine(r.GetString(1), r.GetString(2))));
            }
        }
        return rows.Select(x => (x.Id, x.Path, FindLiveVideo(x.Id), FindRawCompanion(x.Id))).ToList();
    }

    /// <summary>彻底删掉这些照片的记录（文件已经移到 Windows 回收站或本来就不在了）。编辑配方、相簿关系一起删。</summary>
    public void DeletePhotoRecords(IReadOnlyCollection<long> ids) =>
        RunForEach(ids, "DELETE FROM photos WHERE id = $id;");

    /// <summary>同一条语句对每个 id 执行一次，全部在一个事务里。</summary>
    private void RunForEach(IReadOnlyCollection<long> ids, string sql, Action<SqliteCommand>? extra = null)
    {
        if (ids.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        extra?.Invoke(cmd);
        cmd.Prepare();
        foreach (var id in ids)
        {
            pId.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---------------- 相簿 ----------------

    /// <summary>全部用户相簿，按创建先后。张数只算时间线上的（不算最近删除、已消失的文件、实况的视频部分）。</summary>
    public IReadOnlyList<Album> GetAlbums()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.id, a.name,
                   (SELECT COUNT(*) FROM album_photos ap JOIN photos p ON p.id = ap.photo_id
                    WHERE ap.album_id = a.id AND p.is_deleted = 0 AND p.live_hidden = 0 AND p.trashed_at IS NULL)
            FROM albums a ORDER BY a.created_at, a.id;
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<Album>();
        while (r.Read()) list.Add(new Album(r.GetInt64(0), r.GetString(1), r.GetInt32(2)));
        return list;
    }

    public long CreateAlbum(string name)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO albums(name, created_at) VALUES ($name, $now) RETURNING id;";
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        return (long)cmd.ExecuteScalar()!;
    }

    public void RenameAlbum(long albumId, string name)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE albums SET name = $name WHERE id = $id;";
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$id", albumId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>删除相簿：只删相簿本身，照片不受影响。</summary>
    public void DeleteAlbum(long albumId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM albums WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", albumId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>加到相簿（已经在里面的忽略）。</summary>
    public void AddToAlbum(long albumId, IReadOnlyCollection<long> photoIds) =>
        RunForEach(photoIds, "INSERT OR IGNORE INTO album_photos(album_id, photo_id, added_at) VALUES ($album, $id, $now);",
            cmd =>
            {
                cmd.Parameters.AddWithValue("$album", albumId);
                cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
            });

    public void RemoveFromAlbum(long albumId, IReadOnlyCollection<long> photoIds) =>
        RunForEach(photoIds, "DELETE FROM album_photos WHERE album_id = $album AND photo_id = $id;",
            cmd => cmd.Parameters.AddWithValue("$album", albumId));

    /// <summary>相簿里的照片 id（也包括在最近删除里的，调用方拿时间线去过滤）。</summary>
    public HashSet<long> GetAlbumPhotoIds(long albumId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT photo_id FROM album_photos WHERE album_id = $id;";
        cmd.Parameters.AddWithValue("$id", albumId);
        using var r = cmd.ExecuteReader();
        var set = new HashSet<long>();
        while (r.Read()) set.Add(r.GetInt64(0));
        return set;
    }

    // ---------------- 导入记录 ----------------

    /// <summary>写导入记录（同一台设备的同一个 key 再导入一次时覆盖旧记录）。</summary>
    public void AddImportRecords(IReadOnlyCollection<Import.ImportRecord> records)
    {
        if (records.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO import_history(device_id, device_name, item_key, file_name, file_size, device_date, dest_path, imported_at)
            VALUES ($dev, $name, $key, $file, $size, $date, $dest, $at)
            ON CONFLICT(device_id, item_key) DO UPDATE SET
                device_name = excluded.device_name, file_name = excluded.file_name, file_size = excluded.file_size,
                device_date = excluded.device_date, dest_path = excluded.dest_path, imported_at = excluded.imported_at;
            """;
        var pDev = cmd.Parameters.Add("$dev", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
        var pFile = cmd.Parameters.Add("$file", SqliteType.Text);
        var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
        var pDate = cmd.Parameters.Add("$date", SqliteType.Integer);
        var pDest = cmd.Parameters.Add("$dest", SqliteType.Text);
        var pAt = cmd.Parameters.Add("$at", SqliteType.Integer);
        cmd.Prepare();
        foreach (var r in records)
        {
            pDev.Value = r.DeviceId;
            pName.Value = r.DeviceName;
            pKey.Value = r.ItemKey;
            pFile.Value = r.FileName;
            pSize.Value = r.FileSize;
            pDate.Value = r.DeviceDate is { } d ? d.Ticks : DBNull.Value;
            pDest.Value = r.DestPath;
            pAt.Value = r.ImportedAtUtc.Ticks;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>全部导入记录（所有设备；去重时一次读进内存，几万条也只要几十毫秒）。</summary>
    public List<Import.ImportRecord> GetImportHistory()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT device_id, device_name, item_key, file_name, file_size, device_date, dest_path, imported_at FROM import_history;";
        using var r = cmd.ExecuteReader();
        var list = new List<Import.ImportRecord>();
        while (r.Read())
        {
            list.Add(new Import.ImportRecord(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                r.IsDBNull(5) ? null : new DateTime(r.GetInt64(5), DateTimeKind.Unspecified),
                r.GetString(6), new DateTime(r.GetInt64(7), DateTimeKind.Utc)));
        }
        return list;
    }

    public int CountImportHistory()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM import_history;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>清除导入记录（设置 › 诊断）：之后手机上的照片都会被当成新的（规则 3 仍会认出图库里已有的）。</summary>
    public void ClearImportHistory()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM import_history;";
        cmd.ExecuteNonQuery();
    }

    // ---------------- 查询 ----------------

    public int CountPhotos()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos WHERE is_deleted = 0 AND live_hidden = 0 AND trashed_at IS NULL;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>按拍摄时间倒序取前 N 张，第 1 步的调试列表用。</summary>
    public IReadOnlyList<PhotoSummary> GetLatestPhotos(int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, f.path, p.rel_path, p.taken_at, p.taken_at_source,
                   p.width, p.height, p.orientation, p.format, p.camera_model,
                   p.file_size, p.mtime
            FROM photos p JOIN folders f ON f.id = p.folder_id
            WHERE p.is_deleted = 0 AND p.live_hidden = 0 AND p.trashed_at IS NULL
            ORDER BY p.taken_at DESC
            LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<PhotoSummary>(limit);
        while (r.Read())
        {
            list.Add(new PhotoSummary(
                r.GetInt64(0),
                r.GetString(1),
                r.GetString(2),
                new DateTime(r.GetInt64(3), DateTimeKind.Unspecified),
                (TakenAtSource)r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetInt32(5),
                r.IsDBNull(6) ? null : r.GetInt32(6),
                r.GetInt32(7),
                r.GetString(8),
                r.IsDBNull(9) ? null : r.GetString(9),
                r.GetInt64(10),
                r.GetInt64(11)));
        }
        return list;
    }

    // ---------------- 时间线 ----------------

    /// <summary>
    /// 读出全部照片的轻量信息，按拍摄时间倒序。10 万张大约几百毫秒，在后台线程调用。
    /// <paramref name="trash"/> 为 true 时读「最近删除」里的，否则读时间线上的（不含最近删除）。
    /// </summary>
    /// <summary>
    /// 这张（表名 photos）是不是实况：和 FindLiveVideo 同一套规则（ContentIdentifier 相同的 MOV；或同目录同名、够短、ID 不冲突的 MOV）。
    /// 两个子查询都走索引（ix_photos_cid / ix_photos_stem）。
    /// </summary>
    private static readonly string IsLiveSql = $"""
        (photos.media_type = 0 AND (
            (photos.content_id IS NOT NULL AND EXISTS(
                SELECT 1 FROM photos v WHERE v.content_id = photos.content_id AND v.is_deleted = 0
                  AND v.media_type = 1 AND v.format = 'mov'))
            OR EXISTS(
                SELECT 1 FROM photos v WHERE v.folder_id = photos.folder_id AND v.stem = photos.stem
                  AND v.is_deleted = 0 AND v.media_type = 1 AND v.format = 'mov'
                  AND (v.duration_ms IS NULL OR v.duration_ms <= {LiveVideoMaxDurationMs})
                  AND (v.content_id IS NULL OR photos.content_id IS NULL))))
        """;

    /// <returns>PlaceNames：地名表（自动地名 + 你起的地名，<see cref="Geo.PlaceNameTable"/>），照片的 PlaceId 是它的下标。</returns>
    public (IReadOnlyList<LibraryFolder> Folders, List<Timeline.TimelinePhoto> Photos, Geo.PlaceNameTable PlaceNames) LoadTimeline(
        Geo.PlaceGeocoder? geocoder = null, bool trash = false)
    {
        var names = new Geo.PlaceNameTable(geocoder?.Names);
        var folders = GetFolders();
        var folderIndex = new Dictionary<long, int>();
        for (int i = 0; i < folders.Count; i++) folderIndex[folders[i].Id] = i;

        using var conn = Open();
        using var count = conn.CreateCommand();
        var trashFilter = trash ? "trashed_at IS NOT NULL" : "trashed_at IS NULL";
        count.CommandText = $"SELECT COUNT(*) FROM photos WHERE is_deleted = 0 AND live_hidden = 0 AND {trashFilter};";
        var n = Convert.ToInt32(count.ExecuteScalar());

        using var cmd = conn.CreateCommand();
        // is_live：网格上显示实况标记用（见 IsLiveSql）
        cmd.CommandText = $"""
            SELECT id, folder_id, rel_path, file_size, mtime, taken_at, width, height, orientation,
                   media_type, duration_ms, (SELECT recipe_hash FROM edits e WHERE e.photo_id = photos.id),
                   {IsLiveSql} AS is_live,
                   is_favorite, format, (camera_make IS NOT NULL OR camera_model IS NOT NULL) AS has_camera,
                   lat, lon, trashed_at, online_only,
                   format IN ({RawSqlList}) OR (media_type = 0 AND EXISTS(
                       SELECT 1 FROM photos r WHERE r.folder_id = photos.folder_id AND r.stem = photos.stem
                         AND r.is_deleted = 0 AND r.live_hidden = 1 AND r.format IN ({RawSqlList}))) AS has_raw,
                   user_place,
                   CASE WHEN media_type = {(int)MediaType.Video} THEN (SELECT json_extract(e.recipe_json, '$.video.trimStartMs') FROM edits e WHERE e.photo_id = photos.id) END,
                   CASE WHEN media_type = {(int)MediaType.Video} THEN (SELECT json_extract(e.recipe_json, '$.video.trimEndMs') FROM edits e WHERE e.photo_id = photos.id) END
            FROM photos INDEXED BY ix_photos_taken
            WHERE is_deleted = 0 AND live_hidden = 0 AND {trashFilter}
            ORDER BY taken_at DESC, id DESC;
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<Timeline.TimelinePhoto>(n);
        while (r.Read())
        {
            if (!folderIndex.TryGetValue(r.GetInt64(1), out var fi)) continue;
            var relPath = r.GetString(2);
            int width = r.IsDBNull(6) ? 0 : r.GetInt32(6), height = r.IsDBNull(7) ? 0 : r.GetInt32(7);
            var mediaType = (MediaType)r.GetInt32(9);
            bool screenshot = Timeline.ScreenshotDetector.IsScreenshot(
                relPath, r.GetString(14), hasCamera: r.GetInt64(15) != 0, isVideo: mediaType == MediaType.Video, width, height);
            int place = geocoder is not null && !r.IsDBNull(16) && !r.IsDBNull(17)
                ? geocoder.Lookup(r.GetDouble(16), r.GetDouble(17)) : -1;
            if (!r.IsDBNull(21)) place = names.Add(r.GetString(21), place);
            list.Add(new Timeline.TimelinePhoto(
                r.GetInt64(0),
                fi,
                relPath,
                r.GetInt64(3),
                r.GetInt64(4),
                r.GetInt64(5),
                width,
                height,
                (byte)r.GetInt32(8),
                mediaType,
                r.IsDBNull(10) ? 0 : r.GetInt32(10),
                r.IsDBNull(11) ? null : r.GetString(11),
                r.GetInt64(12) != 0,
                r.GetInt64(13) != 0,
                screenshot,
                place,
                r.IsDBNull(18) ? 0 : r.GetInt64(18),
                r.GetInt64(19) != 0,
                HasRaw: r.GetInt64(20) != 0,
                TrimStartMs: r.IsDBNull(22) ? 0 : r.GetInt32(22),
                TrimEndMs: r.IsDBNull(23) ? 0 : r.GetInt32(23)));
        }
        return (folders, list, names);
    }

    // ---------------- 缩略图 ----------------

    /// <summary>
    /// 按拍摄时间倒序分页取待生成缩略图的照片。after 为上一页最后一条的 (taken_at, id)，第一页传 null。
    /// </summary>
    public IReadOnlyList<(ThumbnailKey Key, long TakenAtTicks)> GetPendingThumbnails((long TakenAtTicks, long Id)? after, int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, f.path, p.rel_path, p.file_size, p.mtime, p.taken_at,
                   (SELECT recipe_hash FROM edits e WHERE e.photo_id = p.id)
            FROM photos p INDEXED BY ix_photos_thumb_pending
            JOIN folders f ON f.id = p.folder_id
            WHERE p.thumb_state = 0 AND p.is_deleted = 0 AND p.live_hidden = 0 AND p.online_only = 0
            {(after is null ? "" : "AND (p.taken_at < $t OR (p.taken_at = $t AND p.id < $id))")}
            ORDER BY p.taken_at DESC, p.id DESC
            LIMIT $n;
            """;
        if (after is { } a)
        {
            cmd.Parameters.AddWithValue("$t", a.TakenAtTicks);
            cmd.Parameters.AddWithValue("$id", a.Id);
        }
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<(ThumbnailKey, long)>(limit);
        while (r.Read())
        {
            list.Add((new ThumbnailKey(
                r.GetInt64(0),
                Path.Combine(r.GetString(1), r.GetString(2)),
                r.GetInt64(3),
                r.GetInt64(4),
                r.IsDBNull(6) ? null : r.GetString(6)), r.GetInt64(5)));
        }
        return list;
    }

    public void SetThumbnailStates(IReadOnlyList<(long Id, ThumbnailState State)> updates)
    {
        if (updates.Count == 0) return;

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET thumb_state = $s WHERE id = $id;";
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        cmd.Prepare();
        foreach (var (id, state) in updates)
        {
            pS.Value = (int)state;
            pId.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public int CountPhotosByFormat(string format)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos WHERE is_deleted = 0 AND format = $f;";
        cmd.Parameters.AddWithValue("$f", format);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>把某种格式生成失败的缩略图重新标成待生成（比如刚装好解码器之后）。返回影响的行数。</summary>
    public int ResetFailedThumbnails(string format)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE photos SET thumb_state = 0 WHERE thumb_state = 2 AND format = $f;";
        cmd.Parameters.AddWithValue("$f", format);
        return cmd.ExecuteNonQuery();
    }

    public void ResetThumbnailStates()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE photos SET thumb_state = 0 WHERE thumb_state <> 0;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>网盘「仅在线」的照片数（不读内容、没有缩略图；诊断用）。</summary>
    public int CountOnlineOnly()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos WHERE is_deleted = 0 AND live_hidden = 0 AND online_only = 1;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public (int Pending, int Ready, int Failed) CountThumbnailStates()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(SUM(thumb_state = 0 AND online_only = 0), 0),
                   COALESCE(SUM(thumb_state = 1), 0),
                   COALESCE(SUM(thumb_state = 2), 0)
            FROM photos WHERE is_deleted = 0 AND live_hidden = 0;
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
    }

    /// <summary>
    /// 每条照片记录现在的缩略图缓存键（清理缓存用，见 <see cref="Thumbnails.ThumbnailCacheCleaner"/>）。
    /// 所有记录都算，包括最近删除、已消失的文件、实况的视频部分：只要记录还在，它的缩略图就留着。
    /// 缓存文件名不用路径，FullPath 留空。
    /// </summary>
    public Dictionary<long, ThumbnailKey> GetAllThumbnailKeys()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.file_size, p.mtime, e.recipe_hash
            FROM photos p LEFT JOIN edits e ON e.photo_id = p.id;
            """;
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<long, ThumbnailKey>();
        while (r.Read())
        {
            var id = r.GetInt64(0);
            map[id] = new ThumbnailKey(id, "", r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3));
        }
        return map;
    }

    // ---------------- 重复和相似照片 ----------------
    // 式样书 docs/design/duplicates.md。这里只存每张照片的分析结果；分组在内存里算（DuplicateFinder）。

    /// <summary>写 pHash 结果（粗哈希 + 细哈希）。NotComparable / Failed 时哈希存 NULL。</summary>
    public void SetPerceptualHashes(IReadOnlyList<(long Id, PhashState State, Duplicates.PerceptualHashResult Hash)> results)
    {
        if (results.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET phash = $h, phash_fine = $f, phash_state = $s WHERE id = $id;";
        var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
        var pF = cmd.Parameters.Add("$f", SqliteType.Blob);
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        cmd.Prepare();
        foreach (var (id, state, hash) in results)
        {
            pH.Value = state == PhashState.Ready ? unchecked((long)hash.Hash) : DBNull.Value;
            pF.Value = state == PhashState.Ready ? hash.Fine.ToBytes() : DBNull.Value;
            pS.Value = (int)state;
            pId.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// 写从缩略图算出的 pHash。只在照片还是那个样子时才写：文件大小、修改时间和编辑配方都和算哈希时的缩略图一致
    ///（算的过程中用户改了编辑、或者扫描发现文件变了，这个结果就作废，下次重算）。返回实际写了几条。
    /// </summary>
    public int SetPerceptualHashesForKeys(IReadOnlyList<(ThumbnailKey Key, PhashState State, Duplicates.PerceptualHashResult Hash)> results)
    {
        if (results.Count == 0) return 0;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE photos SET phash = $h, phash_fine = $f, phash_state = $s
            WHERE id = $id AND file_size = $size AND mtime = $mtime
              AND IFNULL((SELECT recipe_hash FROM edits WHERE photo_id = $id), '') = $rh;
            """;
        var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
        var pF = cmd.Parameters.Add("$f", SqliteType.Blob);
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
        var pMtime = cmd.Parameters.Add("$mtime", SqliteType.Integer);
        var pRh = cmd.Parameters.Add("$rh", SqliteType.Text);
        cmd.Prepare();
        int written = 0;
        foreach (var (key, state, hash) in results)
        {
            pH.Value = state == PhashState.Ready ? unchecked((long)hash.Hash) : DBNull.Value;
            pF.Value = state == PhashState.Ready ? hash.Fine.ToBytes() : DBNull.Value;
            pS.Value = (int)state;
            pId.Value = key.Id;
            pSize.Value = key.FileSize;
            pMtime.Value = key.MTimeTicks;
            pRh.Value = key.RecipeHash ?? "";
            written += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return written;
    }

    /// <summary>
    /// 缩略图已经有了、pHash 还没算的照片（不含视频和实况的视频），新照片优先，按 (taken_at, id) 翻页。
    /// </summary>
    public IReadOnlyList<(ThumbnailKey Key, long TakenAtTicks)> GetPhashPending((long TakenAtTicks, long Id)? after, int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, f.path, p.rel_path, p.file_size, p.mtime, p.taken_at,
                   (SELECT recipe_hash FROM edits e WHERE e.photo_id = p.id)
            FROM photos p INDEXED BY ix_photos_phash_pending
            JOIN folders f ON f.id = p.folder_id
            WHERE p.phash_state = 0 AND p.thumb_state = 1 AND p.is_deleted = 0
              AND p.live_hidden = 0 AND p.media_type = 0 AND p.trashed_at IS NULL AND p.online_only = 0
            {(after is null ? "" : "AND (p.taken_at < $t OR (p.taken_at = $t AND p.id < $id))")}
            ORDER BY p.taken_at DESC, p.id DESC
            LIMIT $n;
            """;
        if (after is { } a)
        {
            cmd.Parameters.AddWithValue("$t", a.TakenAtTicks);
            cmd.Parameters.AddWithValue("$id", a.Id);
        }
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<(ThumbnailKey, long)>(limit);
        while (r.Read())
            list.Add((new ThumbnailKey(r.GetInt64(0), Path.Combine(r.GetString(1), r.GetString(2)), r.GetInt64(3), r.GetInt64(4),
                r.IsDBNull(6) ? null : r.GetString(6)), r.GetInt64(5)));
        return list;
    }

    /// <summary>要算快速指纹的：大小和别的（时间线上的）照片或视频相同、还没算过的。</summary>
    public IReadOnlyList<(long Id, string FullPath, long FileSize)> GetFingerprintPending()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH live AS (SELECT id, folder_id, rel_path, file_size, content_fp, online_only FROM photos
                          WHERE is_deleted = 0 AND live_hidden = 0 AND trashed_at IS NULL)
            SELECT l.id, f.path, l.rel_path, l.file_size
            FROM live l JOIN folders f ON f.id = l.folder_id
            WHERE l.content_fp IS NULL AND l.online_only = 0
              AND l.file_size IN (SELECT file_size FROM live GROUP BY file_size HAVING COUNT(*) > 1)
            ORDER BY l.file_size, l.id;
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<(long, string, long)>();
        while (r.Read()) list.Add((r.GetInt64(0), Path.Combine(r.GetString(1), r.GetString(2)), r.GetInt64(3)));
        return list;
    }

    /// <summary>写快速指纹（头 / 中 / 尾各 64 KB 的 SHA-256）。</summary>
    public void SetContentFingerprints(IReadOnlyList<(long Id, byte[] Fingerprint)> results)
    {
        if (results.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET content_fp = $fp WHERE id = $id;";
        var pFp = cmd.Parameters.Add("$fp", SqliteType.Blob);
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        cmd.Prepare();
        foreach (var (id, fp) in results)
        {
            pFp.Value = fp;
            pId.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SetSharpness(IReadOnlyList<(long Id, double Value)> results)
    {
        if (results.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET sharpness = $v WHERE id = $id;";
        var pV = cmd.Parameters.Add("$v", SqliteType.Real);
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        cmd.Prepare();
        foreach (var (id, v) in results)
        {
            pV.Value = v;
            pId.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// 「不是重复」：把这些照片两两记下来（小的 id 在前），以后不再分到同一组。
    /// 返回这次新记下的对（原来就记过的不算），撤销时只删这些（<see cref="UnignoreDuplicates"/>）。
    /// </summary>
    public IReadOnlyList<(long A, long B)> IgnoreDuplicates(IReadOnlyCollection<long> ids)
    {
        var sorted = ids.Distinct().Order().ToArray();
        var added = new List<(long, long)>();
        if (sorted.Length < 2) return added;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO dup_ignored(photo_a, photo_b) VALUES ($a, $b);";
        var pA = cmd.Parameters.Add("$a", SqliteType.Integer);
        var pB = cmd.Parameters.Add("$b", SqliteType.Integer);
        cmd.Prepare();
        for (int i = 0; i < sorted.Length; i++)
            for (int j = i + 1; j < sorted.Length; j++)
            {
                pA.Value = sorted[i];
                pB.Value = sorted[j];
                if (cmd.ExecuteNonQuery() > 0) added.Add((sorted[i], sorted[j]));
            }
        tx.Commit();
        return added;
    }

    /// <summary>撤销「不是重复」：删掉这些照片对（<see cref="IgnoreDuplicates"/> 返回的）。</summary>
    public void UnignoreDuplicates(IReadOnlyCollection<(long A, long B)> pairs)
    {
        if (pairs.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM dup_ignored WHERE photo_a = $a AND photo_b = $b;";
        var pA = cmd.Parameters.Add("$a", SqliteType.Integer);
        var pB = cmd.Parameters.Add("$b", SqliteType.Integer);
        cmd.Prepare();
        foreach (var (a, b) in pairs)
        {
            pA.Value = Math.Min(a, b);
            pB.Value = Math.Max(a, b);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>所有「不是重复」的照片对（小的 id 在前）。</summary>
    public HashSet<(long A, long B)> GetIgnoredDuplicatePairs()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT photo_a, photo_b FROM dup_ignored;";
        using var r = cmd.ExecuteReader();
        var set = new HashSet<(long, long)>();
        while (r.Read()) set.Add((r.GetInt64(0), r.GetInt64(1)));
        return set;
    }

    /// <summary>设置 › 诊断「清除『不是重复』记录」。</summary>
    public void ClearIgnoredDuplicates()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM dup_ignored;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>设置 › 诊断「重新分析重复项」：清掉 pHash、快速指纹、清晰度，重新算。「不是重复」的记录保留。</summary>
    public void ResetDuplicateAnalysis()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE photos SET phash = NULL, phash_fine = NULL, phash_state = 0, content_fp = NULL, sharpness = NULL
            WHERE phash_state <> 0 OR content_fp IS NOT NULL OR sharpness IS NOT NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 参加重复分组的全部照片和视频：时间线上的（不含最近删除、已消失的文件、实况的视频部分）。
    /// 截屏在这里按 <see cref="Timeline.ScreenshotDetector"/> 判断好。
    /// <paramref name="ids"/> 不为 null 时只读这几张（对比视图用，顺序不保证）。
    /// </summary>
    public IReadOnlyList<Duplicates.DuplicateCandidate> GetDuplicateCandidates(IReadOnlyCollection<long>? ids = null)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        // id 是整数，直接拼进 IN (...)
        var only = ids is null ? "" : $" AND p.id IN ({(ids.Count == 0 ? "-1" : string.Join(",", ids))})";
        cmd.CommandText = $"""
            SELECT p.id, p.folder_id, f.path, p.rel_path, p.file_size, p.format, p.media_type,
                   p.taken_at, p.taken_at_source, p.width, p.height,
                   p.camera_make IS NOT NULL OR p.camera_model IS NOT NULL,
                   p.is_favorite, (SELECT recipe_hash FROM edits e WHERE e.photo_id = p.id),
                   (SELECT COUNT(*) FROM album_photos ap WHERE ap.photo_id = p.id),
                   p.indexed_at, p.phash_state, p.phash, p.content_fp, p.sharpness, p.phash_fine, p.orientation, p.mtime
            FROM photos p JOIN folders f ON f.id = p.folder_id
            WHERE p.is_deleted = 0 AND p.live_hidden = 0 AND p.trashed_at IS NULL{only};
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<Duplicates.DuplicateCandidate>();
        while (r.Read())
        {
            var rel = r.GetString(3);
            var format = r.GetString(5);
            var mediaType = (MediaType)r.GetInt32(6);
            int? w = r.IsDBNull(9) ? null : r.GetInt32(9);
            int? h = r.IsDBNull(10) ? null : r.GetInt32(10);
            bool hasCamera = r.GetInt64(11) != 0;
            var state = (PhashState)r.GetInt32(16);
            bool ready = state == PhashState.Ready && !r.IsDBNull(17) && !r.IsDBNull(20);
            // 宽高按 EXIF 方向转正（5–8 是转了 90°），和缩略图、pHash 的方向一致
            if (r.GetInt32(21) is >= 5 and <= 8) (w, h) = (h, w);
            list.Add(new Duplicates.DuplicateCandidate
            {
                Id = r.GetInt64(0),
                FolderId = r.GetInt64(1),
                FolderPath = r.GetString(2),
                RelativePath = rel,
                FileSize = r.GetInt64(4),
                Format = format,
                MediaType = mediaType,
                TakenAt = new DateTime(r.GetInt64(7)),
                TakenAtSource = (TakenAtSource)r.GetInt32(8),
                Width = w,
                Height = h,
                HasCamera = hasCamera,
                IsScreenshot = Timeline.ScreenshotDetector.IsScreenshot(rel, format, hasCamera, mediaType == MediaType.Video, w ?? 0, h ?? 0),
                IsFavorite = r.GetInt64(12) != 0,
                IsEdited = !r.IsDBNull(13),
                RecipeHash = r.IsDBNull(13) ? null : r.GetString(13),
                MTimeTicks = r.GetInt64(22),
                AlbumCount = r.GetInt32(14),
                IndexedAtTicks = r.GetInt64(15),
                // 哈希缺了（理论上不会）就当还没算
                PhashState = state == PhashState.Ready && !ready ? PhashState.Pending : state,
                Phash = ready ? unchecked((ulong)r.GetInt64(17)) : 0,
                PhashFine = ready ? Duplicates.FineHash.FromBytes((byte[])r.GetValue(20)) : default,
                ContentFingerprint = r.IsDBNull(18) ? null : (byte[])r.GetValue(18),
                Sharpness = r.IsDBNull(19) ? null : r.GetDouble(19),
            });
        }
        return list;
    }

    /// <summary>
    /// 合并一组重复：<paramref name="removeIds"/> 移到「最近删除」，它们的收藏和相簿关系转给 <paramref name="keepId"/>。
    /// 全部在一个事务里。返回撤销需要的记录。文件是否还在、「完全相同」的完整比较由调用方先做。
    /// </summary>
    public Duplicates.MergeUndo MergeDuplicates(long keepId, IReadOnlyCollection<long> removeIds, DateTime nowUtc)
    {
        var remove = removeIds.Distinct().ToList();
        if (remove.Count == 0) throw new ArgumentException(L("没有要移除的照片。"), nameof(removeIds));
        if (remove.Contains(keepId)) throw new ArgumentException(L("要保留的照片不能同时被移除。"), nameof(removeIds));

        using var conn = Open();
        using var tx = conn.BeginTransaction();
        SqliteCommand Cmd(string sql)
        {
            var c = conn.CreateCommand();
            c.Transaction = tx;
            c.CommandText = sql;
            return c;
        }

        bool keepWasFavorite;
        using (var cmd = Cmd("SELECT is_favorite FROM photos WHERE id = $id AND is_deleted = 0 AND trashed_at IS NULL;"))
        {
            cmd.Parameters.AddWithValue("$id", keepId);
            var v = cmd.ExecuteScalar() ?? throw new InvalidOperationException(L($"要保留的照片 {keepId} 已不在图库中。"));
            keepWasFavorite = Convert.ToInt64(v) != 0;
        }

        var ids = string.Join(",", remove);   // 都是 long，直接拼进 SQL 安全

        // 收藏：移走的里面有收藏过的，保留的那张就设成收藏
        bool anyFavorite;
        using (var cmd = Cmd($"SELECT EXISTS(SELECT 1 FROM photos WHERE id IN ({ids}) AND is_favorite = 1);"))
            anyFavorite = Convert.ToInt64(cmd.ExecuteScalar()) != 0;
        bool favoriteAdded = anyFavorite && !keepWasFavorite;
        if (favoriteAdded)
        {
            using var cmd = Cmd("UPDATE photos SET is_favorite = 1 WHERE id = $id;");
            cmd.Parameters.AddWithValue("$id", keepId);
            cmd.ExecuteNonQuery();
        }

        // 相簿：移走的在哪些相簿里、保留的那张不在，就把保留的加进去（added_at 用原来那张最早的，相簿里的位置不变）
        var albumsAdded = new List<long>();
        using (var cmd = Cmd($"""
            SELECT album_id, MIN(added_at) FROM album_photos
            WHERE photo_id IN ({ids})
              AND album_id NOT IN (SELECT album_id FROM album_photos WHERE photo_id = $keep)
            GROUP BY album_id ORDER BY album_id;
            """))
        {
            cmd.Parameters.AddWithValue("$keep", keepId);
            var rows = new List<(long, long)>();
            using (var r = cmd.ExecuteReader())
                while (r.Read()) rows.Add((r.GetInt64(0), r.GetInt64(1)));
            using var ins = Cmd("INSERT INTO album_photos(album_id, photo_id, added_at) VALUES ($a, $keep, $t);");
            var pA = ins.Parameters.Add("$a", SqliteType.Integer);
            var pT = ins.Parameters.Add("$t", SqliteType.Integer);
            ins.Parameters.AddWithValue("$keep", keepId);
            foreach (var (album, addedAt) in rows)
            {
                pA.Value = album;
                pT.Value = addedAt;
                ins.ExecuteNonQuery();
                albumsAdded.Add(album);
            }
        }

        // 移到最近删除（已经在里面的不算，撤销时也不动它们）
        var trashed = new List<long>();
        using (var cmd = Cmd($"UPDATE photos SET trashed_at = $now WHERE id IN ({ids}) AND trashed_at IS NULL AND is_deleted = 0 RETURNING id;"))
        {
            cmd.Parameters.AddWithValue("$now", nowUtc.Ticks);
            using var r = cmd.ExecuteReader();
            while (r.Read()) trashed.Add(r.GetInt64(0));
        }
        trashed.Sort();

        tx.Commit();
        return new Duplicates.MergeUndo(keepId, favoriteAdded, albumsAdded, trashed);
    }

    /// <summary>
    /// 撤销合并：恢复移走的照片，把保留那张的收藏和相簿改回去。
    /// 返回没能恢复的张数（已经从最近删除彻底删掉了）。
    /// </summary>
    public int UndoMerge(Duplicates.MergeUndo undo)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        int restored = 0;
        if (undo.TrashedIds.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"UPDATE photos SET trashed_at = NULL WHERE id IN ({string.Join(",", undo.TrashedIds)}) AND trashed_at IS NOT NULL;";
            restored = cmd.ExecuteNonQuery();
        }
        if (undo.FavoriteAddedToKeep)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE photos SET is_favorite = 0 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", undo.KeepId);
            cmd.ExecuteNonQuery();
        }
        if (undo.AlbumsAddedToKeep.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"DELETE FROM album_photos WHERE photo_id = $id AND album_id IN ({string.Join(",", undo.AlbumsAddedToKeep)});";
            cmd.Parameters.AddWithValue("$id", undo.KeepId);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return undo.TrashedIds.Count - restored;
    }

    public DuplicateAnalysisStats GetDuplicateAnalysisStats()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   IFNULL(SUM(phash_state = 1), 0), IFNULL(SUM(phash_state = 2), 0),
                   IFNULL(SUM(phash_state = 3), 0), IFNULL(SUM(phash_state = 0 AND thumb_state <> 2), 0),
                   COUNT(content_fp), COUNT(sharpness),
                   (SELECT COUNT(*) FROM dup_ignored)
            FROM photos
            WHERE is_deleted = 0 AND live_hidden = 0 AND trashed_at IS NULL AND media_type = 0;
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new DuplicateAnalysisStats(
            r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4),
            r.GetInt32(5), r.GetInt32(6), r.GetInt32(7));
    }

    // ---------------- 地图 ----------------

    /// <summary>
    /// 地图上的照片和视频：时间线上带位置的（不含最近删除、已消失的文件、实况的视频部分）。
    /// 返回 id、纬度、经度、拍摄时间（墙上时间 ticks）。式样书 docs/design/map.md。
    /// </summary>
    public IReadOnlyList<(long Id, double Latitude, double Longitude, long TakenAtTicks)> GetPhotoLocations()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, lat, lon, taken_at FROM photos
            WHERE is_deleted = 0 AND live_hidden = 0 AND trashed_at IS NULL
              AND lat IS NOT NULL AND lon IS NOT NULL
              AND lat BETWEEN -90 AND 90 AND lon BETWEEN -180 AND 180 AND NOT (lat = 0 AND lon = 0);
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<(long, double, double, long)>();
        while (r.Read()) list.Add((r.GetInt64(0), r.GetDouble(1), r.GetDouble(2), r.GetInt64(3)));
        return list;
    }

    // ---------------- 修改拍摄日期和位置 ----------------
    // 式样书 docs/design/date-location.md 3.1：taken_at / lat / lon 是生效的值，user_* 是用户改的值（扫描时优先）。

    /// <summary>几张照片现在的日期和位置（生效的值和用户值），撤销时原样写回（<see cref="RestoreDateLocation"/>）。</summary>
    public IReadOnlyList<DateLocationState> GetDateLocation(IEnumerable<long> ids)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, taken_at, taken_at_source, lat, lon, user_taken_at, user_lat, user_lon, user_loc_state, user_place
            FROM photos WHERE id = $id;
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var list = new List<DateLocationState>();
        foreach (var id in ids)
        {
            pId.Value = id;
            using var r = cmd.ExecuteReader();
            if (!r.Read()) continue;
            list.Add(new DateLocationState(r.GetInt64(0), r.GetInt64(1), (TakenAtSource)r.GetInt32(2),
                r.IsDBNull(3) ? null : r.GetDouble(3), r.IsDBNull(4) ? null : r.GetDouble(4),
                r.IsDBNull(5) ? null : r.GetInt64(5),
                r.IsDBNull(6) ? null : r.GetDouble(6), r.IsDBNull(7) ? null : r.GetDouble(7),
                (UserLocationState)r.GetInt32(8), r.IsDBNull(9) ? null : r.GetString(9)));
        }
        return list;
    }

    /// <summary>把 <see cref="GetDateLocation"/> 读出来的状态原样写回（撤销）。</summary>
    public void RestoreDateLocation(IReadOnlyList<DateLocationState> states)
    {
        if (states.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE photos SET taken_at = $t, taken_at_source = $src, lat = $lat, lon = $lon,
                user_taken_at = $ut, user_lat = $ulat, user_lon = $ulon, user_loc_state = $us, user_place = $up
            WHERE id = $id;
            """;
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pT = cmd.Parameters.Add("$t", SqliteType.Integer);
        var pSrc = cmd.Parameters.Add("$src", SqliteType.Integer);
        var pLat = cmd.Parameters.Add("$lat", SqliteType.Real);
        var pLon = cmd.Parameters.Add("$lon", SqliteType.Real);
        var pUt = cmd.Parameters.Add("$ut", SqliteType.Integer);
        var pULat = cmd.Parameters.Add("$ulat", SqliteType.Real);
        var pULon = cmd.Parameters.Add("$ulon", SqliteType.Real);
        var pUs = cmd.Parameters.Add("$us", SqliteType.Integer);
        var pUp = cmd.Parameters.Add("$up", SqliteType.Text);
        foreach (var s in states)
        {
            pId.Value = s.Id;
            pT.Value = s.TakenAtTicks;
            pSrc.Value = (int)s.TakenAtSource;
            pLat.Value = (object?)s.Latitude ?? DBNull.Value;
            pLon.Value = (object?)s.Longitude ?? DBNull.Value;
            pUt.Value = (object?)s.UserTakenAtTicks ?? DBNull.Value;
            pULat.Value = (object?)s.UserLatitude ?? DBNull.Value;
            pULon.Value = (object?)s.UserLongitude ?? DBNull.Value;
            pUs.Value = (int)s.UserLocation;
            pUp.Value = (object?)s.UserPlace ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>改拍摄时间（墙上时间）。</summary>
    public void SetUserTakenAt(IReadOnlyList<(long Id, DateTime TakenAt)> values)
    {
        if (values.Count == 0) return;
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"UPDATE photos SET user_taken_at = $t, taken_at = $t, taken_at_source = {(int)TakenAtSource.UserSet} WHERE id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pT = cmd.Parameters.Add("$t", SqliteType.Integer);
        foreach (var (id, t) in values)
        {
            pId.Value = id;
            pT.Value = t.Ticks;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>改位置；<paramref name="location"/> 为 null 表示删除位置（只在图库里，导出时也不写）。</summary>
    public void SetUserLocation(IEnumerable<long> ids, (double Latitude, double Longitude)? location)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE photos SET user_lat = $lat, user_lon = $lon, lat = $lat, lon = $lon, user_loc_state = $s, user_place = NULL WHERE id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        cmd.Parameters.AddWithValue("$lat", (object?)location?.Latitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lon", (object?)location?.Longitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$s", (int)(location is null ? UserLocationState.Removed : UserLocationState.Set));
        foreach (var id in ids)
        {
            pId.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---------------- 按时间补位置（docs/design/date-location.md 3.5） ----------------

    /// <summary>
    /// 补位置要用的两组照片：
    ///   · 要补的：没有位置、用户也没删过位置、有真正的拍摄时间（不是文件修改时间或文件名里的日期）、不是截屏、没被跳过；
    ///   · 参照：带位置（文件里的或用户设的，不含按时间补上的）、有真正的拍摄时间。
    /// 都不含最近删除和实况照片的视频部分。
    /// </summary>
    public (IReadOnlyList<Geo.LocationCandidate> Candidates, IReadOnlyList<Geo.LocationReference> References) GetLocationSuggestionInputs()
    {
        const string Common = """
            is_deleted = 0 AND live_hidden = 0 AND trashed_at IS NULL
            AND taken_at_source NOT IN (0, 6)
            """;
        using var conn = Open();
        var candidates = new List<Geo.LocationCandidate>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT id, taken_at, rel_path, format, (camera_make IS NOT NULL OR camera_model IS NOT NULL), media_type,
                       width, height
                FROM photos
                WHERE {Common} AND user_loc_state = 0
                  AND (lat IS NULL OR lon IS NULL OR (lat = 0 AND lon = 0))
                  AND id NOT IN (SELECT photo_id FROM loc_suggest_skipped);
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                bool screenshot = Timeline.ScreenshotDetector.IsScreenshot(r.GetString(2), r.GetString(3), r.GetInt64(4) != 0,
                    (MediaType)r.GetInt32(5) == MediaType.Video, r.IsDBNull(6) ? 0 : r.GetInt32(6), r.IsDBNull(7) ? 0 : r.GetInt32(7));
                if (!screenshot) candidates.Add(new Geo.LocationCandidate(r.GetInt64(0), r.GetInt64(1)));
            }
        }
        var references = new List<Geo.LocationReference>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT id, taken_at, lat, lon FROM photos
                WHERE {Common} AND user_loc_state IN (0, 1)
                  AND lat IS NOT NULL AND lon IS NOT NULL
                  AND lat BETWEEN -90 AND 90 AND lon BETWEEN -180 AND 180 AND NOT (lat = 0 AND lon = 0);
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) references.Add(new Geo.LocationReference(r.GetInt64(0), r.GetInt64(1), r.GetDouble(2), r.GetDouble(3)));
        }
        return (candidates, references);
    }

    /// <summary>补上建议的位置（记成「按时间补上的」，可以复原、撤销）。</summary>
    public void SetSuggestedLocations(IEnumerable<(long Id, double Latitude, double Longitude)> values)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"UPDATE photos SET user_lat = $lat, user_lon = $lon, lat = $lat, lon = $lon, user_loc_state = {(int)UserLocationState.Suggested}, user_place = NULL WHERE id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pLat = cmd.Parameters.Add("$lat", SqliteType.Real);
        var pLon = cmd.Parameters.Add("$lon", SqliteType.Real);
        foreach (var (id, lat, lon) in values)
        {
            (pId.Value, pLat.Value, pLon.Value) = (id, lat, lon);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>跳过这些照片的建议：以后不再提示（<paramref name="skip"/> = false 时取消跳过，撤销用）。</summary>
    public void SetLocationSuggestionsSkipped(IEnumerable<long> ids, bool skip)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = skip
            ? "INSERT OR IGNORE INTO loc_suggest_skipped(photo_id) SELECT id FROM photos WHERE id = $id;"
            : "DELETE FROM loc_suggest_skipped WHERE photo_id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        foreach (var id in ids)
        {
            pId.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// 复原：清掉用户改的日期 / 位置，并把这些照片标成「要重读元数据」（meta_rev = 0）。
    /// 返回它们的文件，调用方马上重读一遍（<c>LibraryScanner.ReadRecord</c> + <see cref="UpsertPhotos"/>）；
    /// 文件读不到时，下次扫描也会重读。
    /// </summary>
    public IReadOnlyList<(long Id, long FolderId, string FolderPath, string RelativePath, string Format)> ClearUserDateLocation(
        IEnumerable<long> ids, bool date, bool location)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var sets = new List<string> { "meta_rev = 0" };
        if (date) sets.Add("user_taken_at = NULL");
        if (location) sets.Add("user_lat = NULL, user_lon = NULL, user_loc_state = 0, user_place = NULL");
        cmd.CommandText = $"UPDATE photos SET {string.Join(", ", sets)} WHERE id = $id;";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        using var q = conn.CreateCommand();
        q.Transaction = tx;
        q.CommandText = "SELECT p.folder_id, f.path, p.rel_path, p.format FROM photos p JOIN folders f ON f.id = p.folder_id WHERE p.id = $id;";
        var qId = q.Parameters.Add("$id", SqliteType.Integer);
        var files = new List<(long, long, string, string, string)>();
        foreach (var id in ids)
        {
            pId.Value = id;
            cmd.ExecuteNonQuery();
            qId.Value = id;
            using var r = q.ExecuteReader();
            if (r.Read()) files.Add((id, r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        }
        tx.Commit();
        return files;
    }

    // ---------------- 文字识别 ----------------
    // 式样书 docs/design/ocr.md。

    /// <summary>
    /// 要识别的照片：时间线上的照片（不含视频、实况的视频、最近删除），还没识别过、或者用的不是 <paramref name="languages"/>。
    /// 没有相机信息的（截屏、下载的图片）排前面，然后新照片优先。
    /// </summary>
    public IReadOnlyList<(long Id, string FullPath, long FileSize, long MTimeTicks)> GetOcrPending(string languages, int limit)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, f.path, p.rel_path, p.file_size, p.mtime
            FROM photos p JOIN folders f ON f.id = p.folder_id
            LEFT JOIN ocr o ON o.photo_id = p.id
            WHERE p.is_deleted = 0 AND p.live_hidden = 0 AND p.trashed_at IS NULL AND p.media_type = 0 AND p.online_only = 0
              AND (o.photo_id IS NULL OR (o.state = 1 AND o.langs <> $langs))
            ORDER BY (p.camera_make IS NULL AND p.camera_model IS NULL) DESC, p.taken_at DESC, p.id DESC
            LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$langs", languages);
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<(long, string, long, long)>();
        while (r.Read()) list.Add((r.GetInt64(0), Path.Combine(r.GetString(1), r.GetString(2)), r.GetInt64(3), r.GetInt64(4)));
        return list;
    }

    /// <summary>
    /// 写一张照片的识别结果。只在照片还是识别时那个文件（大小、修改时间相同）时才写；返回是否写了。
    /// </summary>
    public bool SaveOcr(long photoId, long fileSize, long mtimeTicks, string languages, Ocr.OcrState state,
        string text, string? displayLanguage, IReadOnlyList<Ocr.OcrLine> lines, DateTime nowUtc)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ocr(photo_id, langs, text, display, lines, state, done_at)
            SELECT $id, $langs, $text, $display, $lines, $state, $now
            WHERE EXISTS(SELECT 1 FROM photos WHERE id = $id AND file_size = $size AND mtime = $mtime)
            ON CONFLICT(photo_id) DO UPDATE SET
                langs = excluded.langs, text = excluded.text, display = excluded.display,
                lines = excluded.lines, state = excluded.state, done_at = excluded.done_at;
            """;
        cmd.Parameters.AddWithValue("$id", photoId);
        cmd.Parameters.AddWithValue("$size", fileSize);
        cmd.Parameters.AddWithValue("$mtime", mtimeTicks);
        cmd.Parameters.AddWithValue("$langs", languages);
        cmd.Parameters.AddWithValue("$text", text);
        cmd.Parameters.AddWithValue("$display", (object?)displayLanguage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lines", lines.Count == 0 ? DBNull.Value : Ocr.OcrLinesJson.Serialize(lines));
        cmd.Parameters.AddWithValue("$state", (int)state);
        cmd.Parameters.AddWithValue("$now", nowUtc.Ticks);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>一张照片的识别结果；还没识别时为 null。</summary>
    public Ocr.OcrRecord? GetOcr(long photoId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT langs, text, display, lines, state FROM ocr WHERE photo_id = $id;";
        cmd.Parameters.AddWithValue("$id", photoId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new Ocr.OcrRecord(photoId, r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
            Ocr.OcrLinesJson.Parse(r.IsDBNull(3) ? null : r.GetString(3)), (Ocr.OcrState)r.GetInt32(4));
    }

    /// <summary>
    /// 照片里的文字包含 <paramref name="term"/> 的照片 id（搜索词先按识别结果的规则整理）。
    /// 3 个字以上走 FTS5 trigram 索引；1–2 个字 trigram 查不了，退回 LIKE。
    /// </summary>
    public HashSet<long> SearchOcr(string term)
    {
        var t = Ocr.OcrText.Normalize(term);
        var ids = new HashSet<long>();
        if (t.Length == 0) return ids;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        if (Ocr.OcrText.CodePoints(t) >= 3)
        {
            cmd.CommandText = "SELECT rowid FROM ocr_fts WHERE ocr_fts MATCH $q;";
            cmd.Parameters.AddWithValue("$q", "\"" + t.Replace("\"", "\"\"") + "\"");
        }
        else
        {
            cmd.CommandText = "SELECT photo_id FROM ocr WHERE text LIKE $q ESCAPE '!';";
            cmd.Parameters.AddWithValue("$q", "%" + t.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%");
        }
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    public Ocr.OcrStats GetOcrStats()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*), IFNULL(SUM(o.state = 1), 0), IFNULL(SUM(o.state = 1 AND o.text <> ''), 0), IFNULL(SUM(o.state = 2), 0)
            FROM photos p LEFT JOIN ocr o ON o.photo_id = p.id
            WHERE p.is_deleted = 0 AND p.live_hidden = 0 AND p.trashed_at IS NULL AND p.media_type = 0;
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new Ocr.OcrStats(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3));
    }

    /// <summary>设置 › 诊断「重新识别全部」。</summary>
    public void ResetOcr()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM ocr;";
        cmd.ExecuteNonQuery();
    }
}
