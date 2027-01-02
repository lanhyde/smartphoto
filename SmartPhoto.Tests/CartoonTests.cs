using System.Diagnostics;
using System.Text;
using SmartPhoto.Core;
using SmartPhoto.Core.Cartoon;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Ml;
using SmartPhoto.Core.Upscaling;

namespace SmartPhoto.Tests;

/// <summary>卡通化（生成式）第 1 步（docs/design/cartoon-generative.md）：尺寸、提示词、显卡判断、参数、输出解析、进度、模型包、文件名、重复判断。</summary>
public sealed class CartoonTests
{
    // ---------------- 尺寸 ----------------

    [Theory]
    [InlineData(3024, 4032, 768, 1024, 1440, 1920)]      // 手机照片
    [InlineData(4032, 3024, 1024, 768, 1920, 1440)]
    [InlineData(6000, 4000, 1152, 768, 2160, 1440)]
    [InlineData(3840, 2160, 1264, 704, 2503, 1408)]      // 16 : 9：像素数先到上限
    [InlineData(5000, 2000, 1488, 592, 2960, 1184)]      // 最长的
    [InlineData(1000, 1000, 768, 768, 1000, 1000)]       // 不比原图大
    [InlineData(600, 800, 608, 800, 600, 800)]           // 短边在 512–768 之间：差不多按原大小画
    [InlineData(300, 400, 512, 688, 300, 400)]           // 小照片：按 512 画，结果还是原来的大小
    [InlineData(1, 1, 512, 512, 1, 1)]
    public void Sizes(int w, int h, int workW, int workH, int resultW, int resultH)
    {
        Assert.Equal((workW, workH), CartoonPlanner.WorkSize(w, h));
        Assert.Equal((resultW, resultH), CartoonPlanner.ResultSize(w, h));
    }

    [Fact]
    public void Sizes_AlwaysWithinTheLimits()
    {
        var random = new Random(3);
        for (int i = 0; i < 5000; i++)
        {
            int w = random.Next(1, 9000), h = random.Next(1, 9000);
            if (!CartoonPlanner.CanDraw(w, h)) continue;
            var (ww, wh) = CartoonPlanner.WorkSize(w, h);
            Assert.Equal((0, 0), (ww % 16, wh % 16));
            Assert.InRange(Math.Min(ww, wh), 500, 768);
            Assert.InRange(ww * wh, 512 * 500, CartoonPlanner.MaxWorkPixels);
            Assert.InRange((double)ww / wh / ((double)w / h), 0.97, 1.03);
            var (rw, rh) = CartoonPlanner.ResultSize(w, h);
            Assert.InRange(rw, 1, Math.Min(w, ww * 2));
            Assert.InRange(rh, 1, Math.Min(h, wh * 2));
            Assert.InRange(Math.Min(rw, rh), 1, 1440);
            Assert.InRange(Math.Abs(rw - (double)rh * w / h), 0, 0.51 + 0.51 * w / h);   // 比例和原图一样，只差取整
        }
    }

    [Theory]
    [InlineData(2500, 1000, true)]
    [InlineData(1000, 2500, true)]
    [InlineData(2501, 1000, false)]
    [InlineData(1000, 2501, false)]
    public void Sizes_VeryLongPicturesAreNotOffered(int w, int h, bool ok)
    {
        Assert.Equal(ok, CartoonPlanner.CanDraw(w, h));
        if (!ok) Assert.Throws<ArgumentOutOfRangeException>(() => CartoonPlanner.WorkSize(w, h));
    }

    [Fact]
    public void Sizes_TheUpscalerIsForAnimeAnd3DWhenTheResultIsBigger()
    {
        Assert.True(CartoonPlanner.UsesUpscaler(CartoonStyle.Anime, 3024, 4032));
        Assert.True(CartoonPlanner.UsesUpscaler(CartoonStyle.ThreeD, 3024, 4032));
        Assert.False(CartoonPlanner.UsesUpscaler(CartoonStyle.Sketch, 3024, 4032));
        Assert.False(CartoonPlanner.UsesUpscaler(CartoonStyle.Anime, 600, 800));
    }

    // ---------------- 照片里有什么 ----------------

    private static BgraImage Plain(byte r, byte g, byte b, int w = 300, int h = 300)
    {
        var p = new byte[w * h * 4];
        for (int i = 0; i < p.Length; i += 4) (p[i], p[i + 1], p[i + 2], p[i + 3]) = (b, g, r, 255);
        return new BgraImage(p, w, h);
    }

