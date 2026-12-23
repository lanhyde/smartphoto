using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Live;
using SmartPhoto.Core.Sidecar;

namespace SmartPhoto.Tests;

/// <summary>实况照片特效第 1 步（docs/design/live-effects.md）：配方、对齐、循环、来回、长曝光、哪些效果能用。</summary>
public sealed class LiveEffectsTests
{
    // ---------------- 生成的画面 ----------------

    /// <summary>
    /// 随机纹理：一张 512×512 的随机噪声模糊两遍（各种频率都有，像真照片），在 (x + ox, y + oy) 处双线性取值：整体挪 (ox, oy)。
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, float[]> s_fields = new();
    private const int FieldSize = 512;

    private static float Texture(double x, double y, int seed)
    {
        var f = s_fields.GetOrAdd(seed, sd =>
        {
            var rnd = new Random(sd);
            var a = new float[FieldSize * FieldSize];
            for (int i = 0; i < a.Length; i++) a[i] = (float)(rnd.NextDouble() * 255);
            for (int pass = 0; pass < 2; pass++) a = Blur3(a);
            return a;
        });
        x += 128; y += 128;   // 负位移也落在场内
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        double fx = x - x0, fy = y - y0;
        float At(int xx, int yy) => f[Math.Clamp(yy, 0, FieldSize - 1) * FieldSize + Math.Clamp(xx, 0, FieldSize - 1)];
        return (float)((At(x0, y0) * (1 - fx) + At(x0 + 1, y0) * fx) * (1 - fy) + (At(x0, y0 + 1) * (1 - fx) + At(x0 + 1, y0 + 1) * fx) * fy);
    }

    private static float[] Blur3(float[] a)
    {
        var o = new float[a.Length];
        for (int y = 0; y < FieldSize; y++)
            for (int x = 0; x < FieldSize; x++)
            {
                float sum = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        sum += a[Math.Clamp(y + dy, 0, FieldSize - 1) * FieldSize + Math.Clamp(x + dx, 0, FieldSize - 1)];
                o[y * FieldSize + x] = sum / 9;
            }
        return o;
    }

    private static GrayFrame Frame(double ox, double oy, int seed = 1, int size = LiveAlign.Size, double noise = 0, int noiseSeed = 0)
    {
        var px = new float[size * size];
        var rnd = new Random(noiseSeed);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                px[y * size + x] = Texture(x + ox, y + oy, seed) + (float)((rnd.NextDouble() - 0.5) * 2 * noise);
        return new GrayFrame(size, size, px);
    }

    // ---------------- 配方 ----------------

    [Fact]
    public void Recipe_LiveEffect_RoundTripsAsVersion4()
    {
        var r = new EditRecipe { LiveEffect = LiveEffect.Loop }.Normalized();
        Assert.False(r.IsIdentity);
        var json = EditRecipeJson.Serialize(r);
        Assert.Contains("\"liveEffect\":\"loop\"", json);
        Assert.Contains("\"v\":4", json);
        Assert.Equal(4, EditRecipeJson.VersionOf(r));
        Assert.Equal(LiveEffect.Loop, EditRecipeJson.Parse(json).LiveEffect);
        foreach (var e in new[] { LiveEffect.Bounce, LiveEffect.LongExposure })
            Assert.Equal(e, EditRecipeJson.Parse(EditRecipeJson.Serialize(new EditRecipe { LiveEffect = e })).LiveEffect);
    }

    [Fact]
    public void Recipe_WithoutEffect_JsonUnchanged()
    {
        var r = new EditRecipe { KeyFrameMs = 1200, Adjust = new Adjustments { Exposure = 0.2 } }.Normalized();
        var json = EditRecipeJson.Serialize(r);
        Assert.DoesNotContain("liveEffect", json);
        Assert.Contains("\"v\":1", json);
        Assert.Equal(LiveEffect.Live, EditRecipeJson.Parse(json).LiveEffect);
        Assert.True(new EditRecipe { LiveEffect = LiveEffect.Live }.IsIdentity);
    }

    [Fact]
    public void Recipe_UnknownEffectNameReadsAsLive()
    {
        Assert.Equal(LiveEffect.Live, EditRecipeJson.Parse("""{"v":4,"liveEffect":"sparkle"}""").LiveEffect);
        Assert.Equal(LiveEffect.Live, new EditRecipe { LiveEffect = (LiveEffect)99 }.Normalized().LiveEffect);
    }

