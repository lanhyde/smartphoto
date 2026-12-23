using SmartPhoto.Core.Memories;

namespace SmartPhoto.Tests;

/// <summary>精选（docs/design/memories.md 第 4 节）。</summary>
public sealed class MemoryCuratorTests
{
    private static readonly DateTime T0 = new(2019, 4, 5, 10, 0, 0);
    private long _id = 1;

    /// <summary>一张横图，每张 pHash 都差得很远（不算连拍），清晰度给了就用。</summary>
    private CuratePhoto P(double minutes, double? sharp = 100, bool landscape = true, ulong? phash = null)
    {
        long id = _id++;
        return new(id, T0.AddMinutes(minutes), Width: landscape ? 4000 : 3000, Height: landscape ? 3000 : 4000,
            Sharpness: sharp, Phash: phash ?? (ulong)id * 0x9E3779B97F4A7C15UL);
    }

    private static MemoryCurator.Options Target(int n) => new() { TargetCount = n };

    [Fact]
    public void Removes_DocumentsUnusableAndBlurry()
    {
        var photos = new List<CuratePhoto>();
        for (int i = 0; i < 20; i++) photos.Add(P(i * 10, sharp: 100 + i));
        var doc = P(300) with { TextChars = 45 };                 // 拍文件（字多）
        var receipt = P(310) with { TextArea = 0.4 };             // 票据（字少但框大）
        var dark = P(320) with { PhashUnusable = true };
        var blurry = P(330, sharp: 1);                            // 这一组里最糊，也低于全库门槛
        var softButOk = P(340, sharp: 99);                        // 排在后面但不低于全库门槛：留着
        photos.AddRange([doc, receipt, dark, blurry, softButOk]);

        var r = MemoryCurator.Curate(photos, blurThreshold: 50, Target(100));
        Assert.DoesNotContain(doc.Id, r.PhotoIds);
        Assert.DoesNotContain(receipt.Id, r.PhotoIds);
        Assert.DoesNotContain(dark.Id, r.PhotoIds);
        Assert.DoesNotContain(blurry.Id, r.PhotoIds);
        Assert.Contains(softButOk.Id, r.PhotoIds);
        Assert.Equal((2, 1, 1), (r.Documents, r.Blurry, r.Unusable));
        // 没有全库门槛（数据太少）：不按清晰度去掉
        Assert.Contains(blurry.Id, MemoryCurator.Curate(photos, blurThreshold: null, Target(100)).PhotoIds);
    }

    [Fact]
    public void Burst_KeepsOne_ByFavoriteEditedSharpness()
    {
        const ulong h = 0x0F0F_0F0F_0F0F_0F0FUL;
        var a = P(0, sharp: 300, phash: h);
        var b = P(0.2, sharp: 500, phash: h ^ 0x3);                       // 最清楚
        var c = P(0.4, sharp: 100, phash: h ^ 0x30) with { IsFavorite = true };   // 收藏优先
        var d = P(0.6, sharp: 900, phash: h ^ 0xFFFF_FFFF);               // 距离太远：不是这一组
        var e = P(5, sharp: 200, phash: h ^ 0xFFFF_0000_FFFF_0000UL);     // 隔了 5 分钟、拍的别的：不是这一组
        var r = MemoryCurator.Curate([a, b, c, d, e], null, Target(10) with { MomentMaxShare = 1 });   // 只看连拍分组
        Assert.Equal([c.Id, d.Id, e.Id], r.PhotoIds);
        Assert.Equal(2, r.BurstDuplicates);

        // 没有收藏时留最清楚的
        var r2 = MemoryCurator.Curate([a, b, c with { IsFavorite = false }], null, Target(10) with { MomentMaxShare = 1 });
        Assert.Equal([b.Id], r2.PhotoIds);
    }

    [Fact]
    public void Spread_CoversWholeSpan_AndKeepsTimeOrder()
    {
        // 早上 100 张（一个钟头里），中午 5 张，傍晚 5 张：挑 10 张时不会全是早上的
        var photos = new List<CuratePhoto>();
        for (int i = 0; i < 100; i++) photos.Add(P(i * 0.6, sharp: 500));
        for (int i = 0; i < 5; i++) photos.Add(P(240 + i * 10, sharp: 100));
        for (int i = 0; i < 5; i++) photos.Add(P(480 + i * 10, sharp: 100));
        var r = MemoryCurator.Curate(photos, null, Target(10));
        Assert.Equal(10, r.PhotoIds.Count);
        var picked = r.PhotoIds.Select(id => photos.Single(p => p.Id == id)).ToList();
        Assert.Equal(picked.OrderBy(p => p.TakenAt).Select(p => p.Id), r.PhotoIds);   // 按时间排
        Assert.Contains(picked, p => p.TakenAt.Hour == 14);                          // 中午有
        Assert.Contains(picked, p => p.TakenAt.Hour >= 18);                          // 傍晚有
        Assert.Contains(picked, p => p.TakenAt.Hour == 10);                          // 早上有
    }