    private static Detection Box(FaceKind kind, float x, float y, float w, float h) => new(kind, x, y, w, h, 0.9f, []);
    private static Detection Face(float x, float y, float w) => Box(FaceKind.Person, x, y, w, w * 1.2f);

    [Fact]
    public void Scene_PeopleAndPets()
    {
        var img = Plain(128, 128, 128);
        var cat = Box(FaceKind.Cat, 100, 100, 100, 100);
        Assert.Equal(new(false, false, false, false), CartoonScene.From(img, [], []));
        Assert.Equal(new(true, false, false, false), CartoonScene.From(img, [Face(10, 10, 20)], []));
        Assert.False(CartoonScene.From(img, [Face(10, 10, 19)], []).HasPeople);                 // 太小：风景里认错的
        Assert.Equal(new(false, true, false, false), CartoonScene.From(img, [Face(130, 120, 40)], [cat]));   // 猫的脸
        Assert.Equal(new(true, true, false, false), CartoonScene.From(img, [Face(130, 120, 40), Face(10, 10, 40)], [cat]));
    }

    [Theory]
    [InlineData(55, true)]
    [InlineData(57, false)]
    public void Scene_Dark(byte gray, bool dark) => Assert.Equal(dark, CartoonScene.From(Plain(gray, gray, gray), [], []).Dark);

    /// <summary>框里上下两半两种颜色。</summary>
    private static bool BlackAndWhite((byte R, byte G, byte B) top, (byte R, byte G, byte B) bottom, float topShare = 0.5f)
    {
        var img = Plain(90, 140, 60);
        for (int y = 100; y < 200; y++)
            for (int x = 100; x < 200; x++)
            {
                var (r, g, b) = y < 100 + 100 * topShare ? top : bottom;
                int o = (y * 300 + x) * 4;
                (img.Pixels[o], img.Pixels[o + 1], img.Pixels[o + 2]) = (b, g, r);
            }
        return CartoonScene.From(img, [], [Box(FaceKind.Dog, 0, 0, 30, 30), Box(FaceKind.Cat, 100, 100, 100, 100)]).BlackAndWhitePet;
    }

    [Fact]
    public void Scene_OnlyBlackAndWhiteFurIsNamed()
    {
        (byte, byte, byte) black = (30, 28, 32), white = (225, 220, 215), orange = (215, 130, 60), brown = (120, 80, 50), gray = (120, 120, 122);
        Assert.True(BlackAndWhite(black, white));
        Assert.True(BlackAndWhite(white, black));
        Assert.False(BlackAndWhite(black, black));
        Assert.False(BlackAndWhite(white, white));
        Assert.False(BlackAndWhite(gray, white));
        Assert.False(BlackAndWhite(orange, white));
        Assert.False(BlackAndWhite(black, brown));
        Assert.False(BlackAndWhite(black, white, 0.2f));   // 黑的太少
    }

    [Fact]
    public void Scene_BoxesOutsideThePictureAreFine()
    {
        var img = Plain(128, 128, 128);
        Assert.True(CartoonScene.From(img, [], [Box(FaceKind.Cat, -50, -50, 500, 500)]).HasPets);
        Assert.False(CartoonScene.From(img, [], [Box(FaceKind.Cat, 299.5f, 10, 0.2f, 0.2f)]).BlackAndWhitePet);
        Assert.False(CartoonScene.From(img, [], [Box(FaceKind.Cat, 400, 400, 10, 10)]).BlackAndWhitePet);
    }

    // ---------------- 提示词 ----------------

    private static readonly CartoonScene View = new(false, false, false, false), People = View with { HasPeople = true }, Pet = View with { HasPets = true };