    [Fact]
    public void Recipe_LongExposureIgnoresKeyFrameButKeepsIt()
    {
        var r = new EditRecipe { KeyFrameMs = 900, LiveEffect = LiveEffect.LongExposure };
        Assert.Null(r.SourceKeyFrameMs);
        var back = EditRecipeJson.Parse(EditRecipeJson.Serialize(r));
        Assert.Equal(900, back.KeyFrameMs);
        Assert.Equal(900, (back with { LiveEffect = LiveEffect.Loop }).SourceKeyFrameMs);
    }

    [Fact]
    public void Recipe_PasteKeepsOwnEffect()
    {
        var mine = new EditRecipe { LiveEffect = LiveEffect.Bounce };
        var source = new EditRecipe { LiveEffect = LiveEffect.LongExposure, Adjust = new Adjustments { Contrast = 0.3 } };
        var pasted = mine.WithLookOf(source);
        Assert.Equal(LiveEffect.Bounce, pasted.LiveEffect);
        Assert.Equal(0.3, pasted.Adjust.Contrast);
        Assert.Equal(LiveEffect.Live, new EditRecipe().WithLookOf(source).LiveEffect);
    }

    [Fact]
    public void Sidecar_KeepsLiveEffect()
    {
        var data = new SidecarData(new DateTime(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc), Edit: new EditRecipe { LiveEffect = LiveEffect.LongExposure });
        var json = SidecarFile.Serialize(data);
        Assert.Contains("longExposure", json);
        var (status, back) = SidecarFile.Parse(json);
        Assert.Equal(SidecarReadStatus.Ok, status);
        Assert.Equal(LiveEffect.LongExposure, back!.Edit!.LiveEffect);
        Assert.True(back.SameContent(data));
        Assert.False(back.SameContent(data with { Edit = new EditRecipe { LiveEffect = LiveEffect.Loop } }));
    }

    // ---------------- 对齐 ----------------

    [Theory]
    [InlineData(3.0, -2.0)]
    [InlineData(-7.5, 4.25)]
    [InlineData(0.4, 0.0)]
    public void PhaseCorrelate_FindsShift(double dx, double dy)
    {
        var a = Frame(0, 0, noise: 3, noiseSeed: 1);
        var b = Frame(-dx, -dy, noise: 3, noiseSeed: 2);   // b(x + dx) = a(x)：纹理往 +dx 挪
        var (fx, fy, peak) = LiveAlign.PhaseCorrelate(a, b);
        Assert.True(Math.Abs(fx - dx) <= 0.3 && Math.Abs(fy - dy) <= 0.3, $"得到 ({fx:F2}, {fy:F2}) 峰值 {peak:F3}");
        Assert.InRange(fy, dy - 0.3, dy + 0.3);
        Assert.True(peak > 0.2, $"峰值 {peak}");
    }

    [Fact]
    public void PhaseCorrelate_RejectsNonPowerOfTwo()
    {
        var a = new GrayFrame(10, 8, new float[80]);
        Assert.Throws<ArgumentException>(() => LiveAlign.PhaseCorrelate(a, a));
    }

    [Fact]
    public void Align_AccumulatesFromMiddleAndComputesMargin()
    {
        // 每帧往右挪 2 像素、往下挪 1 像素（手慢慢移）
        var frames = Enumerable.Range(0, 9).Select(k => Frame(-2.0 * k, -1.0 * k, noise: 2, noiseSeed: k)).ToList();
        var al = LiveAlign.Align(frames);
        Assert.False(al.Failed);
        Assert.Equal(9, al.Shifts.Count);
        Assert.Equal(0, al.Shifts[4].Dx, 6);
        for (int k = 0; k < 9; k++)
        {
            Assert.InRange(al.Shifts[k].Dx * LiveAlign.Size, 2.0 * (k - 4) - 0.6, 2.0 * (k - 4) + 0.6);
            Assert.InRange(al.Shifts[k].Dy * LiveAlign.Size, 1.0 * (k - 4) - 0.6, 1.0 * (k - 4) + 0.6);
        }
        Assert.InRange(al.Margin, 7.4 / LiveAlign.Size, 8.6 / LiveAlign.Size);   // 最远的帧挪了 8 像素
    }

