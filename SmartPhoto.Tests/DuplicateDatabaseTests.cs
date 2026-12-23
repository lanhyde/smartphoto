using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>数据库 v9：pHash、快速指纹、清晰度的存取和作废规则（式样书 docs/design/duplicates.md 5.3），「不是重复」。</summary>
public sealed class DuplicateDatabaseTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    public DuplicateDatabaseTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
        Upsert("a.jpg", 100, s_mtime);
        Upsert("b.jpg", 200, s_mtime);
        Upsert("c.jpg", 300, s_mtime);
    }

    public void Dispose() => _dir.Dispose();

    private void Upsert(string rel, long size, DateTime mtime) =>
        _db.UpsertPhotos([new PhotoFileRecord(_folder, rel, size, mtime, "jpg",
            new PhotoMetadata { TakenAt = new DateTime(2026, 5, 1, 12, 0, 0), TakenAtSource = TakenAtSource.ExifOriginal, Width = 400, Height = 300 }, 1)]);

    private long IdOf(string rel) => (long)Query($"SELECT id FROM photos WHERE rel_path = '{rel}'")!;

    private object? Query(string sql)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    private (long? Phash, long State, byte[]? Fp, double? Sharp) Row(string rel)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT phash, phash_state, content_fp, sharpness FROM photos WHERE rel_path = '{rel}'";
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.IsDBNull(0) ? null : r.GetInt64(0), r.GetInt64(1),
                r.IsDBNull(2) ? null : (byte[])r.GetValue(2), r.IsDBNull(3) ? null : r.GetDouble(3));
    }

    /// <summary>给 a.jpg 写满三样分析结果。</summary>
    private long Analyze(string rel = "a.jpg")
    {
        long id = IdOf(rel);
        _db.SetPerceptualHashes([(id, PhashState.Ready, 0xF000_0000_0000_0002UL)]);
        _db.SetContentFingerprints([(id, [1, 2, 3])]);
        _db.SetSharpness([(id, 123.5)]);
        return id;
    }

    [Fact]
    public void Results_RoundTrip_IncludingHighBit()
    {
        long id = Analyze();
        var r = Row("a.jpg");
        Assert.Equal(0xF000_0000_0000_0002UL, unchecked((ulong)r.Phash!.Value));
        Assert.Equal((long)PhashState.Ready, r.State);
        Assert.Equal(new byte[] { 1, 2, 3 }, r.Fp);
        Assert.Equal(123.5, r.Sharp);

        // 不可比较 / 失败：哈希存 NULL
        _db.SetPerceptualHashes([(id, PhashState.NotComparable, 0xFFUL)]);
        Assert.Null(Row("a.jpg").Phash);
        Assert.Equal((long)PhashState.NotComparable, Row("a.jpg").State);
    }

    [Fact]
    public void Rescan_UnchangedFile_KeepsResults()
    {
        Analyze();
        Upsert("a.jpg", 100, s_mtime);   // 大小和修改时间都没变（比如读取逻辑升级后重读元数据）
        var r = Row("a.jpg");
        Assert.NotNull(r.Phash);
        Assert.NotNull(r.Fp);
        Assert.NotNull(r.Sharp);
    }

    [Theory]
    [InlineData(101, 0)]    // 大小变了
    [InlineData(100, 1)]    // 修改时间变了
    public void Rescan_ChangedFile_ClearsResults(long size, int addSeconds)
    {
        Analyze("a.jpg");
        Analyze("b.jpg");
        Upsert("a.jpg", size, s_mtime.AddSeconds(addSeconds));
        Assert.Equal((null, (long)PhashState.Pending, null, null), Row("a.jpg"));
        Assert.Equal((long)PhashState.Ready, Row("b.jpg").State);   // 别的照片不受影响
    }

    [Fact]
    public void Edit_ClearsPhashAndSharpness_KeepsFingerprint()
    {
        long id = Analyze();
        _db.SaveEdit(id, new EditRecipe { Geometry = new GeometrySettings { QuarterTurns = 1 } });
        var r = Row("a.jpg");
        Assert.Null(r.Phash);
        Assert.Equal((long)PhashState.Pending, r.State);
        Assert.Null(r.Sharp);
        Assert.NotNull(r.Fp);   // 文件没变，快速指纹还对

        // 复原也是：缩略图变回原图的样子，pHash 要重算
        _db.SetPerceptualHashes([(id, PhashState.Ready, 42UL)]);
        _db.DeleteEdit(id);
        Assert.Equal((long)PhashState.Pending, Row("a.jpg").State);

        // 没有配方时「复原」什么都不做
        _db.SetPerceptualHashes([(id, PhashState.Ready, 42UL)]);
        _db.DeleteEdit(id);
        Assert.Equal((long)PhashState.Ready, Row("a.jpg").State);
    }

    [Fact]
    public void ClearingThumbnailCache_KeepsPhash()
    {
        Analyze();
        _db.ResetThumbnailStates();
        Assert.Equal((long)PhashState.Ready, Row("a.jpg").State);
    }

    [Fact]
    public void IgnoredPairs_Undo_RemovesOnlyThePairsThatActionAdded()
    {
        long a = IdOf("a.jpg"), b = IdOf("b.jpg"), c = IdOf("c.jpg");
        Assert.Equal([(a, b)], _db.IgnoreDuplicates([b, a]));
        var added = _db.IgnoreDuplicates([a, b, c]);   // (a, b) 原来就有
        Assert.Equal(new HashSet<(long, long)> { (a, c), (b, c) }, added.ToHashSet());

        _db.UnignoreDuplicates(added);                  // 撤销后一次：前一次记的还在
        Assert.Equal(new HashSet<(long, long)> { (a, b) }, _db.GetIgnoredDuplicatePairs());
        _db.UnignoreDuplicates([(b, a)]);               // 顺序反了也行
        Assert.Empty(_db.GetIgnoredDuplicatePairs());
        Assert.Empty(_db.IgnoreDuplicates([a]));
    }

    [Fact]
    public void IgnoredPairs_AllPairsSmallIdFirst_AndCascadeOnDelete()
    {
        long a = IdOf("a.jpg"), b = IdOf("b.jpg"), c = IdOf("c.jpg");
        _db.IgnoreDuplicates([c, a, b, a]);
        Assert.Equal(new HashSet<(long, long)> { (a, b), (a, c), (b, c) }, _db.GetIgnoredDuplicatePairs());

        _db.IgnoreDuplicates([b, a]);   // 已经有了：不报错、不重复
        Assert.Equal(3, _db.GetIgnoredDuplicatePairs().Count);

        _db.DeletePhotoRecords([b]);    // 回收站到期、彻底删除
        Assert.Equal(new HashSet<(long, long)> { (a, c) }, _db.GetIgnoredDuplicatePairs());

        _db.ClearIgnoredDuplicates();
        Assert.Empty(_db.GetIgnoredDuplicatePairs());
    }

    [Fact]
    public void ResetAnalysis_ClearsResults_KeepsIgnored()
    {
        Analyze("a.jpg");
        Analyze("b.jpg");
        _db.IgnoreDuplicates([IdOf("a.jpg"), IdOf("b.jpg")]);
        _db.ResetDuplicateAnalysis();
        Assert.Equal((null, (long)PhashState.Pending, null, null), Row("a.jpg"));
        Assert.Equal((null, (long)PhashState.Pending, null, null), Row("b.jpg"));
        Assert.Single(_db.GetIgnoredDuplicatePairs());
    }

    [Fact]
    public void Stats_CountTimelinePhotosOnly()
    {
        long a = IdOf("a.jpg"), b = IdOf("b.jpg"), c = IdOf("c.jpg");
        _db.SetPerceptualHashes([(a, PhashState.Ready, 1UL), (b, PhashState.NotComparable, 0UL)]);
        _db.SetContentFingerprints([(a, [9])]);
        _db.SetSharpness([(a, 1.0)]);
        _db.IgnoreDuplicates([a, b]);
        _db.TrashPhotos([c], DateTime.UtcNow);   // 最近删除里的不算
        Assert.Equal(new DuplicateAnalysisStats(2, 1, 1, 0, 0, 1, 1, 1), _db.GetDuplicateAnalysisStats());
    }
}