    /// <summary>和第 0 步看过对照图的写法（tools/cartoon/gen/final.py）一个字都不差。</summary>
    [Fact]
    public void Prompt_IsExactlyWhatWasTested()
    {
        static string P(string look, string facts = "") => $"Change the style of this image to {look}. Keep everything else the same.{facts}";
        const string Anime = "a full-color Japanese anime movie still with clean line art", Sketch = "a detailed black and white pencil sketch on white paper";
        const string Night = " It is night.", Fur = " The animal is black and white.";

        foreach (var s in new[] { View, People, Pet })
        {
            Assert.Equal(P(Anime), CartoonPrompt.For(CartoonStyle.Anime, s));
            Assert.Equal(P(Sketch), CartoonPrompt.For(CartoonStyle.Sketch, s));
            Assert.Equal(P(Anime, Night), CartoonPrompt.For(CartoonStyle.Anime, s with { Dark = true }));
            Assert.Equal(P(Sketch), CartoonPrompt.For(CartoonStyle.Sketch, s with { Dark = true }));
        }
        Assert.Equal(P("a bright 3D animated movie still with soft natural light"), CartoonPrompt.For(CartoonStyle.ThreeD, View));
        Assert.Equal(P("a bright 3D animated movie still with stylized cartoon characters and soft natural light"), CartoonPrompt.For(CartoonStyle.ThreeD, People));
        Assert.Equal(P("a bright 3D animated movie still with a stylized cartoon animal and soft natural light"), CartoonPrompt.For(CartoonStyle.ThreeD, Pet));
        Assert.Equal(P("a 3D animated movie still", Night), CartoonPrompt.For(CartoonStyle.ThreeD, View with { Dark = true }));
        Assert.Equal(P("a 3D animated movie still with stylized cartoon characters", Night), CartoonPrompt.For(CartoonStyle.ThreeD, People with { Dark = true }));

        var bw = Pet with { BlackAndWhitePet = true };
        Assert.Equal(P(Anime, Fur), CartoonPrompt.For(CartoonStyle.Anime, bw));
        Assert.Equal(P(Sketch, Fur), CartoonPrompt.For(CartoonStyle.Sketch, bw));
        Assert.Equal(P(Anime, Night + Fur), CartoonPrompt.For(CartoonStyle.Anime, bw with { Dark = true }));
        // 人和猫狗都有：只说人
        Assert.Equal(CartoonPrompt.For(CartoonStyle.ThreeD, People), CartoonPrompt.For(CartoonStyle.ThreeD, People with { HasPets = true }));
    }

    // ---------------- 显卡 ----------------

    /// <summary>GTX 1080 + 核显的开发机上真实的输出。</summary>
    private static readonly string[] DevMachine =
    [
        "ggml_vulkan: Found 2 Vulkan devices:",
        "ggml_vulkan: 0 = NVIDIA GeForce GTX 1080 (NVIDIA) | uma: 0 | rebar: 0 | fp16: 0 | bf16: 0 | warp size: 32 | shared memory: 49152 | int dot: 1 | matrix cores: none",
        "ggml_vulkan: 1 = Intel(R) UHD Graphics 630 (Intel Corporation) | uma: 1 | rebar: 1 | fp16: 1 | bf16: 0 | warp size: 32 | shared memory: 32768 | int dot: 0 | matrix cores: none",
        @"load_backend: loaded Vulkan backend from C:\x\ggml-vulkan.dll",
        "Vulkan0\tNVIDIA GeForce GTX 1080",
        "Vulkan1\tIntel(R) UHD Graphics 630",
        "CPU\tIntel(R) Core(TM) i7-8700K CPU @ 3.70GHz",
    ];

    private const long GB = 1L << 30, MB = 1L << 20;
    private static VulkanDevice Discrete(string name, int n = 0) => new($"Vulkan{n}", name, false);

    [Fact]
    public void Gpu_ReadsTheDeviceList()
    {
        VulkanDevice[] expected = [new("Vulkan0", "NVIDIA GeForce GTX 1080", false), new("Vulkan1", "Intel(R) UHD Graphics 630", true)];
        Assert.Equal(expected, CartoonGpu.ParseDevices(DevMachine));
        Assert.Equal(expected, CartoonGpu.ParseDevices(DevMachine.Reverse()).Reverse());
        Assert.Empty(CartoonGpu.ParseDevices([]));
        Assert.Empty(CartoonGpu.ParseDevices(["CPU\tSome CPU", "error: no vulkan"]));
    }

    [Fact]
    public void Gpu_PicksTheDiscreteOne()
    {
        var gpu = CartoonGpu.Check(CartoonGpu.ParseDevices(DevMachine), [new("Intel(R) UHD Graphics 630", 128 * MB), new("NVIDIA GeForce GTX 1080", 8080 * MB)], 64 * GB);
        Assert.Equal(new(CartoonSupport.Ok, Discrete("NVIDIA GeForce GTX 1080"), 8080 * MB), gpu);
    }

