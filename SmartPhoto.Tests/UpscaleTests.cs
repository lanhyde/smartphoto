using SmartPhoto.Core;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Upscaling;

namespace SmartPhoto.Tests;

/// <summary>放大照片第 1 步（docs/design/upscale.md）：切块、尺寸上限、拼接、取消、文件名、重复判断。</summary>
public sealed class UpscaleTests
{
    /// <summary>每个像素都不一样的图，错一个像素就能看出来。alpha 故意不是 255。</summary>
    internal static BgraImage Noise(int w, int h, int seed = 1)
    {
        var p = new byte[w * h * 4];
        new Random(seed).NextBytes(p);
        return new BgraImage(p, w, h);
    }

    /// <summary>假模型：最近邻放大 4 倍。</summary>
    private sealed class Nearest : IUpscaleModel
    {
        public int Calls;
        public Action? OnCall;

        public void Predict(float[] input, float[] output)
        {
            Calls++;
            OnCall?.Invoke();
            const int S = UpscalePlanner.InputSize, D = S * IUpscaleModel.Scale;
            Assert.Equal(3 * S * S, input.Length);
            Assert.Equal(3 * D * D, output.Length);
            for (int c = 0; c < 3; c++)
                for (int y = 0; y < D; y++)
                    for (int x = 0; x < D; x++)
                        output[(c * D + y) * D + x] = input[(c * S + y / 4) * S + x / 4];
        }
    }

    private sealed class Constant(float value) : IUpscaleModel
    {
        public void Predict(float[] input, float[] output) => Array.Fill(output, value);
    }

    private sealed class Reports : IProgress<double>
    {
        public List<double> Values { get; } = [];
        public void Report(double value) => Values.Add(value);
    }

    private static byte[] NearestOf(BgraImage img, int x0, int y0, int w, int h, int scale)
    {
        var p = new byte[w * scale * h * scale * 4];
        for (int y = 0; y < h * scale; y++)
            for (int x = 0; x < w * scale; x++)
            {
                int s = ((y0 + y / scale) * img.Width + x0 + x / scale) * 4, d = (y * w * scale + x) * 4;
                p[d] = img.Pixels[s]; p[d + 1] = img.Pixels[s + 1]; p[d + 2] = img.Pixels[s + 2]; p[d + 3] = 255;
            }
        return p;
    }

