using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>文件夹监听（docs/design/folder-watch.md 2.2）：防抖、只管相关文件、自己写的 sidecar 不算。</summary>
public sealed class FolderWatcherTests : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(1200);   // 防抖之后再多等一会儿，确认没有回调

    private readonly TempDir _dir = new();
    private readonly string _lib;
    private readonly HashSet<string> _ignored = new(StringComparer.OrdinalIgnoreCase);
    private readonly FolderWatcher _watcher;
    private int _fired;

    public FolderWatcherTests()
    {
        _lib = _dir.File("lib");
        Directory.CreateDirectory(Path.Combine(_lib, "sub"));
        _watcher = new FolderWatcher(p => { lock (_ignored) return _ignored.Contains(p); }, Debounce);
        _watcher.Changed += () => Interlocked.Increment(ref _fired);
        _watcher.Watch([_lib, _dir.File("missing")]);
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _dir.Dispose();
    }

    private async Task<int> SettleAsync()
    {
        await Task.Delay(Debounce + Quiet);
        return Volatile.Read(ref _fired);
    }

    [Fact]
    public void WatchesOnlyExistingFolders() => Assert.Equal([_lib], _watcher.Folders);

    [Fact]
    public async Task NewPhoto_FiresOnce()
    {
        File.WriteAllBytes(Path.Combine(_lib, "sub", "A.JPG"), JunkJpeg);
        Assert.Equal(1, await SettleAsync());
    }

    [Fact]
    public async Task ManyPhotosAtOnce_FireOnce()
    {
        for (int i = 0; i < 20; i++) File.WriteAllBytes(Path.Combine(_lib, $"P{i}.JPG"), JunkJpeg);
        Assert.Equal(1, await SettleAsync());
    }

    [Fact]
    public async Task Deleting_Fires()
    {
        var p = Path.Combine(_lib, "A.HEIC");
        File.WriteAllBytes(p, JunkJpeg);
        await SettleAsync();
        File.Delete(p);
        Assert.Equal(2, await SettleAsync());
    }

    [Fact]
    public async Task UnrelatedFiles_DoNotFire()
    {
        File.WriteAllText(Path.Combine(_lib, "notes.txt"), "x");
        File.WriteAllBytes(Path.Combine(_lib, "A.JPG.tmp"), JunkJpeg);
        Assert.Equal(0, await SettleAsync());
    }

    [Fact]
    public async Task OwnSidecarWrites_DoNotFire_ButOthersDo()
    {
        var own = SidecarFile.PathFor(Path.Combine(_lib, "A.JPG"));
        lock (_ignored) _ignored.Add(own);
        File.WriteAllText(own + ".tmp", "{}");
        File.Move(own + ".tmp", own);
        Assert.Equal(0, await SettleAsync());

        File.WriteAllText(SidecarFile.PathFor(Path.Combine(_lib, "B.JPG")), "{}");   // 别的电脑同步过来的
        Assert.Equal(1, await SettleAsync());
    }

    [Theory]
    [InlineData(@"C:\p\IMG_1.JPG", true)]
    [InlineData(@"C:\p\IMG_1.mov", true)]
    [InlineData(@"C:\p\IMG_1.JPG.smartphoto.json", true)]
    [InlineData(@"C:\p\2024", true)]                // 多半是文件夹（整个文件夹拷进来 / 删掉）
    [InlineData(@"C:\p\IMG_1.JPG.tmp", false)]
    [InlineData(@"C:\p\desktop.ini", false)]
    [InlineData(@"C:\p\notes.txt", false)]
    public void Relevance(string path, bool relevant) => Assert.Equal(relevant, FolderWatcher.IsRelevant(path));
}