    [Fact]
    public void Gpu_NoneOrOnlyIntegrated()
    {
        Assert.Equal(new(CartoonSupport.NoDiscreteGpu, null, 0), CartoonGpu.Check([], [new("Microsoft Basic Render Driver", 0)], 64 * GB));
        // 核显在 BIOS 里分了很多显存也不算
        Assert.Equal(CartoonSupport.NoDiscreteGpu,
            CartoonGpu.Check([new("Vulkan0", "AMD Radeon(TM) Graphics", true)], [new("AMD Radeon(TM) Graphics", 16 * GB)], 64 * GB).Support);
    }

    [Theory]
    [InlineData(5980, 16200, CartoonSupport.Ok)]                     // 「6 GB」显卡、「16 GB」内存实际报告的数
    [InlineData(5980, 14300, CartoonSupport.Ok)]                     // 核显又占了一些内存
    [InlineData(4040, 16200, CartoonSupport.NotEnoughVideoMemory)]
    [InlineData(4040, 8000, CartoonSupport.NotEnoughVideoMemory)]
    [InlineData(8080, 12200, CartoonSupport.NotEnoughMemory)]
    public void Gpu_Limits(long videoMB, long memoryMB, CartoonSupport expected)
    {
        var gpu = CartoonGpu.Check([Discrete("A")], [new("A", videoMB * MB)], memoryMB * MB);
        Assert.Equal((expected, "A", videoMB * MB), (gpu.Support, gpu.Device?.Name, gpu.VideoMemory));
    }

    [Fact]
    public void Gpu_SeveralDiscrete_TheBiggestWins()
    {
        GpuAdapter[] adapters = [new("A", 4 * GB), new("B", 12 * GB), new("C", 12 * GB)];
        Assert.Equal("Vulkan1", CartoonGpu.Check([Discrete("A"), Discrete("B", 1), Discrete("C", 2)], adapters, 32 * GB).Device?.Id);
    }

    [Fact]
    public void Gpu_NamesThatDifferALittle()
    {
        Assert.Equal(16 * GB, CartoonGpu.Check([Discrete("Intel(R) Arc(TM) A770 Graphics")], [new("Intel Arc A770 Graphics", 16 * GB)], 32 * GB).VideoMemory);
        // 完全对不上，但独立显卡只有一块：没被认领的那块就是它
        VulkanDevice[] devices = [Discrete("Radeon X"), new("Vulkan1", "AMD Radeon Graphics", true)];
        Assert.Equal(8 * GB, CartoonGpu.Check(devices, [new("AMD Radeon Graphics", 12 * GB), new("AMD Something", 8 * GB)], 32 * GB).VideoMemory);
        // 有两块都对不上：不猜
        Assert.Equal(CartoonSupport.NotEnoughVideoMemory, CartoonGpu.Check([Discrete("X"), Discrete("Y", 1)], [new("Z", 8 * GB)], 32 * GB).Support);
    }

    // ---------------- 参数 ----------------

    [Fact]
    public void Arguments()
    {
        var a = CartoonCommand.Arguments(@"D:\模型 1", Discrete("A", 1), @"D:\t\in.png", @"D:\t\out.png", "hi there", 768, 1024, 42);
        string After(string name) => a[a.ToList().IndexOf(name) + 1];
        Assert.Equal(@"D:\模型 1\flux-2-klein-4b-Q4_0.gguf", After("--diffusion-model"));
        Assert.Equal(@"D:\模型 1\Qwen3-4B-Q4_K_M.gguf", After("--llm"));
        Assert.Equal(@"D:\模型 1\flux2-vae.safetensors", After("--vae"));
        Assert.Equal(("hi there", @"D:\t\in.png", @"D:\t\out.png"), (After("-p"), After("-r"), After("-o")));
        Assert.Equal(("768", "1024", "42", "4", "1", "Vulkan1"), (After("-W"), After("-H"), After("-s"), After("--steps"), After("--cfg-scale"), After("--backend")));
        Assert.Contains("--offload-to-cpu", a);
        Assert.Contains("--disable-image-metadata", a);
        Assert.Throws<ArgumentOutOfRangeException>(() => CartoonCommand.Arguments("m", Discrete("A"), "a", "b", "p", 512, 512, -1));
    }

    // ---------------- 输出 ----------------

