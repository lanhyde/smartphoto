using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Ml;

namespace SmartPhoto.Core.Cutout;

/// <summary>抠图模型缺了、坏了、加载不了（docs/design/subject-cutout.md 第 11 节）。</summary>
public sealed class CutoutModelUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 抠图模型包（docs/design/subject-cutout.md 第 3 节、第 15 节第 0 步）：BiRefNet-lite（MIT），改过可变形卷积、权重存 fp16 的版本
///（tools/cutout/）。和场景模型、修补模型放在同一个 Hugging Face 仓库，地址锁到一次提交，用 <see cref="ModelPackage"/> 下载、导入、核对。
/// </summary>
public static class CutoutModelPackage
{
    public const string ManifestFile = "cutout-models.json";
    public const string MattingId = "matting";

    /// <summary>模型包的版本（和清单里的 version 一样）。换模型时改版本、换提交、改下面的文件表。缓存的键里有它。</summary>
    public const int Version = 1;

    public const string Repository = "promisecode81/smartphoto-scene-models";
    /// <summary>空 = 还没上传，设置里只能从文件夹导入。</summary>
    public const string Commit = "b78eff89757ed7fbdf3428c9be5706bb35b7fc8d";
    public static bool CanDownload => Commit.Length > 0;
    public const string BaseUrl = $"https://huggingface.co/{Repository}/resolve/{Commit}/";
    public const string PageUrl = $"https://huggingface.co/{Repository}/tree/{Commit}";

    /// <summary>模型包的文件：清单本身也在里面（它的 sha256 也固定）。</summary>
    public static readonly IReadOnlyList<ModelFile> Files =
    [
        new("manifest", ManifestFile, "470764afe9a89fb4ab9ec7767f5071b9ac586d540c6fbd538b253d94a5f47984", 819),
        new(MattingId, "birefnet_lite.onnx", "57743bf26bdae8538c1ae010801265b220b52a543ad5e0100ae2e6946f6f0b3e", 134_400_147),
    ];

    /// <summary>一共多少字节（约 134 MB）。</summary>
    public static long TotalBytes => Files.Sum(f => f.Size);

