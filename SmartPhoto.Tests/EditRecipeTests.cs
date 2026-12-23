using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

public sealed class EditRecipeTests
{
    private static readonly EditRecipe Sample = new EditRecipe
    {
        Geometry = new GeometrySettings
        {
            QuarterTurns = 5, FlipHorizontal = true, Straighten = 3.14159,
            Crop = new CropRect { X = 0.1, Y = 0.2, Width = 0.5, Height = 0.6 },
        },
        Adjust = new Adjustments { Exposure = 0.3, Contrast = -2, Sharpness = 0.5 },
        Filter = new FilterSettings { Name = "vivid_warm", Intensity = 0.7 },
    }.Normalized();

    [Fact]
    public void Identity_SerializesToVersionOnly()
    {
        Assert.True(EditRecipe.Identity.IsIdentity);
        Assert.Equal("{\"v\":1}", EditRecipeJson.Serialize(EditRecipe.Identity));
    }

    [Fact]
    public void Normalized_ClampsWrapsAndRounds()
    {
        Assert.Equal(1, Sample.Geometry.QuarterTurns);
        Assert.Equal(-1, Sample.Adjust.Contrast);
        Assert.Equal(3.14, Sample.Geometry.Straighten);
        Assert.Equal(0, (new EditRecipe { KeyFrameMs = -5 }).Normalized().KeyFrameMs);
    }

    [Fact]
    public void Json_RoundTrips_WithVersionAndWithoutDefaults()
    {
        var json = EditRecipeJson.Serialize(Sample);
        Assert.StartsWith("{\"v\":1,", json);
        Assert.DoesNotContain("tint", json);
        Assert.DoesNotContain("brightness", json);
        Assert.DoesNotContain("keyFrameMs", json);
        Assert.Equal(Sample, EditRecipeJson.Parse(json));
    }

    [Fact]
    public void Hash_IsStable_AndChangesWithContent()
    {
        var json = EditRecipeJson.Serialize(Sample);
        Assert.Equal(16, EditRecipeJson.Hash(json).Length);
        Assert.Equal(EditRecipeJson.Hash(json), EditRecipeJson.Hash(EditRecipeJson.Serialize(EditRecipeJson.Parse(json))));
        var tweaked = Sample with { Adjust = Sample.Adjust with { Exposure = 0.31 } };
        Assert.NotEqual(EditRecipeJson.Hash(json), EditRecipeJson.Hash(EditRecipeJson.Serialize(tweaked.Normalized())));
    }

    [Fact]
    public void NewerVersion_IsRejected()
    {
        Assert.Throws<NotSupportedException>(() => EditRecipeJson.Parse("{\"v\":99,\"adjust\":{\"exposure\":0.5}}"));
        Assert.Throws<FormatException>(() => EditRecipeJson.Parse("{\"v\":0}"));
    }

    [Fact]
    public void MissingSections_AndUnknownFilter_UseDefaults()
    {
        var partial = EditRecipeJson.Parse("{\"v\":1,\"adjust\":{\"exposure\":0.5}}");
        Assert.Equal(0.5, partial.Adjust.Exposure);
        Assert.True(partial.Geometry.IsIdentity);
        Assert.True(partial.Filter.IsIdentity);
        Assert.Null(partial.KeyFrameMs);   // 加这个字段之前的配方 = 用原照片
        Assert.True(EditRecipeJson.Parse("{\"v\":1,\"filter\":{\"name\":\"nosuch\",\"intensity\":1}}").IsIdentity);
    }

    [Fact]
    public void KeyFrame_IsAnEdit_AndRoundTrips()
    {
        var kf = new EditRecipe { KeyFrameMs = 1500 }.Normalized();
        Assert.False(kf.IsIdentity);
        var json = EditRecipeJson.Serialize(kf);
        Assert.Equal("{\"v\":1,\"keyFrameMs\":1500}", json);
        Assert.Equal(1500, EditRecipeJson.Parse(json).KeyFrameMs);
        Assert.NotEqual(EditRecipeJson.Hash(json), EditRecipeJson.Hash(EditRecipeJson.Serialize(kf with { KeyFrameMs = 1600 })));
        Assert.Equal(800, (Sample with { KeyFrameMs = 800 }).Normalized().KeyFrameMs);
    }

    [Fact]
    public void CropRect_RotatesAndFlips()
    {
        var c = new CropRect { X = 0.1, Y = 0.2, Width = 0.3, Height = 0.4 };
        var r = c.RotatedClockwise();
        Assert.Equal(0.4, r.X, 9);
        Assert.Equal(0.1, r.Y, 9);
        Assert.Equal((0.4, 0.3), (r.Width, r.Height));

        var back = c.RotatedClockwise().RotatedClockwise().RotatedClockwise().RotatedClockwise();
        Assert.Equal(c.X, back.X, 9);
        Assert.Equal(c.Y, back.Y, 9);

        Assert.Equal(0.6, c.FlippedHorizontally().X, 9);
    }

    [Fact]
    public void CropRect_Normalized_StaysInsideAndAboveMinimum()
    {
        var n = new CropRect { X = 0.9, Y = -0.5, Width = 0.5, Height = 0.001 }.Normalized();
        Assert.InRange(n.X + n.Width, 0, 1);
        Assert.Equal(0, n.Y);
        Assert.Equal(CropRect.MinSize, n.Height);
        Assert.Same(CropRect.Full, new CropRect().Normalized());
    }

