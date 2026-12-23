using SmartPhoto.Core;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>合并 / 撤销、读分组候选、快速指纹和完整比较。</summary>
public sealed class DuplicateMergeTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private static readonly DateTime s_now = new(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);

    public DuplicateMergeTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
        foreach (var name in new[] { "keep.jpg", "copy1.jpg", "copy2.jpg" })
            _db.UpsertPhotos([new PhotoFileRecord(_folder, name, 100, s_now, "jpg",
                new PhotoMetadata { TakenAt = new DateTime(2026, 5, 1), TakenAtSource = TakenAtSource.ExifOriginal, Width = 40, Height = 30, CameraMake = "Apple" }, 1)]);
    }

    public void Dispose() => _dir.Dispose();

    private Dictionary<string, DuplicateCandidate> Candidates() => _db.GetDuplicateCandidates().ToDictionary(c => c.RelativePath);
    private long Id(string rel) => Candidates()[rel].Id;
    private bool IsTrashed(long id) => TimelineIndex.Load(_db, trash: true).Photos.Any(p => p.Id == id);

    [Fact]
    public void Merge_TrashesOthers_TransfersFavoriteAndAlbums_UndoRestores()
    {
        long keep = Id("keep.jpg"), c1 = Id("copy1.jpg"), c2 = Id("copy2.jpg");
        _db.SetFavorite(c1, true);
        long albumA = _db.CreateAlbum("A"), albumB = _db.CreateAlbum("B");
        _db.AddToAlbum(albumA, [c2]);
        _db.AddToAlbum(albumB, [keep, c1]);

        var undo = _db.MergeDuplicates(keep, [c1, c2], s_now);
        Assert.Equal(new[] { c1, c2 }.Order(), undo.TrashedIds);
        Assert.True(undo.FavoriteAddedToKeep);
        Assert.Equal([albumA], undo.AlbumsAddedToKeep);   // B 里本来就有保留的那张

        Assert.True(IsTrashed(c1) && IsTrashed(c2));
        var all = Candidates();
        Assert.Single(all);   // 最近删除里的不参加分组
        Assert.True(all["keep.jpg"].IsFavorite);
        Assert.Equal(2, all["keep.jpg"].AlbumCount);
        Assert.Contains(keep, _db.GetAlbumPhotoIds(albumA));

        Assert.Equal(0, _db.UndoMerge(undo));
        all = Candidates();
        Assert.Equal(3, all.Count);
        Assert.False(all["keep.jpg"].IsFavorite);
        Assert.Equal(1, all["keep.jpg"].AlbumCount);   // 只剩 B
        Assert.True(all["copy1.jpg"].IsFavorite);      // 移走的那几张原样回来
        Assert.Contains(c2, _db.GetAlbumPhotoIds(albumA));
        Assert.Contains(keep, _db.GetAlbumPhotoIds(albumB));
    }

    [Fact]
    public void Merge_ThenRestoreFromTrash_RemovedPhotosKeepTheirOwnFavoriteAndAlbums()
    {
        // 不用「撤销」，而是在「最近删除」里手动恢复：移走的那几张原来的收藏、相簿都还在；
        // 保留的那张从合并得到的收藏、相簿也留着（两边都有，不会丢东西）
        long keep = Id("keep.jpg"), c1 = Id("copy1.jpg");
        _db.SetFavorite(c1, true);
        long album = _db.CreateAlbum("旅行");
        _db.AddToAlbum(album, [c1]);
        _db.MergeDuplicates(keep, [c1], s_now);

        _db.RestorePhotos([c1]);
        var all = Candidates();
        Assert.True(all["copy1.jpg"].IsFavorite);
        Assert.Equal(1, all["copy1.jpg"].AlbumCount);
        Assert.True(all["keep.jpg"].IsFavorite);
        Assert.Equal(new HashSet<long> { keep, c1 }, _db.GetAlbumPhotoIds(album));
    }

    [Fact]
    public void Undo_KeepsFavoriteTheKeptPhotoAlreadyHad()
    {
        long keep = Id("keep.jpg"), c1 = Id("copy1.jpg");
        _db.SetFavorite(keep, true);
        _db.SetFavorite(c1, true);
        var undo = _db.MergeDuplicates(keep, [c1], s_now);
        Assert.False(undo.FavoriteAddedToKeep);
        _db.UndoMerge(undo);
        Assert.True(Candidates()["keep.jpg"].IsFavorite);
    }

    [Fact]
    public void Merge_AlreadyTrashedStayTrashedAfterUndo()
    {
        long keep = Id("keep.jpg"), c1 = Id("copy1.jpg"), c2 = Id("copy2.jpg");
        _db.TrashPhotos([c2], s_now.AddDays(-3));
        var undo = _db.MergeDuplicates(keep, [c1, c2], s_now);
        Assert.Equal([c1], undo.TrashedIds);
        _db.UndoMerge(undo);
        Assert.False(IsTrashed(c1));
        Assert.True(IsTrashed(c2));
    }

    [Fact]
    public void Undo_ReportsPhotosAlreadyPurged()
    {
        long keep = Id("keep.jpg"), c1 = Id("copy1.jpg"), c2 = Id("copy2.jpg");
        var undo = _db.MergeDuplicates(keep, [c1, c2], s_now);
        _db.DeletePhotoRecords([c2]);   // 在最近删除里「立即删除」了
        Assert.Equal(1, _db.UndoMerge(undo));
        Assert.False(IsTrashed(c1));
        Assert.Equal(2, Candidates().Count);
    }

    [Fact]
    public void Merge_RejectsBadArguments()
    {
        long keep = Id("keep.jpg"), c1 = Id("copy1.jpg");
        Assert.Throws<ArgumentException>(() => _db.MergeDuplicates(keep, [], s_now));
        Assert.Throws<ArgumentException>(() => _db.MergeDuplicates(keep, [keep, c1], s_now));
        _db.TrashPhotos([keep], s_now);
        Assert.Throws<InvalidOperationException>(() => _db.MergeDuplicates(keep, [c1], s_now));
        Assert.False(IsTrashed(c1));   // 失败时什么都没改
    }

    [Fact]
    public void Candidates_MapAllFields()
    {
        long keep = Id("keep.jpg");
        _db.SaveEdit(keep, new Core.Editing.EditRecipe { Geometry = new Core.Editing.GeometrySettings { QuarterTurns = 2 } });
        _db.SetPerceptualHashes([(keep, PhashState.Ready, 0x8000_0000_0000_0001UL)]);   // 编辑会清掉 pHash 和清晰度，所以编辑后再写
        _db.SetContentFingerprints([(keep, [4, 2])]);
        _db.SetSharpness([(keep, 7.5)]);
        _db.UpsertPhotos([new PhotoFileRecord(_folder, "Screenshot_2026.png", 50, s_now, "png",
            new PhotoMetadata { TakenAt = new DateTime(2026, 5, 2), TakenAtSource = TakenAtSource.FileModified }, 1)]);

        var all = Candidates();
        var k = all["keep.jpg"];
        Assert.Equal(PhashState.Ready, k.PhashState);
        Assert.Equal(0x8000_0000_0000_0001UL, k.Phash);
        Assert.Equal(new byte[] { 4, 2 }, k.ContentFingerprint);
        Assert.Equal(7.5, k.Sharpness);
        Assert.True(k.IsEdited);
        Assert.True(k.HasCamera);
        Assert.True(k.HasCaptureTime);
        Assert.False(k.IsScreenshot);
        Assert.Equal(1200, k.Pixels);
        Assert.Equal(Path.Combine(_dir.File("lib"), "keep.jpg"), k.FullPath);
        // 缩略图的键：和时间线用的一样（大小、修改时间、配方哈希）
        Assert.Equal(TimelineIndex.Load(_db).GetThumbnailKey(TimelineIndex.Load(_db).IndexOf(k.Id)), k.ThumbnailKey);
        Assert.NotNull(k.RecipeHash);
        Assert.Null(all["copy1.jpg"].RecipeHash);

        var shot = all["Screenshot_2026.png"];
        Assert.True(shot.IsScreenshot);
        Assert.False(shot.HasCaptureTime);
        Assert.Equal(PhashState.Pending, shot.PhashState);
        Assert.Null(shot.ContentFingerprint);
    }

    // ---------------- 快速指纹 ----------------

    private string File(string name, byte[] data) => _dir.Write(@"files\" + name, data);

    private static byte[] Data(int size, int seed)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }

    [Fact]
    public async Task Fingerprint_SameContentSameFingerprint()
    {
        var data = Data(500_000, 1);
        var a = File("a.bin", data);
        var b = File("b.bin", (byte[])data.Clone());
        Assert.Equal(await ContentFingerprint.ComputeAsync(a), await ContentFingerprint.ComputeAsync(b));
        Assert.True(await ContentFingerprint.SameContentAsync(a, b));
    }

    [Theory]
    [InlineData(10)]          // 头
    [InlineData(250_000)]     // 中间
    [InlineData(499_990)]     // 尾
    public async Task Fingerprint_SeesChangesInSampledChunks(int offset)
    {
        var data = Data(500_000, 2);
        var a = File("a.bin", data);
        var changed = (byte[])data.Clone();
        changed[offset] ^= 0xFF;
        var b = File("b.bin", changed);
        Assert.NotEqual(await ContentFingerprint.ComputeAsync(a), await ContentFingerprint.ComputeAsync(b));
        Assert.False(await ContentFingerprint.SameContentAsync(a, b));
    }

    [Fact]
    public async Task Fingerprint_CanCollide_FullCompareCatchesIt()
    {
        // 改在没读到的地方（第 100 KB）：快速指纹一样，完整比较能发现——所以合并前要完整比较
        var data = Data(500_000, 3);
        var a = File("a.bin", data);
        var changed = (byte[])data.Clone();
        changed[100_000] ^= 0xFF;
        var b = File("b.bin", changed);
        Assert.Equal(await ContentFingerprint.ComputeAsync(a), await ContentFingerprint.ComputeAsync(b));
        Assert.False(await ContentFingerprint.SameContentAsync(a, b));
    }

    [Fact]
    public async Task Fingerprint_SmallAndDifferentSizes()
    {
        var small = File("s.bin", [1, 2, 3]);
        var small2 = File("s2.bin", [1, 2, 3]);
        var longer = File("l.bin", [1, 2, 3, 0]);
        Assert.Equal(await ContentFingerprint.ComputeAsync(small), await ContentFingerprint.ComputeAsync(small2));
        Assert.NotEqual(await ContentFingerprint.ComputeAsync(small), await ContentFingerprint.ComputeAsync(longer));
        Assert.False(await ContentFingerprint.SameContentAsync(small, longer));
        Assert.True(await ContentFingerprint.SameContentAsync(File("e1.bin", []), File("e2.bin", [])));
        // 正好是读块大小的整数倍：循环要正确结束
        var big = Data(2 << 20, 4);
        Assert.True(await ContentFingerprint.SameContentAsync(File("m1.bin", big), File("m2.bin", (byte[])big.Clone())));
    }
}
