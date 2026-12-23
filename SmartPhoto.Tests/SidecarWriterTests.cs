using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>后台写 sidecar（docs/design/sidecar.md 3.1）：写、删、写不进去时保持待写、不碰别人的文件、开关。</summary>
public sealed class SidecarWriterTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly SidecarWriter _writer;
    private readonly List<string> _log = [];

    public SidecarWriterTests()
    {
        _dir.Write(@"lib\A.JPG", JunkJpeg);
        _dir.Write(@"lib\B.JPG", JunkJpeg);
        _db = new LibraryDatabase(_dir.File("library.db"));
        _db.AddFolder(_dir.File("lib"));
        _writer = new SidecarWriter(_db, (m, _) => _log.Add(m));
    }

    public void Dispose()
    {
        _writer.Dispose();
        // 只读的 sidecar 去掉只读才删得掉；SQLite 的 -shm / -wal 可能在列出之后就没了
        foreach (var f in Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories))
            try { File.SetAttributes(f, FileAttributes.Normal); } catch (FileNotFoundException) { }
        _dir.Dispose();
    }

    private string SidecarOf(string name) => SidecarFile.PathFor(_dir.File($@"lib\{name}"));

    private async Task<(long A, long B)> ScanAsync()
    {
        await new LibraryScanner(_db).ScanAsync();
        var states = _db.LoadSidecarStates(_db.GetFolders()[0].Id);
        return (states["A.JPG"].Id, states["B.JPG"].Id);
    }

    [Fact]
    public async Task WritesPending_ThenDeletesWhenNothingLeft()
    {
        var (a, _) = await ScanAsync();
        _db.SetFavorite(a, true);

        Assert.Equal(1, _writer.FlushOnce());
        Assert.True(SidecarFile.Read(SidecarOf("A.JPG")).Data!.Favorite);
        Assert.False(File.Exists(SidecarOf("B.JPG")));
        Assert.Equal((0, 1), _db.CountSidecars());
        Assert.Equal(0, _writer.FlushOnce());   // 没有新的待写

        _db.SetFavorite(a, false);
        Assert.Equal(1, _writer.FlushOnce());
        Assert.False(File.Exists(SidecarOf("A.JPG")));
        Assert.Equal((0, 0), _db.CountSidecars());
    }

    [Fact]
    public async Task ManyChanges_OneWrite()
    {
        var (a, _) = await ScanAsync();
        _db.SetFavorite(a, true);
        _db.SetUserTakenAt([(a, new DateTime(2001, 1, 1))]);
        _db.SetUserLocation([a], (1.0, 2.0));
        Assert.Equal(1, _writer.FlushOnce());
        var d = SidecarFile.Read(SidecarOf("A.JPG")).Data!;
        Assert.Equal(new DateTime(2001, 1, 1), d.TakenAt);
        Assert.Equal(1.0, d.Location!.Latitude);
    }

    [Fact]
    public async Task CannotWrite_StaysPending_AndBacksOff()
    {
        var (a, _) = await ScanAsync();
        _db.SetFavorite(a, true);
        _writer.FlushOnce();
        File.SetAttributes(SidecarOf("A.JPG"), FileAttributes.ReadOnly);   // 写不进去

        _db.SetUserTakenAt([(a, new DateTime(2001, 1, 1))]);
        Assert.Equal(0, _writer.FlushOnce());
        Assert.Equal(1, _db.CountSidecars().Pending);
        Assert.Contains(_dir.File("lib"), _writer.FailedFolders);
        Assert.Single(_log);

        Assert.Equal(0, _writer.FlushOnce());   // 5 分钟内不再试
        Assert.Single(_log);

        File.SetAttributes(SidecarOf("A.JPG"), FileAttributes.Normal);
        _writer.RetryFailedNow();
        Assert.Equal(1, _writer.FlushOnce());
        Assert.Equal(new DateTime(2001, 1, 1), SidecarFile.Read(SidecarOf("A.JPG")).Data!.TakenAt);
        Assert.Empty(_writer.FailedFolders);
    }

    [Fact]
    public async Task DoesNotOverwriteForeignFiles()
    {
        var (a, _) = await ScanAsync();
        File.WriteAllText(SidecarOf("A.JPG"), "my own notes");
        _db.SetFavorite(a, true);
        Assert.Equal(0, _writer.FlushOnce());
        Assert.Equal("my own notes", File.ReadAllText(SidecarOf("A.JPG")));
        Assert.Equal(0, _db.CountSidecars().Pending);   // 记成看过，不会一直重试
    }

    [Fact]
    public async Task Disabled_WritesNothing_UntilEnabled()
    {
        var (a, b) = await ScanAsync();
        _writer.Enabled = false;
        _db.SetFavorite(a, true);
        _db.SetFavorite(b, true);
        Assert.Equal(0, _writer.FlushOnce());
        Assert.False(File.Exists(SidecarOf("A.JPG")));

        _writer.Enabled = true;
        Assert.Equal(2, _writer.FlushOnce());
    }
}
