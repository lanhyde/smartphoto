using SmartPhoto.Core;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.Tests;

/// <summary>幻灯片放映（docs/design/slideshow.md 2）：顺序、打乱、循环、推拉。</summary>
public sealed class SlideshowTests
{
    private static TimelineIndex Index(params (long Id, int Day, bool Video)[] items)
    {
        var folders = new[] { new LibraryFolder(1, @"C:\p", DateTime.UtcNow, null) };
        var photos = items.Select(x => new TimelinePhoto(x.Id, 0, $"{x.Id}.jpg", 1, 0, new DateTime(2024, 1, x.Day).Ticks, 10, 10, 1,
            x.Video ? MediaType.Video : MediaType.Photo)).ToList();
        return TimelineIndex.FromPhotos(folders, photos);
    }

    private static long[] Ids(SlideshowPlaylist p)
    {
        var ids = new List<long>();
        for (int i = 0; i < p.Count; i++) { ids.Add(p.Index.Photos[p.Current].Id); p.Next(); }
        return [.. ids];
    }

    [Fact]
    public void OldestFirst_SkipsVideos()
    {
        var p = new SlideshowPlaylist(Index((1, 5, false), (2, 3, false), (3, 4, true), (4, 1, false)));
        Assert.Equal(3, p.Count);
        Assert.Equal([4L, 2L, 1L], Ids(p));
    }

    [Fact]
    public void Memory_KeepsVideos()
    {
        var p = new SlideshowPlaylist(Index((1, 5, false), (2, 3, false), (3, 4, true), (4, 1, false)), videos: true);
        Assert.Equal([4L, 2L, 3L, 1L], Ids(p));
        Assert.Equal(3L, p.Index.Photos[p.At(2)].Id);
        Assert.Equal(0, p.Position);                          // At 不挪位置
    }

    [Fact]
    public void NextAndPrevious_Wrap()
    {
        var p = new SlideshowPlaylist(Index((1, 1, false), (2, 2, false), (3, 3, false)));
        Assert.Equal(1, p.Index.Photos[p.Current].Id);
        Assert.Equal(3, p.Index.Photos[p.Previous()].Id);   // 第一张往前 = 最后一张
        Assert.Equal(1, p.Index.Photos[p.Next()].Id);
        Assert.Equal(2, p.Index.Photos[p.Peek(1)].Id);
        Assert.Equal(1, p.Index.Photos[p.Peek(3)].Id);
        Assert.Equal(0, p.Position);                          // Peek 不挪位置
    }

    [Fact]
    public void StartsAtTheChosenPhoto()
    {
        var p = new SlideshowPlaylist(Index((1, 1, false), (2, 2, false), (3, 3, false)), startPhotoId: 2);
        Assert.Equal(1, p.Position);
        Assert.Equal(2, p.Index.Photos[p.Current].Id);
        Assert.Equal(0, new SlideshowPlaylist(Index((1, 1, false)), startPhotoId: 99).Position);   // 不在里面：从头
    }

