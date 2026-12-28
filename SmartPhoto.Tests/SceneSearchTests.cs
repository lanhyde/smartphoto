using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Scene;

namespace SmartPhoto.Tests;

/// <summary>场景 / 物体搜索的 Core（docs/design/scene-search.md 第 5、8 节）：匹配规则、特征存法、文字输入、模型包清单。不依赖模型。</summary>
public sealed class SceneSearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SmartPhotoTests", "scene-" + Guid.NewGuid().ToString("N"));

    public SceneSearchTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>n 个「不相干」的分数（0.05–0.15 均匀铺开）+ 几个明显高的。</summary>
    private static List<double> Background(int n, int seed)
    {
        var rnd = new Random(seed);
        return Enumerable.Range(0, n).Select(_ => 0.05 + rnd.NextDouble() * 0.10).ToList();
    }

    [Fact]
    public void Select_PicksClearOutliersByZScore()
    {
        var s = Background(1000, 1);
        s[10] = 0.26; s[500] = 0.25; s[999] = 0.24;
        Assert.Equal([10, 500, 999], SceneMatcher.Select(s).ToArray());
    }

    [Fact]
    public void Select_VagueWordMatchesNothing()
    {
        // 「东西」：整体都偏高，但没有谁特别突出（均匀分布的 z 最多约 1.7）
        var s = Background(1000, 2).Select(x => x + 0.10).ToList();
        Assert.Empty(SceneMatcher.Select(s));
    }

    [Fact]
    public void Select_IsRelativeNotAbsolute()
    {
        // 同样的形状整体平移：选出的一样
        var s = Background(800, 3);
        s[7] = 0.30;
        var shifted = s.Select(x => x - 0.04).ToList();
        Assert.Equal(SceneMatcher.Select(s).ToArray(), SceneMatcher.Select(shifted).ToArray());
        Assert.Equal([7], SceneMatcher.Select(shifted).ToArray());
    }

    [Fact]
    public void Select_SmallLibraryTakesPhotosThatStandOut()
    {
        // 真实的英文词就是这样：相关的 0.19–0.21，不相干的 0.15 以下
        var s = Background(50, 4);
        s[3] = SceneMatcher.SmallLibraryLowCosine + 0.01;
        s[4] = SceneMatcher.SmallLibraryLowCosine - 0.01;   // 突出，但余弦太低：不算
        Assert.Equal([3], SceneMatcher.Select(s).ToArray());
    }

    [Fact]
    public void Select_SmallLibraryMostlyOneSubject_UsesAbsoluteCosine()
    {
        // 大半都是猫的小图库：猫的标准分到不了 2，余弦够高的照样算；整体偏高又不突出的（0.19–0.21）不算
        var s = Enumerable.Repeat(SceneMatcher.SmallLibraryMinCosine + 0.01, 30)
            .Concat(Enumerable.Repeat(SceneMatcher.SmallLibraryMinCosine - 0.01, 20)).ToList();
        Assert.Equal(Enumerable.Range(0, 30), SceneMatcher.Select(s));
    }

    [Fact]
    public void Select_TinyOrConstantSmallLibrary()
    {
        Assert.Equal([0], SceneMatcher.Select([0.25]).ToArray());
        Assert.Empty(SceneMatcher.Select([0.19]));
        Assert.Empty(SceneMatcher.Select(Enumerable.Repeat(0.19, 20).ToList()));
    }

    [Fact]
    public void Select_EmptyAndConstant()
    {
        Assert.Empty(SceneMatcher.Select([]));
        Assert.Empty(SceneMatcher.Select(Enumerable.Repeat(0.2, 500).ToList()));
    }

    [Fact]
    public void Matcher_ReturnsPhotoIds()
    {
        const int dim = 8;
        var items = new List<(long, float[])>();
        var rnd = new Random(5);
        // 300 张照片的特征是随机方向；id 1000 和 2000 两张朝着查询的方向
        float[] query = SceneVectors.Normalize([1, 0, 0, 0, 0, 0, 0, 0]);
        for (int i = 0; i < 300; i++)
        {
            var v = new float[dim];
            for (int k = 0; k < dim; k++) v[k] = (float)(rnd.NextDouble() - 0.5);
            v[0] = (float)(rnd.NextDouble() * 0.1);
            items.Add((i, SceneVectors.Normalize(v)));
        }
        items.Add((1000, SceneVectors.Normalize([0.95f, 0.1f, 0, 0, 0, 0, 0, 0])));
        items.Add((2000, SceneVectors.Normalize([0.9f, 0, 0.2f, 0, 0, 0, 0, 0])));
        var m = new SceneMatcher(items, dim);
        Assert.Equal(302, m.Count);
        Assert.Equal(new HashSet<long> { 1000, 2000 }, m.Match(query).ToHashSet());
        Assert.Throws<ArgumentException>(() => m.Scores(new float[dim + 1]));
        Assert.Throws<ArgumentException>(() => new SceneMatcher([(1, new float[dim + 1])], dim));
    }

    [Fact]
    public void Vectors_RoundTripAsFloat16()
    {
        var v = SceneVectors.Normalize(Enumerable.Range(0, SceneModels.Dimensions).Select(i => (float)Math.Sin(i)).ToArray());
        var bytes = SceneVectors.Encode(v);
        Assert.Equal(SceneModels.Dimensions * 2, bytes.Length);
        var back = SceneVectors.Decode(bytes);
        double dot = 0;
        for (int i = 0; i < v.Length; i++) dot += v[i] * back[i];
        Assert.True(dot > 0.9999, $"fp16 往返后余弦 {dot}");
        Assert.Equal(new float[3], SceneVectors.Normalize(new float[3]));
    }

    [Fact]
    public void TextInput_AddsMarkersAndPads()
    {
        var ids = SceneTextEncoder.BuildInput([101207, 86963]);
        Assert.Equal(SceneTextEncoder.ContextLength, ids.Length);
        Assert.Equal([0, 101207, 86963, 2, 1, 1], ids[..6]);
        Assert.All(ids[4..], x => Assert.Equal(SceneTextEncoder.PadId, x));

        var empty = SceneTextEncoder.BuildInput([]);
        Assert.Equal([0, 2, 1], empty[..3]);

        var longIds = SceneTextEncoder.BuildInput(Enumerable.Range(10, 200).ToArray());
        Assert.Equal(0, longIds[0]);
        Assert.Equal(10 + 74, longIds[75]);   // 截到 75 个
        Assert.Equal(2, longIds[76]);
    }

    [Fact]
    public void ImagePreprocess_CentreCropsTheShortSide()
    {
        // 480×320：左右各 80 像素是红的，中间 320×320 是蓝的 → 取中间以后全是蓝
        int w = 480, h = 320;
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bool side = x < 80 || x >= 400;
                p[o] = (byte)(side ? 0 : 255); p[o + 2] = (byte)(side ? 255 : 0); p[o + 3] = 255;
            }
        var t = SceneImageEncoder.Preprocess(new BgraImage(p, w, h));
        Assert.Equal([1, 3, 224, 224], t.Dimensions.ToArray());
        float red = (0 - 0.48145466f) / 0.26862954f, blue = (1 - 0.40821073f) / 0.27577711f;
        for (int x = 2; x < 222; x += 20)
        {
            Assert.Equal(red, t[0, 0, 112, x], 3);
            Assert.Equal(blue, t[0, 2, 112, x], 3);
        }
    }

    [Fact]
    public void Manifest_ChecksFiles()
    {
        Assert.Throws<SceneModelsUnavailableException>(() => SceneModels.ReadManifest(_dir));
        File.WriteAllBytes(Path.Combine(_dir, "a.onnx"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_dir, "b.onnx"), [4, 5]);
        File.WriteAllText(Path.Combine(_dir, "t.json"), "{}");
        string Manifest(long aSize, string tokId = "tokenizer") => $$"""
            {"version": 3, "files": [
              {"id": "image-encoder", "file": "a.onnx", "sha256": "039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81", "size": {{aSize}}},
              {"id": "text-encoder", "file": "b.onnx", "sha256": "x", "size": 2},
              {"id": "{{tokId}}", "file": "t.json", "sha256": "x", "size": 2}]}
            """;
        File.WriteAllText(Path.Combine(_dir, SceneModels.ManifestFile), Manifest(3));
        var (version, files) = SceneModels.ReadManifest(_dir);
        Assert.Equal(3, version);
        Assert.Equal(3, files.Count);
        // 校验 sha256：b.onnx 的写错了
        Assert.Throws<SceneModelsUnavailableException>(() => SceneModels.ReadManifest(_dir, verifyHashes: true));
        // 大小不对（下载到一半）
        File.WriteAllText(Path.Combine(_dir, SceneModels.ManifestFile), Manifest(4));
        Assert.Throws<SceneModelsUnavailableException>(() => SceneModels.ReadManifest(_dir));
        // 少了分词表
        File.WriteAllText(Path.Combine(_dir, SceneModels.ManifestFile), Manifest(3, "other"));
        Assert.Throws<SceneModelsUnavailableException>(() => SceneModels.ReadManifest(_dir));
        // 坏的 JSON
        File.WriteAllText(Path.Combine(_dir, SceneModels.ManifestFile), "{");
        Assert.Throws<SceneModelsUnavailableException>(() => SceneModels.ReadManifest(_dir));
    }
}
