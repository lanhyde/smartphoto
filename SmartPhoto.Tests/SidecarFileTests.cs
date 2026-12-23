using SmartPhoto.Core;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>照片旁边的 sidecar（docs/design/sidecar.md 第 2 节）：格式往返、版本、坏文件、写和删。</summary>
public sealed class SidecarFileTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private static readonly DateTime Updated = new(2026, 11, 29, 5, 12, 0, DateTimeKind.Utc);

    private static readonly EditRecipe Recipe = new()
    {
        KeyFrameMs = 1200,
        Geometry = new GeometrySettings { QuarterTurns = 1, Crop = new CropRect { X = 0.1, Y = 0.2, Width = 0.5, Height = 0.6 } },
        Adjust = new Adjustments { Exposure = 0.3, Warmth = -0.2 },
    };

    public static TheoryData<SidecarData> RoundTripCases => new()
    {
        new SidecarData(Updated, Favorite: true),
        new SidecarData(Updated, TakenAt: new DateTime(2019, 6, 2, 22, 12, 33)),
        new SidecarData(Updated, TakenAt: new DateTime(2019, 6, 2, 22, 12, 33, 250)),
        new SidecarData(Updated, Location: new SidecarLocation(UserLocationState.Set, 35.7796, 139.9036)),
        new SidecarData(Updated, Location: new SidecarLocation(UserLocationState.Suggested, -33.856812, 151.215307)),
        new SidecarData(Updated, Location: new SidecarLocation(UserLocationState.Removed)),
        new SidecarData(Updated, Edit: Recipe),
        new SidecarData(Updated, true, new DateTime(1998, 8, 1, 12, 34, 56), new SidecarLocation(UserLocationState.Set, 41.8902, -12.4922), Recipe),
    };

    [Theory]
    [MemberData(nameof(RoundTripCases))]
    public void RoundTrips(SidecarData data)
    {
        var (status, back) = SidecarFile.Parse(SidecarFile.Serialize(data));
        Assert.Equal(SidecarReadStatus.Ok, status);
        Assert.NotNull(back);
        Assert.Equal(data.UpdatedAtUtc, back.UpdatedAtUtc);
        Assert.True(data.SameContent(back));
        Assert.Equal(DateTimeKind.Unspecified, back.TakenAt?.Kind ?? DateTimeKind.Unspecified);
    }

    [Fact]
    public void Serialize_OmitsWhatIsNotSet()
    {
        var json = SidecarFile.Serialize(new SidecarData(Updated, Favorite: true));
        Assert.Contains("\"favorite\": true", json);
        Assert.DoesNotContain("takenAt", json);
        Assert.DoesNotContain("location", json);
        Assert.DoesNotContain("edit", json);
        Assert.Contains("\"updatedAt\": \"2026-11-29T05:12:00.0000000Z\"", json);
    }

    [Fact]
    public void IsEmpty_IdentityEditCountsAsNothing()
    {
        Assert.True(new SidecarData(Updated).IsEmpty);
        Assert.True(new SidecarData(Updated, Edit: EditRecipe.Identity).IsEmpty);
        Assert.False(new SidecarData(Updated, Location: new SidecarLocation(UserLocationState.Removed)).IsEmpty);
    }

    [Theory]
    [InlineData("""{"app":"SmartPhoto","v":2,"updatedAt":"2026-11-29T05:12:00Z"}""")]
    [InlineData("""{"app":"SmartPhoto","v":1,"updatedAt":"2026-11-29T05:12:00Z","edit":{"v":99}}""")]
    public void NewerVersions_AreTooNew(string json) => Assert.Equal(SidecarReadStatus.TooNew, SidecarFile.Parse(json).Status);

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"app":"Other","v":1,"updatedAt":"2026-11-29T05:12:00Z"}""")]
    [InlineData("""{"app":"SmartPhoto","v":1}""")]
    [InlineData("""{"app":"SmartPhoto","v":1,"updatedAt":"2026-11-29T05:12:00Z","takenAt":"yesterday"}""")]
    [InlineData("""{"app":"SmartPhoto","v":1,"updatedAt":"2026-11-29T05:12:00Z","location":{"lat":95,"lon":0}}""")]
    public void BadFiles_AreInvalid(string json) => Assert.Equal(SidecarReadStatus.Invalid, SidecarFile.Parse(json).Status);

    [Fact]
    public void Names()
    {
        Assert.Equal(@"C:\p\IMG_1234.JPG.smartphoto.json", SidecarFile.PathFor(@"C:\p\IMG_1234.JPG"));
        Assert.Equal(@"C:\p\IMG_1234.JPG", SidecarFile.PhotoPathOf(@"C:\p\IMG_1234.JPG.smartphoto.json"));
        Assert.True(SidecarFile.IsSidecarName("IMG_1234.JPG.SmartPhoto.JSON"));
        Assert.False(SidecarFile.IsSidecarName(".smartphoto.json"));
        Assert.False(SidecarFile.IsSidecarName("IMG_1234.json"));
    }

    [Fact]
    public void TryWrite_WritesThenDeletesWhenEmpty()
    {
        var photo = _dir.Write("IMG_1.JPG", [0xFF, 0xD8, 0xFF, 0xD9]);
        var data = new SidecarData(Updated, Favorite: true);

        Assert.True(SidecarFile.TryWrite(photo, data, out var mtime));
        var path = SidecarFile.PathFor(photo);
        Assert.Equal(File.GetLastWriteTimeUtc(path).Ticks, mtime);
        Assert.False(File.Exists(path + ".tmp"));
        var (status, back) = SidecarFile.Read(path);
        Assert.Equal(SidecarReadStatus.Ok, status);
        Assert.True(back!.Favorite);
        Assert.Equal([0xFF, 0xD8, 0xFF, 0xD9], File.ReadAllBytes(photo));   // 原图不动

        Assert.True(SidecarFile.TryWrite(photo, new SidecarData(Updated), out mtime));
        Assert.Null(mtime);
        Assert.False(File.Exists(path));
        Assert.True(SidecarFile.TryWrite(photo, null, out _));   // 本来就没有：也算成功
    }

    [Theory]
    [InlineData("""{"app":"SmartPhoto","v":2,"updatedAt":"2026-11-29T05:12:00Z"}""")]
    [InlineData("hand-written notes")]
    public void TryWrite_LeavesNewerOrForeignFilesAlone(string existing)
    {
        var photo = _dir.Write("IMG_2.JPG", [0xFF, 0xD8, 0xFF, 0xD9]);
        var path = SidecarFile.PathFor(photo);
        File.WriteAllText(path, existing);

        Assert.False(SidecarFile.TryWrite(photo, new SidecarData(Updated, Favorite: true), out _));
        Assert.False(SidecarFile.TryWrite(photo, null, out _));
        Assert.Equal(existing, File.ReadAllText(path));
    }

    [Fact]
    public void Read_MissingFile() => Assert.Equal(SidecarReadStatus.Missing, SidecarFile.Read(_dir.File("nope.smartphoto.json")).Status);
}