    [Fact]
    public void Align_OutlierStepReplacedByNeighbours()
    {
        // 第 5 帧整张换成别的画面（一闪）：那一步和回来的那一步都离群，换成中位数，后面的帧不跟着偏
        var frames = Enumerable.Range(0, 11).Select(k => k == 5 ? Frame(0, 0, seed: 99) : Frame(-1.0 * k, 0, noise: 2, noiseSeed: k)).ToList();
        var al = LiveAlign.Align(frames);
        Assert.False(al.Failed);
        Assert.InRange(al.Shifts[10].Dx * LiveAlign.Size, 5 - 0.8, 5 + 0.8);
        Assert.InRange(al.Shifts[0].Dx * LiveAlign.Size, -5 - 0.8, -5 + 0.8);
    }

    [Fact]
    public void Align_MostlyUnreliable_Fails()
    {
        var frames = Enumerable.Range(0, 8).Select(k => Frame(0, 0, seed: 100 + k)).ToList();   // 每帧都不一样
        var al = LiveAlign.Align(frames);
        Assert.True(al.Failed);
        Assert.Equal(0, al.Margin);
        Assert.All(al.Shifts, s => Assert.Equal((0.0, 0.0), s));
    }

    [Fact]
    public void Align_MarginCapped()
    {
        var frames = Enumerable.Range(0, 7).Select(k => Frame(-10.0 * k, 0, noise: 1, noiseSeed: k)).ToList();   // 最远挪 30 像素 = 11.7%
        Assert.Equal(LiveAlign.MaxMargin, LiveAlign.Align(frames).Margin, 9);
    }

    [Fact]
    public void Shifted_MovesContentBack()
    {
        var a = Frame(0, 0);
        var b = Frame(-4, -3);   // 纹理往 (+4, +3) 挪了
        var back = b.Shifted(4, 3);
        Assert.True(GrayFrame.MeanAbsDiff(a, back, margin: 0.05) < 0.5);
        Assert.True(GrayFrame.MeanAbsDiff(a, b, margin: 0.05) > 3);
    }

    // ---------------- 循环 ----------------

    /// <summary>画面在一个周期里来回变（第 period 帧回到起点），中间一直在变。</summary>
    private static List<GrayFrame> Periodic(int n, int period, int size = 32)
    {
        var list = new List<GrayFrame>();
        for (int k = 0; k < n; k++)
        {
            double phase = 2 * Math.PI * k / period;
            var px = new float[size * size];
            for (int i = 0; i < px.Length; i++) px[i] = (float)(128 + 60 * Math.Sin(phase + i * 0.37));
            list.Add(new GrayFrame(size, size, px));
        }
        return list;
    }

    [Fact]
    public void Loop_PicksLongestSimilarPair()
    {
        // 30 帧/秒，周期 40 帧：首尾一样的对有 (i, i+40)，挑最长的那个（i+80 也一样像、更长）
        var frames = Periodic(90, 40);
        var c = LiveLoop.Find(frames, 30)!;
        Assert.Equal(80, c.End - c.Start);
        Assert.True(c.Seam < 0.05);
        Assert.False(c.PoorSeam);
    }

    [Fact]
    public void Loop_AtLeastMinLength()
    {
        // 周期 10 帧（0.33 秒）比最短的 1.2 秒短：挑的也至少 36 帧
        var c = LiveLoop.Find(Periodic(60, 10), 30)!;
        Assert.True(c.End - c.Start >= 36);
    }

    [Fact]
    public void Loop_TooFewFrames_Null()
    {
        Assert.Null(LiveLoop.Find(Periodic(LiveEffectRules.MinFrames - 1, 4), 15));
    }

    [Fact]
    public void Loop_PoorSeamFlagged()
    {
        // 一直往一个方向变（亮度越来越高），首尾怎么都不像
        var frames = Enumerable.Range(0, 40).Select(k => new GrayFrame(8, 8, Enumerable.Repeat((float)(k * 5), 64).ToArray())).ToList();
        var c = LiveLoop.Find(frames, 30)!;
        Assert.True(c.PoorSeam, $"seam {c.Seam}");
    }

