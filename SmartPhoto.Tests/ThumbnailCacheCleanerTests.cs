using System.Text;
using SmartPhoto.Core;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>
/// 清理旧缩略图缓存：键变了（版本戳、配方）、记录删了、tmp 残留的文件删掉，现在用的和正在生成的留着。
/// </summary>
public sealed class ThumbnailCacheCleanerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime s_old = DateTime.UtcNow.AddDays(-3);

    private static readonly EditRecipe Recipe = new EditRecipe
    {
        Adjust = new Adjustments { Exposure = 0.3 },
    }.Normalized();

    public ThumbnailCacheCleanerTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    private string Thumbs => _dir.File("thumbs");

    private ThumbnailKey Add(string name, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        _dir.Write(@"lib\" + name, bytes);
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, bytes.Length, s_mtime, "jpg",
            new PhotoMetadata { TakenAt = new DateTime(2026, 5, 31), TakenAtSource = TakenAtSource.ExifOriginal, Width = 40, Height = 30 }, 1)]);
        var id = _db.GetDuplicateCandidates().Single(c => c.RelativePath == name).Id;
        return _db.GetAllThumbnailKeys()[id] with { FullPath = _dir.File(@"lib\" + name) };
    }

    /// <summary>写一个缓存文件，默认修改时间是三天前（超过 MinAge）。</summary>
    private static string Put(string path, DateTime? lastWriteUtc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "thumb");
        File.SetLastWriteTimeUtc(path, lastWriteUtc ?? s_old);
        return path;
    }

    [Fact]
    public async Task Clean_KeepsOnlyCurrentFiles()
    {
        var a = Add("a.jpg", "aaaa");
        var b = Add("b.jpg", "bbbbbb");
        var gone = Add("gone.jpg", "ggg");
        var hash = _db.SaveEdit(b.Id, Recipe);

        await using var svc = new ThumbnailService(_db, new BlockingEncoder(), Thumbs, workerCount: 1);
        var bEdited = b with { RecipeHash = hash };

        var keep = new[]
        {
            Put(svc.GetCachePath(a)),
            Put(svc.GetCachePath(bEdited)),
            // 刚写的旧文件（可能界面刚按旧快照生成、正在显示）：这次不删
            Put(svc.GetCachePath(a with { MTimeTicks = a.MTimeTicks + 7 }), DateTime.UtcNow),
            // 刚开始写的 tmp
            Put(svc.GetCachePath(a) + $".{Guid.NewGuid():N}.tmp", DateTime.UtcNow),
            // 不是我们的文件名：不动
            Put(Path.Combine(Thumbs, "readme.txt")),
            Put(Path.Combine(Thumbs, "01", "photo.jpg")),
            Put(Path.Combine(Thumbs, "01", "1_zz_320.jpg")),
        };
        var stale = new[]
        {
            Put(svc.GetCachePath(a with { FileSize = a.FileSize + 1 })),        // 原图变了：旧版本戳
            Put(svc.GetCachePath(b)),                                           // 编辑前的
            Put(svc.GetCachePath(b with { RecipeHash = "0123456789abcdef" })),  // 旧配方
            Put(svc.GetCachePath(gone)),                                        // 记录删了
            Put(svc.GetCachePath(new ThumbnailKey(98765, "", 1, 2))),           // 从来没有的 id
            Put(svc.GetCachePath(a).Replace("_320.jpg", "_256.jpg")),           // 旧尺寸
            Put(svc.GetCachePath(a) + $".{Guid.NewGuid():N}.tmp"),              // 中断留下的 tmp
        };
        _db.DeletePhotoRecords([gone.Id]);

        var r = await svc.CleanCacheAsync();

        foreach (var p in keep) Assert.True(File.Exists(p), "不该删：" + p);
        foreach (var p in stale) Assert.False(File.Exists(p), "该删：" + p);
        Assert.Equal(6, r.FilesDeleted);
        Assert.Equal(1, r.TempFilesDeleted);
        Assert.Equal(7 * "thumb".Length, r.BytesDeleted);
        Assert.Equal(2, r.SkippedRecent);
        Assert.Equal(keep.Length + stale.Length, r.FilesScanned);

        // 再跑一次什么都不删
        var again = await svc.CleanCacheAsync();
        Assert.Equal(0, again.FilesDeleted + again.TempFilesDeleted);
    }

    [Fact]
    public async Task Clean_DoesNotTouchThumbnailBeingGenerated()
    {
        var a = Add("a.jpg", "aaaa");
        var encoder = new BlockingEncoder();
        await using var svc = new ThumbnailService(_db, encoder, Thumbs, workerCount: 1);
        // 同一张照片的旧缩略图（原图被改过）：生成中也不删，等下次
        var old = Put(svc.GetCachePath(a with { FileSize = 1 }));

        var request = svc.RequestAsync(a);
        var tmp = await encoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // 生成了很久（tmp 比 TempMinAge 还旧）也不能删：Move 会失败，缩略图就成了「失败」
        File.SetLastWriteTimeUtc(tmp, s_old);

        var r = await svc.CleanCacheAsync();
        Assert.True(File.Exists(tmp));
        Assert.True(File.Exists(old));
        Assert.Equal(0, r.FilesDeleted + r.TempFilesDeleted);

        encoder.Release.SetResult();
        var path = await request.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(svc.GetCachePath(a), path);
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(tmp));

        // 做完以后：新文件留着，旧的删掉
        r = await svc.CleanCacheAsync();
        Assert.True(File.Exists(path));
        Assert.False(File.Exists(old));
        Assert.Equal(1, r.FilesDeleted);
    }

    [Fact]
    public async Task Clean_WaitsWhilePaused()
    {
        var a = Add("a.jpg", "aaaa");
        await using var svc = new ThumbnailService(_db, new BlockingEncoder(), Thumbs, workerCount: 1);
        var stale = Put(svc.GetCachePath(a with { FileSize = 1 }));

        var paused = true;
        var run = svc.CleanCacheAsync(() => Volatile.Read(ref paused));
        await Task.Delay(300);
        Assert.False(run.IsCompleted);
        Assert.True(File.Exists(stale));

        Volatile.Write(ref paused, false);
        var r = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, r.FilesDeleted);
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public async Task Clean_NoCacheDirectory_IsNoop()
    {
        var c = new ThumbnailCacheCleaner(_dir.File("nothing"), _ => "", () => new Dictionary<long, ThumbnailKey>());
        var r = await c.RunAsync();
        Assert.Equal(0, r.FilesScanned);
    }

    [Theory]
    [InlineData("1_4d88aa00bb11cc22_320.jpg", true, 1)]
    [InlineData("4521_acea0000ffff1234_0123456789abcdef_320.jpg", true, 4521)]
    [InlineData("12_ACEA0000FFFF1234_320.JPG", true, 12)]
    [InlineData("1_4d88_320.jpg", false, 0)]                    // 版本戳不是 16 位
    [InlineData("x_4d88aa00bb11cc22_320.jpg", false, 0)]
    [InlineData("-1_4d88aa00bb11cc22_320.jpg", false, 0)]
    [InlineData("1_4d88aa00bb11cc22__320.jpg", false, 0)]
    [InlineData("1_4d88aa00bb11cc22_320.png", false, 0)]
    [InlineData("1_4d88aa00bb11cc22_a_b_320.jpg", false, 0)]
    [InlineData("1_4d88aa00bb11cc22_big.jpg", false, 0)]
    public void TryParseId(string name, bool ok, long id)
    {
        Assert.Equal(ok, ThumbnailCacheCleaner.TryParseId(name, out var parsed));
        if (ok) Assert.Equal(id, parsed);
    }

    /// <summary>写 tmp 以后停住，等测试放行（模拟正在生成）。</summary>
    private sealed class BlockingEncoder : IThumbnailEncoder
    {
        public readonly TaskCompletionSource<string> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<(int Width, int Height)> CreateThumbnailAsync(string sourcePath, string destinationPath, int targetShortSide,
            int maxLongSide, EditRecipe? recipe, string? liveVideoPath, CancellationToken ct)
        {
            await File.WriteAllTextAsync(destinationPath, sourcePath, ct);
            Started.TrySetResult(destinationPath);
            await Release.Task.WaitAsync(ct);
            return (40, 30);
        }
    }
}