    public static Task DownloadAsync(HttpClient http, string targetDirectory, IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        CanDownload
            ? ModelPackage.DownloadAsync(http, BaseUrl, Files, targetDirectory, progress, ct, Fail)
            : throw new CutoutModelUnavailableException(L("主体提取模型尚无下载地址"));

    public static Task<IReadOnlyList<string>> ImportAsync(string sourceDirectory, string targetDirectory,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        ModelPackage.ImportAsync(Files, sourceDirectory, targetDirectory, progress, ct);

    public static void Delete(string targetDirectory) => ModelPackage.Delete(targetDirectory);

    public static long PartialBytes(string targetDirectory) => ModelPackage.PartialBytes(targetDirectory, Files);

    /// <summary>模型包在、文件齐全（大小对）时返回版本，否则 null。不核对 sha256。</summary>
    public static int? TryReadVersion(string directory)
    {
        try { return ReadManifest(directory).Version; }
        catch (CutoutModelUnavailableException) { return null; }
    }

    public static (int Version, IReadOnlyList<ModelFile> Files) ReadManifest(string directory, bool verifyHashes = false) =>
        ModelPackage.ReadManifest(directory, ManifestFile, [MattingId], Fail, verifyHashes);

    private static Exception Fail(string message, Exception? inner) => new CutoutModelUnavailableException(message, inner);
}

/// <summary>检测到的一个东西（像素坐标，在传进来的那张图上）。<see cref="Class"/> 是 COCO 的类号，-1 = 「显眼的」那遍找到的。</summary>
public sealed record ObjectBox(int Class, float Score, float X, float Y, float W, float H)
{
    public string Label => Class >= 0 && Class < CocoClasses.Names.Count ? CocoClasses.Names[Class] : "salient";
}

/// <summary>找主体要的两个模型（测试里换成假的）。</summary>
public interface ISubjectModels
{
    /// <summary>找东西：COCO 80 类，分数 ≥ <see cref="CutoutModels.DetectScoreThreshold"/>，按类做过 NMS。</summary>
    IReadOnlyList<ObjectBox> Detect(BgraImage img);

    /// <summary>
    /// 抠边：把 img 上的矩形 (x, y, w, h)（可以是小数）不保持比例地缩放到 <see cref="MatteSize"/> 见方，
    /// 返回 MatteSize × MatteSize 的透明度（0..1）。
    /// </summary>
    float[] Matte(BgraImage img, float x, float y, float w, float h);

    int MatteSize { get; }
}

/// <summary>COCO 的 80 类（YOLOX 的输出顺序）。</summary>
public static class CocoClasses
{
    public static readonly IReadOnlyList<string> Names =
    [
        "person", "bicycle", "car", "motorcycle", "airplane", "bus", "train", "truck", "boat", "traffic light", "fire hydrant", "stop sign",
        "parking meter", "bench", "bird", "cat", "dog", "horse", "sheep", "cow", "elephant", "bear", "zebra", "giraffe", "backpack", "umbrella",
        "handbag", "tie", "suitcase", "frisbee", "skis", "snowboard", "sports ball", "kite", "baseball bat", "baseball glove", "skateboard",
        "surfboard", "tennis racket", "bottle", "wine glass", "cup", "fork", "knife", "spoon", "bowl", "banana", "apple", "sandwich", "orange",
        "broccoli", "carrot", "hot dog", "pizza", "donut", "cake", "chair", "couch", "potted plant", "bed", "dining table", "toilet", "tv",
        "laptop", "mouse", "remote", "keyboard", "cell phone", "microwave", "oven", "toaster", "sink", "refrigerator", "book", "clock", "vase",
        "scissors", "teddy bear", "hair drier", "toothbrush",
    ];

    public const int Person = 0, Cat = 15, Dog = 16, Couch = 57, Bed = 59, DiningTable = 60, Tv = 62;

    /// <summary>界面上的叫法（和 <see cref="Names"/> 一一对应）。</summary>
    public static readonly IReadOnlyList<string> ChineseNames =
    [
        L("人"), L("自行车"), L("汽车"), L("摩托车"), L("飞机"), L("公交车"), L("火车"), L("卡车"), L("船"), L("红绿灯"), L("消防栓"), L("停车标志"),
        L("停车计时器"), L("长椅"), L("鸟"), L("猫"), L("狗"), L("马"), L("羊"), L("牛"), L("大象"), L("熊"), L("斑马"), L("长颈鹿"), L("背包"), L("伞"),
        L("手提包"), L("领带"), L("行李箱"), L("飞盘"), L("滑雪板"), L("滑雪板"), L("球"), L("风筝"), L("球棒"), L("棒球手套"), L("滑板"),
        L("冲浪板"), L("网球拍"), L("瓶子"), L("酒杯"), L("杯子"), L("叉子"), L("刀"), L("勺子"), L("碗"), L("香蕉"), L("苹果"), L("三明治"), L("橙子"),
        L("西兰花"), L("胡萝卜"), L("热狗"), L("比萨"), L("甜甜圈"), L("蛋糕"), L("椅子"), L("沙发"), L("盆栽"), L("床"), L("餐桌"), L("马桶"), L("电视"),
        L("笔记本电脑"), L("鼠标"), L("遥控器"), L("键盘"), L("手机"), L("微波炉"), L("烤箱"), L("烤面包机"), L("水槽"), L("冰箱"), L("书"), L("钟"), L("花瓶"),
        L("剪刀"), L("玩偶"), L("吹风机"), L("牙刷"),
    ];

    /// <summary>界面上的叫法；不认识的类（整张图补出来的）叫「东西」。</summary>
    public static string ChineseName(int cls) => cls >= 0 && cls < ChineseNames.Count ? ChineseNames[cls] : L("物体");
}

/// <summary>
/// 真的模型：YOLOX-S（人物识别带着的，随应用安装）+ BiRefNet-lite（下载的抠图模型包）。
/// 先试 DirectML，加不上退回 CPU（第 0 步：GTX 1080 抠一遍 0.26 秒，i7-8700K CPU 6.5 秒）。同一时间只跑一个（加锁）。
/// </summary>
public sealed class CutoutModels : ISubjectModels, IDisposable
{
    public const int BiRefNetSize = 1024;
    public const float DetectScoreThreshold = 0.3f;
    public const float DetectNmsIou = 0.45f;

    private readonly InferenceSession _detector, _matting;
    private readonly string _detectorInput, _mattingInput;
    private readonly object _lock = new();

    public InferenceDevice Device { get; }
    public int MatteSize => BiRefNetSize;

    private CutoutModels(InferenceSession detector, InferenceSession matting, InferenceDevice device)
    {
        (_detector, _matting, Device) = (detector, matting, device);
        _detectorInput = detector.InputMetadata.Keys.First();
        _mattingInput = matting.InputMetadata.Keys.First();
    }

    /// <param name="cutoutDirectory">抠图模型包文件夹。</param>
    /// <param name="faceModelDirectory">应用自带的人物识别模型文件夹（Assets\models，里面有 YOLOX）。</param>
    public static CutoutModels Load(string cutoutDirectory, string faceModelDirectory, bool preferGpu = true, int cpuThreads = 0)
    {
        var (_, files) = CutoutModelPackage.ReadManifest(cutoutDirectory);
        var mattingPath = Path.Combine(cutoutDirectory, files.First(f => f.Id == CutoutModelPackage.MattingId).File);
        string detectorPath;
        try
        {
            var (_, faces) = FaceModels.ReadManifest(faceModelDirectory);
            detectorPath = Path.Combine(faceModelDirectory, faces.First(m => m.Id == FaceModels.PetDetectorId).File);
        }
        catch (Exception e) when (e is FaceModelsUnavailableException or InvalidOperationException)
        {
            throw new CutoutModelUnavailableException(L($"物体检测模型（YOLOX）无法加载：{e.Message}"), e);
        }
        if (cpuThreads <= 0) cpuThreads = Math.Max(1, Environment.ProcessorCount - 1);
        if (preferGpu)
        {
            try { return Create(detectorPath, mattingPath, InferenceDevice.DirectML, cpuThreads); }
            catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException) { }
        }
        try { return Create(detectorPath, mattingPath, InferenceDevice.Cpu, cpuThreads); }
        catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new CutoutModelUnavailableException(L($"主体提取模型无法加载：{e.Message}"), e);
        }
    }