    [Fact]
    public void Shuffle_IsAPermutation_AndRepeatableWithTheSameSeed()
    {
        var idx = Index(Enumerable.Range(1, 20).Select(i => ((long)i, i, false)).ToArray());
        var a = Ids(new SlideshowPlaylist(idx, shuffle: true, seed: 7));
        var b = Ids(new SlideshowPlaylist(idx, shuffle: true, seed: 7));
        Assert.Equal(a, b);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), a.Order());
        Assert.NotEqual(Enumerable.Range(1, 20).Select(i => (long)i), a);
    }

    [Fact]
    public void Empty_IsSafe()
    {
        var p = new SlideshowPlaylist(Index((1, 1, true)));
        Assert.Equal(0, p.Count);
        Assert.Equal(-1, p.Current);
        Assert.Equal(-1, p.Next());
        Assert.Equal(-1, p.Previous());
        Assert.Equal(-1, p.Peek(1));
    }

    [Fact]
    public void Transitions_FixedSettingIsUsedAsIs()
    {
        var r = new Random(1);
        foreach (var t in new[] { SlideTransition.Fade, SlideTransition.KenBurns, SlideTransition.Zoom, SlideTransition.Slide })
            Assert.Equal(t, SlideTransitions.Pick(t, null, r));
        Assert.Equal(SlideTransition.Fade, SlideTransitions.Pick(SlideTransition.Slide, null, r, animations: false));
    }

    [Fact]
    public void Transitions_RandomNeverRepeatsAndCoversAll()
    {
        var r = new Random(42);
        SlideTransition? prev = null;
        var seen = new HashSet<SlideTransition>();
        for (int i = 0; i < 200; i++)
        {
            var t = SlideTransitions.Pick(SlideTransition.Random, prev, r);
            Assert.NotEqual(SlideTransition.Random, t);
            Assert.NotEqual(prev, t);
            seen.Add(t);
            prev = t;
        }
        Assert.Equal(4, seen.Count);
    }

    [Theory]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M?si=abc123", "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://open.spotify.com/intl-ja/album/4aawyAB9vmqN3uQ7FjRGTy", "spotify:album:4aawyAB9vmqN3uQ7FjRGTy")]
    [InlineData("  https://open.spotify.com/track/11dFghVXANMlKmJXsNCbNl  ", "spotify:track:11dFghVXANMlKmJXsNCbNl")]
    [InlineData("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M", "spotify:playlist:37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("SPOTIFY:Artist:0OdUWJ0sBjDrqHygGUXeCF", "spotify:artist:0OdUWJ0sBjDrqHygGUXeCF")]
    public void SpotifyLink_Normalizes(string text, string uri) => Assert.Equal(uri, SpotifyLink.Normalize(text));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("https://example.com/playlist/37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://open.spotify.com/user/someone")]
    [InlineData("spotify:playlist:bad id")]
    [InlineData(@"C:\Music\song.mp3")]
    public void SpotifyLink_RejectsOtherThings(string? text) => Assert.Null(SpotifyLink.Normalize(text));

    [Fact]
    public void SpotifyLink_KnowsSettings()
    {
        Assert.True(SpotifyLink.IsSpotify("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M"));
        Assert.False(SpotifyLink.IsSpotify(@"C:\Music\a.mp3"));
        Assert.False(SpotifyLink.IsSpotify(null));
        Assert.Equal("Spotify 歌单", SpotifyLink.Describe("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M"));
    }

    [Fact]
    public void Transitions_Parse()
    {
        Assert.Equal(SlideTransition.Zoom, SlideTransitions.Parse("Zoom"));
        Assert.Null(SlideTransitions.Parse("Wobble"));
        Assert.Null(SlideTransitions.Parse(null));
        Assert.Null(SlideTransitions.Parse("99"));
    }

    [Fact]
    public void KenBurns_StaysCovered_AndVaries()
    {
        for (int i = 0; i < 16; i++)
        {
            var k = KenBurns.For(i);
            Assert.InRange(k.StartScale, 1.0, KenBurns.Zoom);
            Assert.InRange(k.EndScale, 1.0, KenBurns.Zoom);
            Assert.True(KenBurns.Covers(k.StartScale, k.StartX, k.StartY), $"第 {i} 张开头露边");
            Assert.True(KenBurns.Covers(k.EndScale, k.EndX, k.EndY), $"第 {i} 张结尾露边");
            Assert.NotEqual(k.StartScale, k.EndScale);
        }
        // 相邻两张：一张放大一张缩小，偏到的位置也不同
        static (double X, double Y) Offset(KenBurns k) => k.EndScale > k.StartScale ? (k.EndX, k.EndY) : (k.StartX, k.StartY);
        for (int i = 0; i < 15; i++)
        {
            var (a, b) = (KenBurns.For(i), KenBurns.For(i + 1));
            Assert.NotEqual(a.EndScale > a.StartScale, b.EndScale > b.StartScale);
            var (oa, ob) = (Offset(a), Offset(b));
            Assert.True(Math.Abs(oa.X - ob.X) + Math.Abs(oa.Y - ob.Y) > 0.01, $"第 {i}、{i + 1} 张偏到同一个地方");
        }
    }
}