    /// <summary>真实的输出（删了一些行）。</summary>
    private const string Log =
        "[I] Detected model family: Flux.2 klein (klein-q4.gguf) --- generation.cpp:141\r\n"
        + "\r  |##################################################| 108/108 - 653.35MB/s\x1b[K\r\n"
        + "[I] encode_prompt completed in 1.77 s --- executor.cpp:22\r\n"
        + "[I] sampling started: method=euler, steps=4 --- sampling.cpp:59\r\n"
        + "\r  |====>     | 4/4 - 653.35MB/s\x1b[K"            // 中途又载入东西，不算步数
        + "\r  |============>                                     | 1/4 -  12.55s/it - ETA 00:37\x1b[K"
        + "\r  |=========================>                        | 2/4 -  11.71s/it - ETA 00:24\x1b[K"
        + "\r  |=====================================>            | 3/4 -  1.76it/s - ETA 00:12\x1b[K"
        + "\r  |==================================================| 4/4 -  11.78s/it\x1b[K\r\n"
        + "[I] sample completed in 47.94 s --- executor.cpp:22\r\n"
        + "[I] save result image 0 to 'D:\\照片\\a.png' (success) --- main.cpp:494\r\n"
        + "[I] 1/1 images saved --- main.cpp:570";

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(100_000)]
    public void Output_FollowsTheStepsHoweverTheTextIsSplit(int chunk)
    {
        var o = new CartoonOutput();
        var seen = new List<(CartoonStage, int)> { (o.Stage, o.Step) };
        for (int i = 0; i < Log.Length; i += chunk)
        {
            o.Feed(Log.AsSpan(i, Math.Min(chunk, Log.Length - i)));
            if (seen[^1] != (o.Stage, o.Step)) seen.Add((o.Stage, o.Step));
        }
        o.Finish();
        Assert.Equal((CartoonStage.Saved, 4, 4), (o.Stage, o.Step, o.Steps));
        Assert.Null(o.Failure(0, true));
        Assert.Equal("", o.Errors);
        if (chunk == 1)
            Assert.Equal([(CartoonStage.Loading, 0), (CartoonStage.Drawing, 0), (CartoonStage.Drawing, 1), (CartoonStage.Drawing, 2),
                (CartoonStage.Drawing, 3), (CartoonStage.Finishing, 4), (CartoonStage.Saved, 4)], seen);
    }

    [Fact]
    public void Output_AStepCountsBeforeTheNextLineArrives()
    {
        var o = new CartoonOutput();
        o.Feed("[I] sampling started: method=euler, steps=4 --- x\r\n\r  |===>   | 1/4 -  12.55s/it - ETA 00:37\x1b[K");
        Assert.Equal((CartoonStage.Drawing, 1), (o.Stage, o.Step));
    }

    [Theory]
    [InlineData("[E] weight residency failed to allocate a 1234-byte weight buffer from Vulkan0", CartoonFailure.OutOfMemory)]
    [InlineData("ggml_vulkan: Device memory allocation of size 1 failed: vk::Device::allocateMemory: ErrorOutOfDeviceMemory", CartoonFailure.OutOfMemory)]
    [InlineData("[E] cannot inspect model source 'D:\\m\\a.gguf': The system cannot find the file specified.", CartoonFailure.Model)]
    [InlineData("[E] generate failed: cannot read model family from 't/bad.gguf'", CartoonFailure.Model)]
    [InlineData("[E] sampling failed", CartoonFailure.Other)]
    [InlineData("", CartoonFailure.Other)]
    public void Output_WhyItFailed(string line, CartoonFailure expected)
    {
        var o = new CartoonOutput();
        o.Feed(line);
        o.Finish();
        Assert.Equal(expected, o.Failure(1, false));
        Assert.Equal(expected, o.Failure(0, false));   // 说成功了，但没有文件
    }

    [Fact]
    public void Output_ProblemsItSolvesItselfAreNotErrors()
    {
        var o = new CartoonOutput();
        o.Feed("WARNING: failed to allocate 12.00 MB of pinned memory\n[W] VAE ran out of memory; retrying with 2x2 tiling\n");
        Assert.Equal("", o.Errors);
        Assert.Equal(CartoonFailure.Other, o.Failure(1, false));
    }

    [Fact]
    public void Output_ErrorsHaveNoPathsAndOnlyTheLastTen()
    {
        var o = new CartoonOutput();
        for (int i = 0; i < 20; i++) o.Feed($"[E] error {i}\n");
        o.Feed("[E] can't open 'C:\\Users\\小明\\a b.png' --- main.cpp:1\n[E] bad file C:/Users/小明/我的 照片/a.png\n[I] C:\\Users\\小明\n");
        var lines = o.Errors.Split('\n');
        Assert.Equal(10, lines.Length);
        Assert.Equal("[E] error 12", lines[0]);
        Assert.DoesNotContain("小明", o.Errors);
        Assert.DoesNotContain("照片", o.Errors);
        Assert.Contains("can't open", o.Errors);
    }

    [Fact]
    public void Output_AnEndlessLineDoesNotEatMemory()
    {
        var o = new CartoonOutput();
        o.Feed(new string('x', 1_000_000));
        o.Feed("\n[E] sampling failed\n");
        Assert.Equal("[E] sampling failed", o.Errors);
    }

    // ---------------- 进度 ----------------

    private static void Steps(CartoonOutput o, int step) => o.Feed(step == 0
        ? "sampling started: method=euler, steps=4\n" : $"  |==| {step}/4 -  12.55s/it\n");

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.3)]     // 比估的快
    [InlineData(4.0)]     // 比估的慢
    public void Progress_OnlyGoesForward(double slowness)
    {
        var o = new CartoonOutput();
        var p = new CartoonProgress(60);
        double last = 0;
        for (double t = 0; t < 60 * slowness; t += 0.25)
        {
            double s = t / slowness;
            int step = s < 6 ? -1 : Math.Min(4, (int)((s - 6) / 12));
            if (step >= 0 && (o.Stage == CartoonStage.Loading || o.Step < step)) Steps(o, step);
            var (f, left) = p.At(o, t);
            Assert.InRange(f, last, 0.999);
            Assert.InRange(left, 0, double.MaxValue);
            // 画完一步以后就知道真正的速度了
            if (o.Stage == CartoonStage.Drawing && o.Step >= 2) Assert.InRange(left, 0.75 * (60 * slowness - t), 1.35 * (60 * slowness - t));
            last = f;
        }
        Assert.InRange(last, 0.95, 0.999);
        o.Feed("save result image 0 to 'a' (success)\n");
        Assert.Equal((1, 0), p.At(o, 60 * slowness));
    }

    [Fact]
    public void Progress_Expected()
    {
        Assert.InRange(CartoonProgress.ExpectedSeconds(768, 1024, null), 55, 62);
        Assert.InRange(CartoonProgress.ExpectedSeconds(1152, 768, null), 62, 70);
        Assert.Equal(10, CartoonProgress.ExpectedSeconds(1000, 1000, 10), 6);
        Assert.Equal(75, CartoonProgress.ExpectedSeconds(1000, 1000, double.NaN), 6);   // 设置文件里的坏值
        Assert.Equal(75, CartoonProgress.ExpectedSeconds(1000, 1000, 0), 6);
    }

    // ---------------- 模型包 ----------------

    [Fact]
    public void Package_Files()
    {
        Assert.Equal(CartoonModelPackage.ManifestFile, CartoonModelPackage.Files[0].File);
        Assert.Equal(["manifest", "diffusion", "text", "vae"], CartoonModelPackage.Files.Select(f => f.Id));
        Assert.All(CartoonModelPackage.Files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
        Assert.InRange(CartoonModelPackage.TotalBytes, 5_290_000_000, 5_300_000_000);
        Assert.Matches("^([0-9a-f]{40})?$", CartoonModelPackage.Commit);
    }

    [Fact]
    public void Package_SpaceNeededIsLessAfterAPartialDownload()
    {
        using var dir = new Support.TempDir();
        var target = dir.File("cartoon-models");
        Assert.Equal(CartoonModelPackage.TotalBytes + 2_000_000_000, CartoonModelPackage.RequiredFreeBytes(target));
        dir.Write(@"cartoon-models.partial\flux2-vae.safetensors", new byte[1000]);
        Assert.Equal(CartoonModelPackage.TotalBytes + 2_000_000_000 - 1000, CartoonModelPackage.RequiredFreeBytes(target));
    }

    [Fact]
    public async Task Package_MissingOrDamagedCountsAsNotInstalled()
    {
        using var dir = new Support.TempDir();
        Assert.Null(CartoonModelPackage.TryReadVersion(dir.File("none")));
        void Manifest(string ids) => File.WriteAllText(dir.File(CartoonModelPackage.ManifestFile),
            $$"""{"version":1,"files":[{{string.Join(",", ids.Split(' ').Select(i => $$"""{"id":"{{i}}","file":"{{i}}.bin","sha256":"00","size":5}"""))}}]}""");
        foreach (var id in new[] { "diffusion", "text", "vae" }) dir.Write(id + ".bin", new byte[5]);
        Manifest("diffusion text vae");
        Assert.Equal(1, CartoonModelPackage.TryReadVersion(dir.Path));
        Assert.Throws<CartoonModelUnavailableException>(() => CartoonModelPackage.ReadManifest(dir.Path, verifyHashes: true));
        Manifest("diffusion text");
        Assert.Null(CartoonModelPackage.TryReadVersion(dir.Path));
        Manifest("diffusion text vae");
        dir.Write("vae.bin", new byte[4]);
        Assert.Null(CartoonModelPackage.TryReadVersion(dir.Path));
        // 导入：不是这几个文件就不动
        Assert.Equal(CartoonModelPackage.Files.Select(f => f.File), await CartoonModelPackage.ImportAsync(dir.Path, dir.File("t"), null, default));
        Assert.False(Directory.Exists(dir.File("t")));
    }

    // ---------------- 文件名 ----------------

    [Theory]
    [InlineData(CartoonStyle.Anime, "_toon_anime")]
    [InlineData(CartoonStyle.ThreeD, "_toon_3d")]
    [InlineData(CartoonStyle.Sketch, "_toon_sketch")]
    public void Names(CartoonStyle style, string suffix)
    {
        Assert.Equal($@"D:\照片\IMG_1{suffix}.jpg", CartoonPlanner.UniquePath(@"D:\照片\IMG_1.HEIC", style, _ => false));
        var second = CartoonPlanner.UniquePath(@"D:\照片\IMG_1.HEIC", style, p => !p.EndsWith("(2).jpg"));
        Assert.Equal($@"D:\照片\IMG_1{suffix} (2).jpg", second);
        Assert.Equal(@"D:\照片\IMG_1", DerivedNaming.SourceStem(Path.ChangeExtension(second, null)));
        // 卡通化以后再放大，一层一层去掉
        var bigger = UpscaleNaming.UniquePath(second, 2, _ => false);
        Assert.Equal(Path.ChangeExtension(second, null), DerivedNaming.SourceStem(Path.ChangeExtension(bigger, null)));
    }

    [Theory]
    [InlineData("IMG_1_TOON_3D", "IMG_1")]
    [InlineData("IMG_1_3d", null)]          // 用户自己起的
    [InlineData("IMG_1_sketch", null)]
    [InlineData("IMG_1_toon", null)]
    [InlineData("toon_3d", null)]
    [InlineData("_toon_3d", null)]
    [InlineData(@"a\_toon_anime", null)]
    public void Names_OnlyOurs(string stem, string? expected) => Assert.Equal(expected, DerivedNaming.SourceStem(stem));

    [Fact]
    public void Names_UnknownSuffixIsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => DerivedNaming.UniquePath(@"D:\a.jpg", "_toon_oil", _ => false));

    // ---------------- 重复判断 ----------------

    [Theory]
    [InlineData("a_toon_anime.jpg")]
    [InlineData("A_Toon_3D (2).jpg")]
    [InlineData("a_toon_sketch.jpg")]
    [InlineData("a_toon_3d_2x.jpg")]
    public void Duplicates_CartoonIsNotADuplicateOfItsOriginal(string name) =>
        Assert.Empty(UpscaleTests.Groups(UpscaleTests.Photo(1, "a.heic"), UpscaleTests.Photo(2, name, 1440)));

    [Fact]
    public void Duplicates_WithoutTheOriginalItIsAnOrdinaryPhoto() =>
        Assert.Equal([[1, 2]], UpscaleTests.Groups(UpscaleTests.Photo(1, "b.jpg"), UpscaleTests.Photo(2, "a_toon_3d.jpg", 1440)));
}