    private static CutoutModels Create(string detectorPath, string mattingPath, InferenceDevice device, int cpuThreads)
    {
        InferenceSession? d = null;
        try
        {
            d = Open(detectorPath, device, cpuThreads);
            var m = Open(mattingPath, device, cpuThreads);
            return new CutoutModels(d, m, device);
        }
        catch
        {
            d?.Dispose();
            throw;
        }
    }

    private static InferenceSession Open(string path, InferenceDevice device, int cpuThreads)
    {
        using var o = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = cpuThreads,
            InterOpNumThreads = 1,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        if (device == InferenceDevice.DirectML)
        {
            o.EnableMemoryPattern = false;
            o.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            o.AppendExecutionProvider_DML(0);
        }
        return new InferenceSession(path, o);
    }

    public IReadOnlyList<ObjectBox> Detect(BgraImage img)
    {
        var (data, ratio) = FaceDetection.YoloxInputOf(img);
        float[] raw;
        lock (_lock)
        {
            using var res = _detector.Run([NamedOnnxValue.CreateFromTensor(_detectorInput,
                new DenseTensor<float>(data, [1, 3, FaceDetection.YoloxSize, FaceDetection.YoloxSize]))]);
            raw = res.First().AsTensor<float>().ToArray();
        }
        return DecodeYolox(raw, ratio, img.Width, img.Height);
    }