    // ---------------- 切块和尺寸 ----------------

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(256, 256, 1)]
    [InlineData(257, 256, 2)]
    [InlineData(100, 700, 3)]
    [InlineData(1080, 1440, 30)]
    public void Tiles_CoverEverythingOnce(int w, int h, int count)
    {
        var tiles = UpscalePlanner.Tiles(w, h);
        Assert.Equal(count, tiles.Count);
        var hits = new int[w * h];
        foreach (var t in tiles)
        {
            Assert.InRange(t.Width, 1, UpscalePlanner.TileSize);
            Assert.InRange(t.Height, 1, UpscalePlanner.TileSize);
            for (int y = t.Y; y < t.Y + t.Height; y++)
                for (int x = t.X; x < t.X + t.Width; x++) hits[y * w + x]++;
        }
        Assert.All(hits, n => Assert.Equal(1, n));
    }

    [Theory]
    [InlineData(5000, 5000, 2, true)]     // 正好 1 亿
    [InlineData(5001, 5000, 2, false)]
    [InlineData(2500, 2500, 4, true)]
    [InlineData(2501, 2500, 4, false)]
    [InlineData(20000, 300, 2, true)]
    [InlineData(20000, 300, 4, false)]    // 像素没超，但一边超过 JPEG 的上限
    [InlineData(100, 100, 3, false)]
    [InlineData(0, 100, 2, false)]
    [InlineData(int.MaxValue, int.MaxValue, 4, false)]
    public void CanUpscale_Limits(int w, int h, int scale, bool expected) =>
        Assert.Equal(expected, UpscalePlanner.CanUpscale(w, h, scale));

    [Fact]
    public void Scales_TwoIsTheDefault() => Assert.Equal([2, 4], UpscalePlanner.Scales);

    [Theory]
    [InlineData(4000, 1499, false)]
    [InlineData(4000, 1500, true)]
    [InlineData(1500, 4000, true)]
    public void AlreadySharp_LooksAtTheShortSide(int w, int h, bool expected) =>
        Assert.Equal(expected, UpscalePlanner.IsAlreadySharp(w, h));

    // ---------------- 拼接 ----------------

    [Theory]
    [InlineData(1, 1, 4)]
    [InlineData(40, 30, 2)]
    [InlineData(256, 256, 4)]
    [InlineData(300, 517, 2)]
    [InlineData(513, 300, 4)]
    public void Run_StitchesWithoutShifts(int w, int h, int scale)
    {
        var img = Noise(w, h);
        var r = UpscaleEngine.Run(img, scale, new Nearest());
        Assert.Equal((w * scale, h * scale), (r.Width, r.Height));
        Assert.True(r.Pixels.AsSpan().SequenceEqual(NearestOf(img, 0, 0, w, h, scale)));
    }

    [Fact]
    public void RunRegion_IsTheSameAsCroppingTheWhole()
    {
        var img = Noise(400, 350);
        var r = UpscaleEngine.RunRegion(img, 90, 60, 280, 200, 2, new Nearest());
        Assert.Equal((560, 400), (r.Width, r.Height));
        Assert.True(r.Pixels.AsSpan().SequenceEqual(NearestOf(img, 90, 60, 280, 200, 2)));
    }

    [Fact]
    public void RunRegion_RejectsOutOfBounds()
    {
        var img = Noise(100, 100);
        Assert.Throws<ArgumentOutOfRangeException>(() => UpscaleEngine.RunRegion(img, -1, 0, 10, 10, 2, new Nearest()));
        Assert.Throws<ArgumentOutOfRangeException>(() => UpscaleEngine.RunRegion(img, 95, 0, 10, 10, 2, new Nearest()));
        Assert.Throws<ArgumentOutOfRangeException>(() => UpscaleEngine.RunRegion(img, 0, 95, 10, 10, 2, new Nearest()));
        Assert.Throws<ArgumentOutOfRangeException>(() => UpscaleEngine.Run(img, 3, new Nearest()));
    }

    [Theory]
    [InlineData(-0.3f, 0)]
    [InlineData(1.4f, 255)]
    [InlineData(0.5f, 128)]
    public void Run_ClampsModelOutput(float value, int expected)
    {
        foreach (int scale in UpscalePlanner.Scales)
        {
            var r = UpscaleEngine.Run(Noise(8, 8), scale, new Constant(value));
            Assert.Equal([(byte)expected, (byte)expected, (byte)expected, 255], r.Pixels[..4]);
        }
    }

    [Fact]
    public void Run_ReportsProgressPerTile()
    {
        var p = new Reports();
        UpscaleEngine.Run(Noise(600, 300), 2, new Nearest(), p);
        Assert.Equal(6, p.Values.Count);
        Assert.Equal(p.Values.Order(), p.Values);
        Assert.Equal(1.0, p.Values[^1]);
    }

    [Fact]
    public void Run_StopsAtTheNextTileWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        var m = new Nearest();
        m.OnCall = () => { if (m.Calls == 2) cts.Cancel(); };
        Assert.Throws<OperationCanceledException>(() => UpscaleEngine.Run(Noise(600, 600), 2, m, null, cts.Token));
        Assert.Equal(2, m.Calls);
    }

    // ---------------- 文件名 ----------------

    [Fact]
    public void UniquePath_NextToTheOriginal()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Next(string source, int scale)
        {
            var path = UpscaleNaming.UniquePath(source, scale, used.Contains);
            used.Add(path);
            return path;
        }
        Assert.Equal(@"D:\照片\IMG_1_2x.jpg", Next(@"D:\照片\IMG_1.HEIC", 2));
        Assert.Equal(@"D:\照片\IMG_1_2x (2).jpg", Next(@"D:\照片\IMG_1.HEIC", 2));
        Assert.Equal(@"D:\照片\IMG_1_2x (3).jpg", Next(@"D:\照片\IMG_1.HEIC", 2));
        Assert.Equal(@"D:\照片\IMG_1_4x.jpg", Next(@"D:\照片\IMG_1.HEIC", 4));
        Assert.Equal(@"D:\照片\a.b_2x.jpg", Next(@"D:\照片\a.b.jpg", 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Next(@"D:\照片\IMG_1.HEIC", 3));
    }

    [Theory]
    [InlineData("IMG_1_2x", "IMG_1")]
    [InlineData("IMG_1_4X", "IMG_1")]
    [InlineData("IMG_1_2x (12)", "IMG_1")]
    [InlineData("IMG (2)_2x", "IMG (2)")]
    [InlineData("IMG_1_2x_4x", "IMG_1_2x")]
    [InlineData(@"2026\旅行\a_2x", @"2026\旅行\a")]
    [InlineData("IMG_1", null)]
    [InlineData("IMG_1 (2)", null)]
    [InlineData("IMG_1_3x", null)]
    [InlineData("IMG_12x", null)]
    [InlineData("IMG_1_2x (a)", null)]
    [InlineData("IMG_1_2x ()", null)]
    [InlineData("_2x", null)]
    [InlineData(@"2026\_2x", null)]
    [InlineData("", null)]
    public void SourceStem_RecognizesOnlyOurNames(string stem, string? expected) =>
        Assert.Equal(expected, UpscaleNaming.SourceStem(stem));

    [Fact]
    public void SourceStem_UndoesUniquePath()
    {
        foreach (int scale in UpscalePlanner.Scales)
        {
            var path = UpscaleNaming.UniquePath(@"D:\p\猫 (3).png", scale, p => !p.EndsWith("(2).jpg"));
            Assert.Equal(@"D:\p\猫 (3)", UpscaleNaming.SourceStem(Path.ChangeExtension(path, null)));
        }
    }

    // ---------------- 重复判断 ----------------

    internal static DuplicateCandidate Photo(long id, string rel, int size = 1000, long folder = 1, byte[]? fingerprint = null, bool capture = true) => new()
    {
        Id = id,
        FolderId = folder,
        FolderPath = $@"D:\Photos{folder}",
        RelativePath = rel,
        FileSize = fingerprint is null ? 1_000_000 + id : 5_000,
        ContentFingerprint = fingerprint,
        Format = "jpg",
        TakenAt = new DateTime(2026, 5, 31, 14, 0, 0),
        TakenAtSource = capture ? TakenAtSource.ExifOriginal : TakenAtSource.FileModified,
        Width = size,
        Height = size,
        PhashState = PhashState.Ready,
        Phash = 0x1234_5678_9ABC_DEF0,
    };

    internal static long[][] Groups(params DuplicateCandidate[] photos) =>
        DuplicateFinder.Find(photos).Select(g => g.Members.Select(m => m.Id).Order().ToArray()).ToArray();

    [Fact]
    public void Duplicates_WithoutTheRuleTheBiggerOneWouldBeKept()
    {
        // 名字认不出来时就是这样：说明下面几条测的真的是名字的规则
        var g = Assert.Single(DuplicateFinder.Find([Photo(1, "a.jpg"), Photo(2, "b.jpg", 2000)]));
        Assert.Equal(DuplicateKind.Version, g.Kind);
        Assert.Equal(2, g.Members[0].Id);
    }

    [Theory]
    [InlineData("a_2x.jpg")]
    [InlineData("A_4X (2).JPG")]
    [InlineData("a_2x_2x.jpg")]   // 放大过的又放大，中间那张删了
    public void Duplicates_UpscaledPhotoIsNotADuplicateOfItsOriginal(string name) =>
        Assert.Empty(Groups(Photo(1, "a.heic"), Photo(2, name, 2000)));

    [Fact]
    public void Duplicates_BothScalesAndTheOriginal() =>
        Assert.Empty(Groups(Photo(1, "a.jpg"), Photo(2, "a_2x.jpg", 2000), Photo(3, "a_4x.jpg", 4000)));

    [Fact]
    public void Duplicates_AnotherVersionDoesNotPullTheUpscaledPhotoIn() =>
        Assert.Equal([[1, 3]], Groups(Photo(1, "a.jpg"), Photo(2, "a_2x.jpg", 2000), Photo(3, "wechat.jpg", 500, capture: false)));

    [Fact]
    public void Duplicates_NameAloneIsNotEnough()
    {
        Assert.Equal([[1, 2]], Groups(Photo(1, "a.jpg"), Photo(2, "b_2x.jpg", 2000)));              // 旁边没有 b
        Assert.Equal([[1, 2]], Groups(Photo(1, "a.jpg"), Photo(2, "a_2x.jpg", 2000, folder: 2)));   // 别的图库文件夹
        Assert.Equal([[1, 2]], Groups(Photo(1, @"x\a.jpg"), Photo(2, @"y\a_2x.jpg", 2000)));        // 别的子文件夹
    }

    [Fact]
    public void Duplicates_IdenticalFilesAreStillFound()
    {
        byte[] same = [1, 2, 3];
        Assert.Equal([[2, 3]], Groups(Photo(1, "a.jpg"), Photo(2, "a_2x.jpg", 2000, fingerprint: same), Photo(3, "copy.jpg", 2000, fingerprint: same)));
    }
}