/// <summary>仓库里的真模型（Assets/models，Git LFS）。</summary>
public sealed class CartoonSceneModelTests
{
    [Fact]
    public void Detect_NothingInAPlainPicture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "Assets", "models", "models.json"))) dir = dir.Parent;
        var p = new byte[640 * 480 * 4];
        for (int i = 0; i < p.Length; i++) p[i] = (byte)(i / 4 % 640 / 4 + 60);
        Assert.Equal(new(false, false, false, false), CartoonScene.Detect(Path.Combine(dir.FullName, "Assets", "models"), new BgraImage(p, 640, 480)));
    }

    [Fact]
    public void Detect_WithoutFilesSaysUnavailable()
    {
        using var dir = new Support.TempDir();
        Assert.Throws<FaceModelsUnavailableException>(() => CartoonScene.Detect(dir.Path, UpscaleTests.Noise(32, 32)));
    }
}

/// <summary>
/// 真的 sd-cli 和真的模型包，要一分钟左右、要独立显卡。环境变量 SMARTPHOTO_CARTOON_TOOL（sd-cli.exe 所在的文件夹）、
/// SMARTPHOTO_CARTOON_MODELS（模型包文件夹）、SMARTPHOTO_CARTOON_PHOTO（一张 512 × 512 的照片）都设了才跑；没设时什么都不做。
/// </summary>
public sealed class CartoonRealTests(Xunit.Abstractions.ITestOutputHelper log)
{
    private static readonly string? Tool = Environment.GetEnvironmentVariable("SMARTPHOTO_CARTOON_TOOL"),
        Models = Environment.GetEnvironmentVariable("SMARTPHOTO_CARTOON_MODELS"), Photo = Environment.GetEnvironmentVariable("SMARTPHOTO_CARTOON_PHOTO");

