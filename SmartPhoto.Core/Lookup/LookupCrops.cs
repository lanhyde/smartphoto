using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Ml;
using SmartPhoto.Core.Scene;

namespace SmartPhoto.Core.Lookup;

/// <summary>主体小的时候裁出那一块再认（docs/design/visual-lookup.md 第 3 节、第 13 节第 0 步第 4、5 条）：找框、裁、算特征。</summary>
public interface ILookupCropEngine : IDisposable
{
    InferenceDevice Device { get; }
    /// <summary>找东西（COCO 80 类，坐标是 <paramref name="image"/> 的像素）。</summary>
    IReadOnlyList<ObjectBox> Detect(BgraImage image);
    /// <summary>场景搜索的图片特征（单位长度）。</summary>
    float[] Encode(BgraImage image);
}

/// <summary>YOLOX（应用自带，人物识别里找宠物用的那个）+ 场景搜索的图片模型。</summary>
public sealed class OnnxLookupCropEngine : ILookupCropEngine
{
    private readonly InferenceSession _detector;
    private readonly string _input;
    private readonly SceneImageEncoder _encoder;

    private OnnxLookupCropEngine(InferenceSession detector, SceneImageEncoder encoder)
    {
        (_detector, _encoder) = (detector, encoder);
        _input = detector.InputMetadata.Keys.First();
    }

    public InferenceDevice Device => _encoder.Device;

    /// <summary>加载不了抛 <see cref="SceneModelsUnavailableException"/>。</summary>
    public static OnnxLookupCropEngine Load(string sceneModelDirectory, string faceModelDirectory, bool preferGpu)
    {
        string detectorPath;
        try
        {
            var (_, models) = FaceModels.ReadManifest(faceModelDirectory);
            detectorPath = Path.Combine(faceModelDirectory, models.First(m => m.Id == FaceModels.PetDetectorId).File);
        }
        catch (Exception e) when (e is FaceModelsUnavailableException or InvalidOperationException)
        {
            throw new SceneModelsUnavailableException(L($"物体检测模型（YOLOX）无法加载：{e.Message}"), e);
        }
        var encoder = SceneImageEncoder.Load(sceneModelDirectory, preferGpu);
        try
        {
            // 找框只在要裁的照片上跑一次，CPU 就够（和图片模型抢显卡反而慢）
            using var o = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2),
                InterOpNumThreads = 1,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            };
            return new OnnxLookupCropEngine(new InferenceSession(detectorPath, o), encoder);
        }
        catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException)
        {
            encoder.Dispose();
            throw new SceneModelsUnavailableException(L($"物体检测模型（YOLOX）无法加载：{e.Message}"), e);
        }
    }

    public IReadOnlyList<ObjectBox> Detect(BgraImage image)
    {
        var (data, ratio) = FaceDetection.YoloxInputOf(image);
        using var res = _detector.Run([NamedOnnxValue.CreateFromTensor(_input,
            new DenseTensor<float>(data, [1, 3, FaceDetection.YoloxSize, FaceDetection.YoloxSize]))]);
        var raw = res.First().AsTensor<float>().ToArray();
        return CutoutModels.DecodeYolox(raw, ratio, image.Width, image.Height, LookupCrops.MinBoxScore);
    }

    public float[] Encode(BgraImage image) => _encoder.Encode(image);

    public void Dispose()
    {
        _detector.Dispose();
        _encoder.Dispose();
    }
}

/// <summary>挑哪个框、怎么裁（纯计算，能测）。</summary>
public static class LookupCrops
{
    /// <summary>框的分数下限（第 0 步用的 0.25）。</summary>
    public const float MinBoxScore = 0.25f;
    /// <summary>框占整张这么多以上就不裁（整张已经是它了）。</summary>
    public const float MaxBoxArea = 0.5f;
    /// <summary>裁的时候框外多留一点（边长 × 1.3），正方形。</summary>
    public const float Margin = 1.3f;

    private const int Bird = 14, Cat = 15, Dog = 16, Giraffe = 23, PottedPlant = 58;

    /// <summary>这一类找哪些框（COCO 编号）；不裁的类为空。</summary>
    public static IReadOnlyList<int> ClassesFor(LookupCategory c) => c switch
    {
        LookupCategory.Bird => [Bird],
        LookupCategory.Cat => [Cat],
        LookupCategory.Dog => [Dog],
        LookupCategory.Animal => [Bird, .. Enumerable.Range(Dog + 1, Giraffe - Dog)],   // 马、牛、象……；认成动物时鸟也一起比（猫狗有自己的类）
        LookupCategory.Plant => [PottedPlant],
        _ => [],
    };

    /// <summary>这一类分数最高、又不太大的框；没有时为 null。</summary>
    public static ObjectBox? PickBox(IReadOnlyList<ObjectBox> boxes, LookupCategory c, int width, int height)
    {
        var classes = ClassesFor(c);
        ObjectBox? best = null;
        foreach (var b in boxes)
        {
            if (!classes.Contains(b.Class) || b.Score < MinBoxScore) continue;
            if (b.W * b.H >= MaxBoxArea * width * height) continue;
            if (best is null || b.Score > best.Score) best = b;
        }
        return best;
    }

    /// <summary>以框为中心的正方形（边长是框的长边 × 1.3，不超过短边，尽量不出界），缩到模型的输入大小。</summary>
    public static BgraImage Crop(BgraImage image, ObjectBox box)
    {
        var (cx, cy, side) = Square(image.Width, image.Height, box);
        return image.CropSquare(cx, cy, side, SceneImageEncoder.InputSize);
    }

    public static (float Cx, float Cy, float Side) Square(int width, int height, ObjectBox box)
    {
        float side = Math.Min(Math.Max(box.W, box.H) * Margin, Math.Min(width, height));
        float cx = Math.Clamp(box.X + box.W / 2, side / 2, width - side / 2);
        float cy = Math.Clamp(box.Y + box.H / 2, side / 2, height - side / 2);
        return (cx, cy, side);
    }
}