    [Fact]
    public void FilterIds_AreKnown()
    {
        Assert.All(Filters.All, f => Assert.True(Filters.IsKnown(f.Id)));
        Assert.Equal(Filters.All.Length, Filters.All.Select(f => f.Id).Distinct().Count());
    }
}

/// <summary>配方存库、复原、缩略图缓存键。</summary>
public sealed class EditStorageTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _photoId;

    public EditStorageTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        var folder = _db.AddFolder(_dir.File("lib"));
        _db.UpsertPhotos([new PhotoFileRecord(folder.Id, "IMG_0001.JPG", 100, DateTime.UtcNow, "jpg",
            PhotoMetadataReader.Fallback(DateTime.UtcNow), PhotoMetadataReader.Revision)]);
        _photoId = TimelineIndex.Load(_db).Photos[0].Id;
        SetThumbReady();
    }

    public void Dispose() => _dir.Dispose();

    private static readonly EditRecipe Recipe = new EditRecipe
    {
        Adjust = new Adjustments { Exposure = 0.3 },
        Filter = new FilterSettings { Name = "mono", Intensity = 1 },
    }.Normalized();

    private long Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void SetThumbReady() => Scalar($"UPDATE photos SET thumb_state = 1 WHERE id = {_photoId}; SELECT 0;");
    private long ThumbState() => Scalar($"SELECT thumb_state FROM photos WHERE id = {_photoId}");
    private ThumbnailKey Key() { var t = TimelineIndex.Load(_db); return t.GetThumbnailKey(t.IndexOf(_photoId)); }

    [Fact]
    public void Save_StoresVersionedRecipe_AndResetsThumbnail()
    {
        var hash = _db.SaveEdit(_photoId, Recipe);
        Assert.Equal(EditRecipeJson.Hash(EditRecipeJson.Serialize(Recipe)), hash);
        Assert.Equal(Recipe, _db.GetEdit(_photoId));
        Assert.Equal(1, Scalar($"SELECT version FROM edits WHERE photo_id = {_photoId}"));
        Assert.Equal(0, ThumbState());
        Assert.Equal(1, _db.CountEdits());
    }

    [Fact]
    public void Timeline_AndPendingThumbnails_CarryRecipeHash()
    {
        var before = Key();
        var hash = _db.SaveEdit(_photoId, Recipe);
        var after = Key();
        Assert.Null(before.RecipeHash);
        Assert.Equal(hash, after.RecipeHash);
        Assert.NotEqual(before, after);
        Assert.True(TimelineIndex.Load(_db).Photos[0].IsEdited);
        Assert.Contains(_db.GetPendingThumbnails(null, 100), p => p.Key.Id == _photoId && p.Key.RecipeHash == hash);
    }

    [Fact]
    public async Task ThumbnailCachePath_ContainsRecipeHash()
    {
        await using var thumbs = new ThumbnailService(_db, new NullEncoder(), _dir.File("thumbs"), workerCount: 1);
        var plain = thumbs.GetCachePath(Key());
        var hash = _db.SaveEdit(_photoId, Recipe)!;
        var edited = thumbs.GetCachePath(Key());
        Assert.NotEqual(plain, edited);
        Assert.Contains(hash, Path.GetFileName(edited));
        Assert.DoesNotContain(hash, Path.GetFileName(plain));
    }

    [Fact]
    public void SavingAgain_OverwritesSameRow()
    {
        var h1 = _db.SaveEdit(_photoId, Recipe);
        var h2 = _db.SaveEdit(_photoId, Recipe with { Adjust = Recipe.Adjust with { Exposure = -0.5 } });
        Assert.NotEqual(h1, h2);
        Assert.Equal(1, _db.CountEdits());
    }

    [Fact]
    public void SavingIdentity_Reverts_AndOriginalThumbnailKeyComesBack()
    {
        var original = Key();
        _db.SaveEdit(_photoId, Recipe);
        SetThumbReady();
        Assert.Null(_db.SaveEdit(_photoId, EditRecipe.Identity));
        Assert.Null(_db.GetEdit(_photoId));
        Assert.Equal(0, _db.CountEdits());
        Assert.Equal(0, ThumbState());
        Assert.Equal(original, Key());   // 直接命中原来的缓存文件
    }

    [Fact]
    public void KeyFrameOnly_IsStored()
    {
        Assert.NotNull(_db.SaveEdit(_photoId, new EditRecipe { KeyFrameMs = 1200 }));
        Assert.Equal(1200, _db.GetEdit(_photoId)?.KeyFrameMs);
    }

    [Fact]
    public void RecipeFromNewerProgram_Throws_SoCallersNeverOverwriteIt()
    {
        Scalar($"INSERT INTO edits VALUES ({_photoId}, 99, '{{\"v\":99}}', 'x', 0); SELECT 0;");
        Assert.Throws<NotSupportedException>(() => _db.GetEdit(_photoId));
    }

    private sealed class NullEncoder : IThumbnailEncoder
    {
        public Task<(int Width, int Height)> CreateThumbnailAsync(string sourcePath, string destinationPath, int targetShortSide,
            int maxLongSide, EditRecipe? recipe, string? liveVideoPath, CancellationToken ct) => Task.FromResult((0, 0));
    }
}
