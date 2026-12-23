using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Scene;

namespace SmartPhoto.Tests;

/// <summary>
/// 用真的模型包跑一遍（docs/design/scene-search.md 第 10 节）。模型包不在仓库里（约 470 MB，应用里第一次打开时下载），
/// 环境变量 SMARTPHOTO_SCENE_MODELS 指向模型包文件夹时才跑；没设时这几个测试什么都不做。
/// 照片的准确率在第 0 步用自己的图库核对过，仓库里不放照片。
/// </summary>
public sealed class SceneModelTests
{
    private static string? ModelDir() =>
        Environment.GetEnvironmentVariable("SMARTPHOTO_SCENE_MODELS") is { Length: > 0 } d && Directory.Exists(d) ? d : null;

    private static double Dot(float[] a, float[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }

    [Fact]
    public void Manifest_HashesMatchFiles()
    {
        if (ModelDir() is not { } dir) return;
        var (version, files) = SceneModels.ReadManifest(dir, verifyHashes: true);
        Assert.True(version >= 1);
        Assert.Equal([SceneModels.ImageEncoderId, SceneModels.TextEncoderId, SceneModels.TokenizerId], files.Select(f => f.Id).ToArray());
    }

    [Fact]
    public void Text_TokenizerMatchesHuggingFaceIds()
    {
        if (ModelDir() is not { } dir) return;
        using var t = SceneTextEncoder.Load(dir);
        // 和 tokenizer.json 的词表核对过的编号（第 0 步）
        Assert.Equal([101207, 86963], t.Tokenize("birthday cake"));
        Assert.Equal([6, 2767, 14591], t.Tokenize("海边"));
        Assert.Equal([6, 204291], t.Tokenize("ラーメン"));
    }

    [Fact]
    public void Text_SameWordInThreeLanguagesIsClose()
    {
        if (ModelDir() is not { } dir) return;
        using var t = SceneTextEncoder.Load(dir);
        var cat = t.Encode("cat");
        var neko = t.Encode("ねこ");
        var mao = t.Encode("猫");
        var car = t.Encode("car");
        Assert.Equal(SceneModels.Dimensions, cat.Length);
        Assert.Equal(1.0, Dot(cat, cat), 3);
        Assert.True(Dot(cat, mao) > Dot(car, mao), "「猫」应该比 car 更接近 cat");
        Assert.True(Dot(cat, neko) > Dot(car, neko), "「ねこ」应该比 car 更接近 cat");
    }

    [Fact]
    public void Image_CpuAndGpuAgree()
    {
        if (ModelDir() is not { } dir) return;
        var rnd = new Random(1);
        var p = new byte[320 * 480 * 4];
        rnd.NextBytes(p);
        for (int i = 3; i < p.Length; i += 4) p[i] = 255;
        var img = new BgraImage(p, 480, 320);
        using var cpu = SceneImageEncoder.Load(dir, preferGpu: false, cpuThreads: 2);
        using var gpu = SceneImageEncoder.Load(dir, preferGpu: true);
        var a = cpu.Encode(img);
        var b = gpu.Encode(img);
        Assert.Equal(SceneModels.Dimensions, a.Length);
        Assert.True(Dot(a, b) > 0.999, $"CPU 和 {gpu.Device} 的特征余弦 {Dot(a, b)}");
    }
}