    [Fact]
    public void LoopFrames_CrossfadeIntoStart()
    {
        // 第 10–40 帧，30 帧/秒：交叉淡化 9 帧，输出从第 19 帧开始，最后 9 帧混向第 11–19 帧之前的那几帧
        var f = LiveLoop.Frames(10, 40, 30);
        Assert.Equal(31 - 9, f.Count);
        Assert.Equal(BlendFrame.Plain(19), f[0]);
        var last = f[^1];
        Assert.Equal(40, last.A);
        Assert.Equal(18, last.B);          // 接下来放的是第 19 帧
        Assert.Equal(0.9, last.Weight, 9);
        var firstBlend = f[^9];
        Assert.Equal(32, firstBlend.A);
        Assert.Equal(10, firstBlend.B);
        Assert.Equal(0.1, firstBlend.Weight, 9);
        Assert.All(f.Take(f.Count - 9), x => Assert.Equal(0, x.Weight));
    }

    [Fact]
    public void LoopFrames_ShortSegmentLimitsCrossfade()
    {
        var f = LiveLoop.Frames(0, 6, 30);   // 7 帧：淡化最多 2 帧
        Assert.Equal(5, f.Count);
        Assert.Throws<ArgumentException>(() => LiveLoop.Frames(5, 5, 30));
    }

    // ---------------- 来回 ----------------

    [Fact]
    public void Bounce_ForwardThenBackWithoutRepeatingEnds()
    {
        Assert.Equal([0, 1, 2, 3, 2, 1], LiveBounce.Frames(4));
        Assert.Equal([0, 1], LiveBounce.Frames(2));
        Assert.Equal([0], LiveBounce.Frames(1));
        Assert.Empty(LiveBounce.Frames(0));
    }

    // ---------------- 长曝光 ----------------

    private static byte[] Bgra(int w, int h, byte b, byte g, byte r)
    {
        var p = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { p[i * 4] = b; p[i * 4 + 1] = g; p[i * 4 + 2] = r; p[i * 4 + 3] = 255; }
        return p;
    }

    [Fact]
    public void LongExposure_SameFramesUnchanged()
    {
        var le = new LongExposure(4, 3);
        for (int k = 0; k < 5; k++) le.Add(Bgra(4, 3, 10, 128, 250), 16);
        var r = le.Result();
        Assert.Equal(5, le.Count);
        Assert.Equal(new byte[] { 10, 128, 250, 255 }, r[..4]);
        Assert.Equal(new byte[] { 10, 128, 250, 255 }, r[^4..]);
    }

    [Fact]
    public void LongExposure_AveragesInLinearLight()
    {
        // 黑和白各一帧：线性平均是 0.5 → sRGB 188（直接平均是 128）
        var le = new LongExposure(2, 2);
        le.Add(Bgra(2, 2, 0, 0, 0), 8);
        le.Add(Bgra(2, 2, 255, 255, 255), 8);
        var r = le.Result();
        Assert.InRange(r[0], 187, 189);
        Assert.Equal(Math.Round(LongExposure.LinearToSrgb(0.5)), r[1]);
    }

    [Fact]
    public void LongExposure_HonoursStrideAndRejectsBadInput()
    {
        var le = new LongExposure(2, 2);
        var padded = new byte[2 * 12];   // 一行 12 字节（2 个像素 + 4 字节空）
        for (int y = 0; y < 2; y++) for (int x = 0; x < 2; x++) { padded[y * 12 + x * 4 + 2] = 200; padded[y * 12 + x * 4 + 3] = 255; padded[y * 12 + 8] = 77; }
        le.Add(padded, 12);
        var r = le.Result();
        Assert.Equal(200, r[2]);
        Assert.Equal(200, r[14]);
        Assert.Throws<InvalidOperationException>(() => new LongExposure(2, 2).Result());
        Assert.Throws<ArgumentException>(() => le.Add(new byte[4], 8));
    }

    [Fact]
    public void LinearConversions_RoundTrip()
    {
        for (int v = 0; v < 256; v += 17) Assert.Equal(v, LongExposure.LinearToSrgb(LongExposure.SrgbToLinear(v)), 6);
    }

    // ---------------- 哪些效果能用 ----------------

