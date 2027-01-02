using SmartPhoto.Core.Faces;

namespace SmartPhoto.Tests;

/// <summary>
/// 用仓库里的真模型（Assets/models，Git LFS）跑一遍：能加载、文件没坏、没有脸的图上不乱认、
/// CPU 和 DirectML 算出来的一样。有脸的照片在应用里用自己的图库核对（第 0 步、第 7 步），仓库里不放人像照片。
/// </summary>
public sealed class FaceModelTests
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

    /// <summary>平滑的随机图（没有脸、没有猫狗）。</summary>
    private static BgraImage Scene(int seed, int w, int h)
    {
        var rnd = new Random(seed);
        var grid = new double[7, 9, 3];
        for (int i = 0; i < 7; i++) for (int j = 0; j < 9; j++) for (int c = 0; c < 3; c++) grid[i, j, c] = rnd.NextDouble();
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double u = x * 8.0 / (w - 1), v = y * 6.0 / (h - 1);
                int j = Math.Min(7, (int)u), i = Math.Min(5, (int)v);
                double fu = u - j, fv = v - i;
                for (int c = 0; c < 3; c++)
                {
                    double val = grid[i, j, c] * (1 - fu) * (1 - fv) + grid[i, j + 1, c] * fu * (1 - fv) + grid[i + 1, j, c] * (1 - fu) * fv + grid[i + 1, j + 1, c] * fu * fv;
                    p[(y * w + x) * 4 + c] = (byte)(val * 255);
                }
                p[(y * w + x) * 4 + 3] = 255;
            }
        return new BgraImage(p, w, h);
    }

    [Fact]
    public void Manifest_HashesMatchFiles()
    {
        var (version, models) = FaceModels.ReadManifest(ModelDir(), verifyHashes: true);
        Assert.True(version >= 1);
        Assert.Equal(
            [FaceModels.FaceDetectorId, FaceModels.FaceEmbedderId, FaceModels.PetDetectorId, FaceModels.PetEmbedderId,
             Core.Upscaling.UpscaleModel.ModelId],
            models.Select(m => m.Id).ToArray());
    }

    [Fact]
    public void Cpu_NoFacesOrPetsInAPlainScene()
    {
        using var m = FaceModels.Load(ModelDir(), preferGpu: false, cpuThreads: 2);
        Assert.Equal(InferenceDevice.Cpu, m.Device);
        Assert.Empty(FaceRecognizer.Recognize(m, Scene(1, 1280, 960)));
        Assert.Empty(FaceRecognizer.Recognize(m, Scene(2, 600, 1280)));
    }

    [Fact]
    public void Embeddings_AreUnitLengthAndDeterministic()
    {
        using var m = FaceModels.Load(ModelDir(), preferGpu: false, cpuThreads: 2);
        var img = Scene(3, 224, 224);
        var face = img.CropSquare(112, 112, 112, FaceEmbedding.FaceSize);
        var f1 = FaceEmbedding.EmbedFace(m, face);
        var f2 = FaceEmbedding.EmbedFace(m, face);
        Assert.Equal(FaceEmbedding.FaceDimensions, f1.Length);
        Assert.Equal(1, FaceEmbedding.Cosine(f1, f1), 4);
        Assert.Equal(f1, f2);
        var p = FaceEmbedding.EmbedPet(m, img);
        Assert.Equal(FaceEmbedding.PetDimensions, p.Length);
        Assert.Equal(1, FaceEmbedding.Cosine(p, p), 4);
    }

    /// <summary>有 DirectX 12 显卡时：DirectML 和 CPU 的特征几乎一样（没有显卡时 Load 退回 CPU，这条就只比 CPU 和 CPU）。</summary>
    [Fact]
    public void GenericDirection_MatchesTheModel()
    {
        // 「普通脸」方向是这个 SFace 模型对几张没有内容的图的特征平均；换了模型要重算 FaceGeneric.Direction
        using var m = FaceModels.Load(ModelDir(), preferGpu: false, cpuThreads: 2);
        var sum = new double[128];
        foreach (var img in FaceGeneric.DegenerateInputs())
        {
            var e = FaceEmbedding.EmbedFace(m, img);
            for (int i = 0; i < sum.Length; i++) sum[i] += e[i];
        }
        double n = Math.Sqrt(sum.Sum(x => x * x));
        var dir = sum.Select(x => (float)(x / n)).ToArray();
        Assert.True(FaceEmbedding.Cosine(dir, FaceGeneric.Direction) > 0.9999f);
        Assert.Equal(1, Math.Sqrt(FaceGeneric.Direction.Sum(x => (double)x * x)), 1e-4);
        // 没有内容的图自己都很「普通」
        Assert.All(FaceGeneric.DegenerateInputs(), img => Assert.True(FaceGeneric.Similarity(FaceEmbedding.EmbedFace(m, img)) > FaceGeneric.MaxGenericSimilarity));
    }

    [Fact]
    public void DirectMl_MatchesCpu()
    {
        using var cpu = FaceModels.Load(ModelDir(), preferGpu: false, cpuThreads: 2);
        using var gpu = FaceModels.Load(ModelDir(), preferGpu: true);
        var img = Scene(4, 224, 224);
        var face = img.CropSquare(112, 112, 112, FaceEmbedding.FaceSize);
        Assert.True(FaceEmbedding.Cosine(FaceEmbedding.EmbedFace(cpu, face), FaceEmbedding.EmbedFace(gpu, face)) > 0.999f);
        Assert.True(FaceEmbedding.Cosine(FaceEmbedding.EmbedPet(cpu, img), FaceEmbedding.EmbedPet(gpu, img)) > 0.999f);
        Assert.Empty(FaceRecognizer.Recognize(gpu, Scene(5, 1280, 853)));
    }
}
