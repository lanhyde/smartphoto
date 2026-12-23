using SmartPhoto.Core;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

public sealed class FolderViewTests
{
    [Fact]
    public void NaturalSort_NumbersByValue()
    {
        var names = new List<string> { "IMG_10.jpg", "img_2.jpg", "IMG_1.jpg", "IMG_01.jpg", "a.jpg", "IMG_100.jpg" };
        names.Sort(NaturalComparer.Instance);
        Assert.Equal(["a.jpg", "IMG_1.jpg", "IMG_01.jpg", "img_2.jpg", "IMG_10.jpg", "IMG_100.jpg"], names);
    }

    [Fact]
    public void Build_ListsSupportedSiblings_AndFindsStart()
    {
        using var dir = new TempDir();
        dir.Write("IMG_10.jpg", [1]);
        dir.Write("IMG_2.heic", [1, 2]);
        dir.Write("clip.mov", [1]);
        dir.Write("notes.txt", [1]);
        dir.Write("sub\\IMG_1.jpg", [1]);   // 子文件夹不算

        var (index, start) = FolderView.Build(dir.File("IMG_10.jpg"), TimelineIndex.Empty);

        Assert.Equal(["clip.mov", "IMG_2.heic", "IMG_10.jpg"], index.Photos.Select(p => p.RelativePath));
        Assert.Equal(2, start);
        Assert.All(index.Photos, p => Assert.True(FolderView.IsLoose(p)));
        Assert.True(index.Photos[0].IsVideo);
        Assert.Equal(dir.File("IMG_2.heic"), index.GetFullPath(1));
        Assert.Equal(index.Count, index.Photos.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public void Build_UsesLibraryEntry_WhenFileUnchanged()
    {
        using var dir = new TempDir();
        var a = dir.Write("2024\\a.jpg", [1, 2, 3]);
        var b = dir.Write("2024\\b.jpg", [1]);
        var fa = new FileInfo(a);
        var fb = new FileInfo(b);

        var folders = new List<LibraryFolder> { new(7, dir.Path, DateTime.UtcNow, null) };
        var photos = new List<TimelinePhoto>
        {
            new(42, 0, "2024\\a.jpg", fa.Length, fa.LastWriteTimeUtc.Ticks, 0, 4000, 3000, 6, IsFavorite: true),
            // b 的大小和库里不一样：当作库外文件（库里的信息已经过期）
            new(43, 0, "2024\\b.jpg", 999, fb.LastWriteTimeUtc.Ticks, 0, 10, 10, 1),
        };
        var library = TimelineIndex.FromPhotos(folders, photos);

        var (index, start) = FolderView.Build(b, library);

        Assert.Equal(1, start);
        var pa = index.Photos[0];
        Assert.Equal(42, pa.Id);
        Assert.True(pa.IsFavorite);
        Assert.Equal(4000, pa.Width);
        Assert.Equal("a.jpg", pa.RelativePath);
        Assert.Equal(a, index.GetFullPath(0));
        Assert.True(FolderView.IsLoose(index.Photos[1]));
    }

    [Fact]
    public void Build_MissingFolder_IsEmpty()
    {
        var (index, _) = FolderView.Build(@"Z:\does\not\exist\x.jpg", TimelineIndex.Empty);
        Assert.Equal(0, index.Count);
    }
}