    [Fact]
    public void Rules_ShortVideoOnlyLiveAndBounce()
    {
        Assert.True(LiveEffectRules.IsAvailable(LiveEffect.Loop, 2.4, 70));
        Assert.True(LiveEffectRules.IsAvailable(LiveEffect.LongExposure, 1.0, 10));
        Assert.False(LiveEffectRules.IsAvailable(LiveEffect.Loop, 0.8, 24));
        Assert.False(LiveEffectRules.IsAvailable(LiveEffect.LongExposure, 2.0, 9));
        Assert.True(LiveEffectRules.IsAvailable(LiveEffect.Bounce, 0.5, 8));
        Assert.True(LiveEffectRules.IsAvailable(LiveEffect.Live, 0.5, 8));
    }

    [Fact]
    public void GrayFrame_FromBgraAveragesBlocks()
    {
        // 4×2 的图：左半黑、右半白，缩成 2×2
        var px = new byte[4 * 2 * 4];
        for (int y = 0; y < 2; y++) for (int x = 2; x < 4; x++) for (int c = 0; c < 3; c++) px[(y * 4 + x) * 4 + c] = 255;
        var g = GrayFrame.FromBgra(px, 4, 2, 16, size: 2);
        Assert.Equal(0, g[0, 0], 3);
        Assert.Equal(255, g[1, 1], 3);
    }

    // ---------------- 分析结果（第 2 步） ----------------

    private static LiveAnalysis Analysis(int frames, double fps, LiveLoopChoice? loop = null) => new(
        1440, 1080, [.. Enumerable.Range(0, frames).Select(i => TimeSpan.FromSeconds(i / fps))], LiveAlignment.None(frames), loop);

    [Fact]
    public void Analysis_DurationAndFps()
    {
        var a = Analysis(90, 30);
        Assert.Equal(3.0, a.DurationSec, 3);
        Assert.Equal(30, a.Fps, 3);
        Assert.Equal(30, a.OutputFps);
        // 可变帧率（2026 年的 HEVC）：平均 29.5 帧 → 输出 30 帧（取整）
        Assert.Equal(29, Analysis(70, 29.4).OutputFps);
        Assert.Equal(15, Analysis(27, 15).OutputFps);
    }

    [Fact]
    public void Analysis_Sequences()
    {
        var a = Analysis(30, 15, new LiveLoopChoice(2, 25, 1.0));
        // 来回：0…29 再 28…1
        var bounce = a.Sequence(LiveEffect.Bounce);
        Assert.Equal(58, bounce.Count);
        Assert.Equal(BlendFrame.Plain(29), bounce[29]);
        Assert.Equal(BlendFrame.Plain(1), bounce[^1]);
        // 循环：和 LiveLoop.Frames 一样
        Assert.Equal(LiveLoop.Frames(2, 25, a.Fps), a.Sequence(LiveEffect.Loop));
    }

    [Fact]
    public void Analysis_Availability()
    {
        Assert.True(Analysis(90, 30, new LiveLoopChoice(0, 60, 1)).IsAvailable(LiveEffect.Loop));
        // 找不到循环点（太短）就不能循环；来回、长曝光照样能
        var noLoop = Analysis(90, 30);
        Assert.False(noLoop.IsAvailable(LiveEffect.Loop));
        Assert.True(noLoop.IsAvailable(LiveEffect.Bounce));
        Assert.True(noLoop.IsAvailable(LiveEffect.LongExposure));
        // 不到 1 秒：只有实况和来回
        var tiny = Analysis(20, 30);
        Assert.False(tiny.IsAvailable(LiveEffect.LongExposure));
        Assert.True(tiny.IsAvailable(LiveEffect.Bounce));
    }

    [Fact]
    public void Analysis_ExportRepeatsToAboutSixSeconds()
    {
        // 循环一遍 1.5 秒（30 帧/秒 45 帧）：重复 4 遍 = 6 秒
        var a = Analysis(90, 30, new LiveLoopChoice(0, 53, 1));
        Assert.Equal(45, a.Sequence(LiveEffect.Loop).Count);
        Assert.Equal(4, a.RepeatFor(LiveEffect.Loop, 6));
        // 来回一遍已经 5.9 秒：一遍
        Assert.Equal(1, a.RepeatFor(LiveEffect.Bounce, 6));
    }

    // ---------------- 缓存文件名 ----------------

    private const string Video = @"C:\Photos\IMG_0001.MOV";