    private static async Task<int> RunAsync(IEnumerable<string> arguments, Action<char[], int> read)
    {
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Tool!, "sd-cli.exe"), arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        })!;
        try
        {
            async Task Pump(StreamReader r)
            {
                var b = new char[1024];
                for (int n; (n = await r.ReadAsync(b)) > 0;) lock (p) read(b, n);
            }
            await Task.WhenAll(Pump(p.StandardOutput), Pump(p.StandardError), p.WaitForExitAsync()).WaitAsync(TimeSpan.FromMinutes(4));
            return p.ExitCode;
        }
        finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
    }

    [Fact]
    public async Task GeneratesAPicture()
    {
        if (string.IsNullOrEmpty(Tool) || string.IsNullOrEmpty(Models) || string.IsNullOrEmpty(Photo)) return;
        Assert.Equal(CartoonModelPackage.Version, CartoonModelPackage.TryReadVersion(Models));

        var text = new StringBuilder();
        Assert.Equal(0, await RunAsync(["--list-devices"], (b, n) => text.Append(b, 0, n)));
        var device = CartoonGpu.ParseDevices(text.ToString().Split(['\r', '\n'])).First(d => !d.Integrated);
        log.WriteLine($"{device}");

        using var dir = new Support.TempDir();
        var output = new CartoonOutput();
        var progress = new CartoonProgress(CartoonProgress.ExpectedSeconds(512, 512, null));
        var clock = Stopwatch.StartNew();
        var seen = new List<(CartoonStage Stage, int Step)>();
        var result = dir.File("结果.png");
        int code = await RunAsync(CartoonCommand.Arguments(Models, device, Photo, result,
            CartoonPrompt.For(CartoonStyle.Anime, new(true, false, false, false)), 512, 512, 7), (b, n) =>
        {
            output.Feed(b.AsSpan(0, n));
            if (seen.Count > 0 && seen[^1] == (output.Stage, output.Step)) return;
            seen.Add((output.Stage, output.Step));
            log.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} s {output.Stage} {output.Step}/{output.Steps} {progress.At(output, clock.Elapsed.TotalSeconds)}");
        });
        output.Finish();
        log.WriteLine($"{clock.Elapsed.TotalSeconds:0.0} s, {output.Errors}");
        Assert.Null(output.Failure(code, File.Exists(result)));
        // 每一步都要及时看到，不是最后一起来
        Assert.Equal([0, 1, 2, 3, 4], seen.Where(s => s.Stage is CartoonStage.Drawing or CartoonStage.Finishing).Select(s => s.Step).Distinct());
        var png = File.ReadAllText(result, Encoding.Latin1);
        Assert.DoesNotContain("anime", png);
        Assert.DoesNotContain("gguf", png);
    }
}
