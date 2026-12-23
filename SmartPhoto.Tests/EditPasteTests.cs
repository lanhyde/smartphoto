using Microsoft.Data.Sqlite;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>拷贝编辑 / 粘贴编辑（docs/design/copy-paste-edits.md）。</summary>
public sealed class EditPasteTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;

    public EditPasteTests()
    {
        foreach (var n in new[] { "A", "B", "C" }) _dir.Write($@"lib\{n}.JPG", JunkJpeg);
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(_dir.File("lib"));
    }

    public void Dispose() => _dir.Dispose();

    private async Task<(long A, long B, long C)> ScanAsync()
    {
        await new LibraryScanner(_db).ScanAsync();
        var s = _db.LoadSidecarStates(_db.GetFolders()[0].Id);
        return (s["A.JPG"].Id, s["B.JPG"].Id, s["C.JPG"].Id);
    }

    private static readonly EditRecipe Look = new()
    {
        Adjust = new Adjustments { Exposure = 0.5, Warmth = 0.2 },
        Filter = new FilterSettings { Name = "vivid", Intensity = 0.7 },
        Geometry = new GeometrySettings { QuarterTurns = 1 },   // 不会被粘过去
        KeyFrameMs = 500,                                       // 不会被粘过去
    };

    private static readonly EditRecipe Cropped = new()
    {
        Geometry = new GeometrySettings { Straighten = 3, Crop = new CropRect { X = 0.1, Y = 0.1, Width = 0.5, Height = 0.5 } },
        Adjust = new Adjustments { Contrast = -0.3 },
        KeyFrameMs = 1200,
    };

    [Fact]
    public void WithLookOf_TakesAdjustAndFilter_KeepsGeometryAndKeyFrame()
    {
        var r = Cropped.WithLookOf(Look);
        Assert.Equal(Look.Adjust, r.Adjust);
        Assert.Equal(Look.Filter, r.Filter);
        Assert.Equal(Cropped.Geometry, r.Geometry);
        Assert.Equal(1200, r.KeyFrameMs);

        var plain = Cropped.WithLookOf(EditRecipe.Identity);   // 套上"不处理"：只去掉调节和滤镜
        Assert.True(plain.Adjust.IsIdentity);
        Assert.Equal(Cropped.Geometry, plain.Geometry);
    }

    [Fact]
    public void HasLook()
    {
        Assert.True(Look.HasLook);
        Assert.False(new EditRecipe { Geometry = new GeometrySettings { QuarterTurns = 2 } }.HasLook);
        Assert.False(EditRecipe.Identity.HasLook);
    }

    [Fact]
    public async Task Apply_ToUneditedAndEdited_ThenUndo()
    {
        var (a, b, c) = await ScanAsync();
        _db.SaveEdit(b, Cropped);

        var result = EditPaste.Apply(_db, [a, b], Look);
        Assert.Equal(2, result.Applied.Count);
        Assert.Equal(0, result.Skipped);

        var ra = _db.GetEdit(a)!;
        Assert.Equal(0.5, ra.Adjust.Exposure);
        Assert.Equal("vivid", ra.Filter.Name);
        Assert.Equal(0, ra.Geometry.QuarterTurns);
        Assert.Null(ra.KeyFrameMs);

        var rb = _db.GetEdit(b)!;
        Assert.Equal(0.5, rb.Adjust.Exposure);
        Assert.Equal(0, rb.Adjust.Contrast);   // 原来的调节整份换掉
        Assert.Equal(Cropped.Geometry.Normalized(), rb.Geometry);
        Assert.Equal(1200, rb.KeyFrameMs);
        Assert.Null(_db.GetEdit(c));

        EditPaste.Undo(_db, result);
        Assert.Null(_db.GetEdit(a));
        Assert.Equal(Cropped.Normalized(), _db.GetEdit(b));
    }

    [Fact]
    public async Task Apply_SameAgain_ChangesNothing()
    {
        var (a, _, _) = await ScanAsync();
        EditPaste.Apply(_db, [a], Look);
        Assert.Empty(EditPaste.Apply(_db, [a], Look).Applied);
    }

    [Fact]
    public async Task Apply_SkipsRecipesFromNewerVersions()
    {
        var (a, b, _) = await ScanAsync();
        _db.SaveEdit(a, Cropped);
        using (var conn = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE edits SET recipe_json = '{{\"v\":99}}', version = 99 WHERE photo_id = {a};";
            cmd.ExecuteNonQuery();
        }

        var result = EditPaste.Apply(_db, [a, b], Look);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(b, Assert.Single(result.Applied).Id);
        Assert.Throws<NotSupportedException>(() => _db.GetEdit(a));   // 没被覆盖
    }
}