    /// <summary>YOLOX 的输出（8400 × 85）→ 每个格子分数最高的那一类，分数 ≥ 阈值，按类 NMS，裁到图里。</summary>
    public static List<ObjectBox> DecodeYolox(ReadOnlySpan<float> o, float ratio, int width, int height, float threshold = DetectScoreThreshold)
    {
        var all = new List<ObjectBox>();
        int idx = 0;
        foreach (int st in (ReadOnlySpan<int>)[8, 16, 32])
        {
            int n = FaceDetection.YoloxSize / st;
            for (int gy = 0; gy < n; gy++)
                for (int gx = 0; gx < n; gx++, idx++)
                {
                    int b = idx * 85;
                    if (b + 85 > o.Length) return Nms(all, width, height);
                    float obj = o[b + 4];
                    if (obj < threshold) continue;
                    int best = 0; float bs = 0;
                    for (int c = 0; c < 80; c++) { float v = obj * o[b + 5 + c]; if (v > bs) { bs = v; best = c; } }
                    if (bs < threshold) continue;
                    float cx = (o[b] + gx) * st, cy = (o[b + 1] + gy) * st, w = MathF.Exp(o[b + 2]) * st, h = MathF.Exp(o[b + 3]) * st;
                    all.Add(new ObjectBox(best, bs, (cx - w / 2) / ratio, (cy - h / 2) / ratio, w / ratio, h / ratio));
                }
        }
        return Nms(all, width, height);
    }

    private static List<ObjectBox> Nms(List<ObjectBox> all, int width, int height)
    {
        var keep = new List<ObjectBox>();
        foreach (var d in all.OrderByDescending(d => d.Score))
            if (!keep.Any(k => k.Class == d.Class && Iou(k, d) > DetectNmsIou)) keep.Add(d);
        var clipped = new List<ObjectBox>(keep.Count);
        foreach (var d in keep)
        {
            float x1 = Math.Clamp(d.X, 0, width), y1 = Math.Clamp(d.Y, 0, height);
            float x2 = Math.Clamp(d.X + d.W, 0, width), y2 = Math.Clamp(d.Y + d.H, 0, height);
            if (x2 - x1 >= 1 && y2 - y1 >= 1) clipped.Add(d with { X = x1, Y = y1, W = x2 - x1, H = y2 - y1 });
        }
        return clipped;
    }

    internal static float Iou(ObjectBox a, ObjectBox b)
    {
        float ix = Math.Max(0, Math.Min(a.X + a.W, b.X + b.W) - Math.Max(a.X, b.X));
        float iy = Math.Max(0, Math.Min(a.Y + a.H, b.Y + b.H) - Math.Max(a.Y, b.Y));
        float i = ix * iy;
        return i / (a.W * a.H + b.W * b.H - i + 1e-6f);
    }

    public float[] Matte(BgraImage img, float x, float y, float w, float h)
    {
        var input = MattingInput(img, x, y, w, h, BiRefNetSize);
        float[] o;
        lock (_lock)
        {
            using var res = _matting.Run([NamedOnnxValue.CreateFromTensor(_mattingInput,
                new DenseTensor<float>(input, [1, 3, BiRefNetSize, BiRefNetSize]))]);
            o = res.First().AsTensor<float>().ToArray();
        }
        for (int i = 0; i < o.Length; i++) o[i] = 1f / (1f + MathF.Exp(-o[i]));
        return o;
    }

    private static readonly float[] s_mean = [0.485f, 0.456f, 0.406f], s_std = [0.229f, 0.224f, 0.225f];

    /// <summary>BiRefNet 的输入：矩形缩放到 size 见方（缩小按面积平均，放大双线性），RGB，按 ImageNet 归一化，NCHW。</summary>
    public static float[] MattingInput(BgraImage img, float x, float y, float w, float h, int size)
    {
        var rgb = Resample.Region(img, x, y, w, h, size, size);
        int plane = size * size;
        var d = new float[3 * plane];
        for (int i = 0; i < plane; i++)
        {
            int o = i * 4;
            d[i] = (rgb[o + 2] / 255f - s_mean[0]) / s_std[0];
            d[plane + i] = (rgb[o + 1] / 255f - s_mean[1]) / s_std[1];
            d[2 * plane + i] = (rgb[o] / 255f - s_mean[2]) / s_std[2];
        }
        return d;
    }

    public void Dispose()
    {
        _detector.Dispose();
        _matting.Dispose();
    }
}