/// <summary>仓库里的真模型（Assets/models，Git LFS）。CI 没有显卡时 DirectML 那一条退回 CPU，照样能过。</summary>
public sealed class UpscaleModelTests
{
    private static string ModelDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Assets", "models");
            if (File.Exists(Path.Combine(candidate, "models.json"))) return candidate;
        }
        throw new DirectoryNotFoundException("Assets/models");
    }

    /// <summary>有渐变、有硬边的图。</summary>
    private static BgraImage Scene(int w, int h)
    {
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bool box = (x / 23 + y / 17) % 2 == 0;
                p[o] = (byte)(x * 200 / w + 20);
                p[o + 1] = (byte)(box ? 200 : 60);
                p[o + 2] = (byte)(y * 200 / h + 20);
                p[o + 3] = 255;
            }
        return new BgraImage(p, w, h);
    }

    private static int MaxDiff(BgraImage a, BgraImage b)
    {
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        int max = 0;
        for (int i = 0; i < a.Pixels.Length; i++) max = Math.Max(max, Math.Abs(a.Pixels[i] - b.Pixels[i]));
        return max;
    }

    [Fact]
    public void RealModel_KeepsThePictureAndHasNoSeams()
    {
        using var m = UpscaleModel.Load(ModelDir(), preferGpu: false);
        Assert.Equal(InferenceDevice.Cpu, m.Device);
        var img = Scene(300, 120);
        var whole = UpscaleEngine.Run(img, 2, m);   // 两块，接缝在 x = 256
        Assert.Equal((600, 240), (whole.Width, whole.Height));

        // 颜色没有乱（通道没有弄反）：每个通道和原图的平均差很小
        for (int c = 0; c < 3; c++)
        {
            double sum = 0;
            for (int y = 0; y < whole.Height; y++)
                for (int x = 0; x < whole.Width; x++)
                    sum += Math.Abs(whole.Pixels[(y * whole.Width + x) * 4 + c] - img.Pixels[(y / 2 * img.Width + x / 2) * 4 + c]);
            Assert.True(sum / (whole.Width * whole.Height) < 12, $"通道 {c} 平均差 {sum / (whole.Width * whole.Height):F1}");
        }

        // 把接缝那一带放在一块的中间再算一次：和切开算的一样
        var middle = UpscaleEngine.RunRegion(img, 200, 0, 100, 120, 2, m);
        var crop = new byte[200 * 240 * 4];
        for (int y = 0; y < 240; y++) Array.Copy(whole.Pixels, (y * 600 + 400) * 4, crop, y * 200 * 4, 200 * 4);
        Assert.InRange(MaxDiff(new BgraImage(crop, 200, 240), middle), 0, 1);
    }

    [Fact]
    public void RealModel_GpuMatchesCpu()
    {
        using var gpu = UpscaleModel.Load(ModelDir());
        using var cpu = UpscaleModel.Load(ModelDir(), preferGpu: false);
        var img = Scene(200, 150);
        Assert.InRange(MaxDiff(UpscaleEngine.Run(img, 4, gpu), UpscaleEngine.Run(img, 4, cpu)), 0, 2);
    }

    [Fact]
    public void Load_WithoutFilesSaysUnavailable()
    {
        using var dir = new Support.TempDir();
        Assert.Throws<UpscaleModelUnavailableException>(() => UpscaleModel.Load(dir.Path));
    }
}