    [Fact]
    public void Favorites_Win_WithinTheirTimeSlot_AndCoverIsBestLandscape()
    {
        var photos = new List<CuratePhoto>();
        for (int i = 0; i < 40; i++) photos.Add(P(i, sharp: 100 + i));
        var fav = photos[10] with { IsFavorite = true, Sharpness = 1 };   // 很糊但收藏了
        photos[10] = fav;
        var portrait = P(41, sharp: 10_000, landscape: false);            // 最清楚但是竖图
        photos.Add(portrait);
        var r = MemoryCurator.Curate(photos, null, Target(8));
        Assert.Contains(fav.Id, r.PhotoIds);
        Assert.Equal(fav.Id, r.CoverId);                                  // 收藏分最高，而且是横图
        var noLandscape = photos.Select(p => p with { Width = 3000, Height = 4000 }).ToList();
        Assert.NotNull(MemoryCurator.Curate(noLandscape, null, Target(8)).CoverId);   // 全是竖图也有封面
    }

    [Fact]
    public void FewCandidates_UsesAll_AndResultIsDeterministic()
    {
        var photos = Enumerable.Range(0, 12).Select(i => P(i * 3)).ToList();
        var a = MemoryCurator.Curate(photos, null);
        Assert.Equal(12, a.PhotoIds.Count);
        var shuffled = photos.OrderBy(p => (p.Id * 7919) % 13).ToList();
        Assert.Equal(a.PhotoIds, MemoryCurator.Curate(shuffled, null).PhotoIds);
        Assert.Empty(MemoryCurator.Curate([], null).PhotoIds);
        Assert.Null(MemoryCurator.Curate([], null).CoverId);
    }

    [Fact]
    public void Variety_SkipsLookAlikesWithinHalfAnHour()
    {
        const ulong door = 0x00FF_00FF_00FF_00FFUL;
        var a = P(0, sharp: 500, phash: door);
        var b = P(5, sharp: 400, phash: door ^ 0x7F);              // 5 分钟后同一扇门换个角度：距离 7
        var c = P(10, sharp: 300, phash: ~door);                   // 别的东西
        var d = P(90, sharp: 200, phash: door ^ 0x3);              // 一个半小时后又拍了这扇门：隔得够久，留着
        var r = MemoryCurator.Curate([a, b, c, d], null, Target(10));
        Assert.Equal([a.Id, c.Id, d.Id], r.PhotoIds);
    }

    [Fact]
    public void SameMoment_IsOneEvenIfHashesDiffer()
    {
        // 同一扇门 1 分钟里换着构图拍了 4 张（粗 pHash 分不出来）：一个时刻最多一半；还有 2 秒内的两张烤鱼（距离 20）：连拍
        var door = Enumerable.Range(0, 4).Select(i => P(i * 0.3, sharp: 100 + i)).ToList();
        const ulong fish = 0x1234_5678_9ABC_DEF0UL;
        var f1 = P(30, sharp: 100, phash: fish);
        var f2 = P(30.03, sharp: 200, phash: fish ^ 0xF_FFFF);            // 20 位不同、2 秒后：连拍
        var r = MemoryCurator.Curate([.. door, f1, f2], null, Target(10));
        Assert.Equal(2, r.PhotoIds.Count(id => door.Any(d => d.Id == id)));   // 门 4 张最多留一半
        Assert.Contains(door[^1].Id, r.PhotoIds);
        Assert.Equal(1, r.BurstDuplicates);
        Assert.Contains(f2.Id, r.PhotoIds);                               // 烤鱼留清楚的那张
    }

    [Fact]
    public void ShortDenseEvent_StillGetsEnoughPhotos()
    {
        // 十分钟里拍了 44 张（孩子玩耍）：90 秒的间隔只剩几张，按跨度缩到 10 秒
        var photos = Enumerable.Range(0, 44).Select(i => P(i * 0.23)).ToList();
        var r = MemoryCurator.Curate(photos, null, Target(30));
        Assert.InRange(r.PhotoIds.Count, 20, 30);
    }

    [Theory]
    [InlineData(MemoryKind.Event, 10)]
    [InlineData(MemoryKind.Trip, 10)]
    [InlineData(MemoryKind.Month, 10)]
    [InlineData(MemoryKind.OnThisDay, 8)]
    public void MinPhotos_PerKind(MemoryKind kind, int min) => Assert.Equal(min, MemoryCurator.MinPhotos(kind));

    [Fact]
    public void BlurThreshold_IsLowerQuartile_NeedsEnoughValues()
    {
        Assert.Null(MemoryCurator.BlurThreshold(Enumerable.Range(1, 19).Select(i => (double)i)));
        Assert.Equal(26, MemoryCurator.BlurThreshold(Enumerable.Range(1, 100).Select(i => (double)i)));
        Assert.Equal(26, MemoryCurator.BlurThreshold(Enumerable.Range(1, 100).Select(i => (double)i).Append(0)));   // 0（没算出来）不算
    }
}