    [Fact]
    public void Files_EditChangesClipButNotLongExposure()
    {
        var plain = new EditRecipe();
        var bright = new EditRecipe { Adjust = new Adjustments { Exposure = 0.5 } };
        var loopA = LiveEffectFiles.NameFor(Video, 100, 5, LiveEffect.Loop, plain)!;
        var loopB = LiveEffectFiles.NameFor(Video, 100, 5, LiveEffect.Loop, bright)!;
        Assert.EndsWith(".mp4", loopA);
        Assert.NotEqual(loopA, loopB);
        // 长曝光是原图：编辑不影响
        Assert.Equal(LiveEffectFiles.NameFor(Video, 100, 5, LiveEffect.LongExposure, plain),
            LiveEffectFiles.NameFor(Video, 100, 5, LiveEffect.LongExposure, bright));
        Assert.EndsWith(".png", LiveEffectFiles.NameFor(Video, 100, 5, LiveEffect.LongExposure, plain));
        Assert.Null(LiveEffectFiles.NameFor(Video, 100, 5, LiveEffect.Live, plain));
    }

    [Fact]
    public void Files_KeyFrameRetouchAndEffectDontChangeClip()
    {
        var a = new EditRecipe { LiveEffect = LiveEffect.Loop, Adjust = new Adjustments { Exposure = 0.3 } };
        var b = a with { KeyFrameMs = 1200, Retouch = new RetouchSettings { Strokes = [new RetouchStroke { Points = [0.1, 0.1], Radius = 0.01 }] } };
        Assert.Equal(LiveEffectFiles.NameFor(Video, 1, 1, LiveEffect.Loop, a), LiveEffectFiles.NameFor(Video, 1, 1, LiveEffect.Loop, b));
        // 循环和来回是两个文件
        Assert.NotEqual(LiveEffectFiles.NameFor(Video, 1, 1, LiveEffect.Loop, a), LiveEffectFiles.NameFor(Video, 1, 1, LiveEffect.Bounce, a));
    }

    [Fact]
    public void Files_VideoChangeMakesNewName()
    {
        var r = new EditRecipe();
        Assert.NotEqual(LiveEffectFiles.NameFor(Video, 100, 5, LiveEffect.Bounce, r), LiveEffectFiles.NameFor(Video, 100, 6, LiveEffect.Bounce, r));
        Assert.NotEqual(LiveEffectFiles.NameFor(Video, 100, 5, LiveEffect.Bounce, r), LiveEffectFiles.NameFor(Video, 101, 5, LiveEffect.Bounce, r));
    }

    [Fact]
    public void Files_PrefixesFindAllOfOneVideo()
    {
        var r = new EditRecipe();
        string all = LiveEffectFiles.AllOf(Video);
        foreach (var e in new[] { LiveEffect.Loop, LiveEffect.Bounce, LiveEffect.LongExposure })
        {
            var name = LiveEffectFiles.NameFor(Video, 1, 1, e, r)!;
            Assert.StartsWith(all, name);
            Assert.StartsWith(LiveEffectFiles.SameEffect(Video, e), name);
        }
        // 路径不分大小写；别的视频不沾边
        Assert.Equal(all, LiveEffectFiles.AllOf(Video.ToUpperInvariant()));
        Assert.NotEqual(all, LiveEffectFiles.AllOf(@"C:\Photos\IMG_0002.MOV"));
        Assert.False(LiveEffectFiles.SameEffect(Video, LiveEffect.Loop).StartsWith(LiveEffectFiles.SameEffect(Video, LiveEffect.Bounce)));
    }

    [Fact]
    public void Recipe_UsesLiveVideo()
    {
        Assert.False(new EditRecipe().UsesLiveVideo);
        Assert.False(new EditRecipe { LiveEffect = LiveEffect.Loop }.UsesLiveVideo);   // 循环的照片还是原照片
        Assert.True(new EditRecipe { KeyFrameMs = 500 }.UsesLiveVideo);
        Assert.True(new EditRecipe { LiveEffect = LiveEffect.LongExposure }.UsesLiveVideo);
        Assert.Null(new EditRecipe { LiveEffect = LiveEffect.LongExposure, KeyFrameMs = 500 }.SourceKeyFrameMs);
    }
}
