using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Ml;

namespace SmartPhoto.Core.Colorizing;

/// <summary>上色模型缺了、坏了、加载不了（docs/design/colorize.md 第 5.2 节、第 7 节）：显示黑白，编辑器提示下载。</summary>
public sealed class ColorizeModelUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>猜颜色：输入 Size × Size 的灰（sRGB 0..1，行优先），输出同样大小的颜色图。</summary>
public interface IColorizeModel
{
    int Size { get; }
    ColorMap Predict(float[] grey);
}

/// <summary>
/// 上色模型包（docs/design/colorize.md 第 4 节、第 11 节第 0 步）：DDColor-L（Apache-2.0），导成 512 的 ONNX、权重存 fp16
///（tools/colorize/）。和场景、修补、抠图模型放在同一个 Hugging Face 仓库，地址锁到一次提交，用 <see cref="ModelPackage"/> 下载、导入、核对。
/// </summary>
public static class ColorizeModelPackage
{
    public const string ManifestFile = "colorize-models.json";
    public const string ColorizeId = "colorize";

    /// <summary>模型包的版本（和清单里的 version 一样）。换模型时改版本、换提交、改下面的文件表。</summary>
    public const int Version = 1;

    public const string Repository = "promisecode81/smartphoto-scene-models";
    /// <summary>2026-12-10 你上传的（第 11 节第 0 步）。</summary>
    public const string Commit = "230522279f735732dab7b1fac920934f55082c6e";
    public static bool CanDownload => Commit.Length > 0;
    public const string BaseUrl = $"https://huggingface.co/{Repository}/resolve/{Commit}/";
    public const string PageUrl = $"https://huggingface.co/{Repository}/tree/{Commit}";

    /// <summary>模型包的文件：清单本身也在里面（它的 sha256 也固定）。</summary>
    public static readonly IReadOnlyList<ModelFile> Files =
    [
        new("manifest", ManifestFile, "4892041dad29b285c4e444b005b99ca61e852b24691001cdf480fa9a6dfe6b09", 759),
        new(ColorizeId, "ddcolor.onnx", "cec157d0483c92428185de99e1cd59f703abee969fe39b1149dc1c4b7586de0e", 490_494_362),
    ];

    /// <summary>一共多少字节（约 490 MB）。</summary>
    public static long TotalBytes => Files.Sum(f => f.Size);

    public static Task DownloadAsync(HttpClient http, string targetDirectory, IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        CanDownload
            ? ModelPackage.DownloadAsync(http, BaseUrl, Files, targetDirectory, progress, ct, Fail)
            : throw new ColorizeModelUnavailableException(L("上色模型尚无下载地址"));

    public static Task<IReadOnlyList<string>> ImportAsync(string sourceDirectory, string targetDirectory,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        ModelPackage.ImportAsync(Files, sourceDirectory, targetDirectory, progress, ct);

    public static void Delete(string targetDirectory) => ModelPackage.Delete(targetDirectory);

    public static long PartialBytes(string targetDirectory) => ModelPackage.PartialBytes(targetDirectory, Files);

    /// <summary>模型包在、文件齐全（大小对）时返回版本，否则 null。不核对 sha256。</summary>
    public static int? TryReadVersion(string directory)
    {
        try { return ReadManifest(directory).Version; }
        catch (ColorizeModelUnavailableException) { return null; }
    }

    public static (int Version, IReadOnlyList<ModelFile> Files) ReadManifest(string directory, bool verifyHashes = false) =>
        ModelPackage.ReadManifest(directory, ManifestFile, [ColorizeId], Fail, verifyHashes);

    private static Exception Fail(string message, Exception? inner) => new ColorizeModelUnavailableException(message, inner);
}

/// <summary>
/// DDColor：输入 input float32 [1,3,512,512]（灰的 RGB，0..1），输出 ab float32 [1,2,512,512]（Lab 的 a、b）。
/// 先试 DirectML，加不上退回 CPU（第 0 步：GTX 1080 一张 0.31 秒，i7-8700K CPU 2 秒，加载 2 秒）。同一时间只跑一张（加锁）。
/// </summary>
public sealed class DDColorModel : IColorizeModel, IDisposable
{
    public const int ModelSize = 512;

    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly object _lock = new();

    public int Size => ModelSize;
    public InferenceDevice Device { get; }

    private DDColorModel(InferenceSession session, InferenceDevice device)
    {
        _session = session;
        Device = device;
        var names = session.InputMetadata.Keys.ToArray();
        if (names.Length != 1) throw new ColorizeModelUnavailableException(L($"上色模型的输入有误（{names.Length} 个）"));
        _inputName = names[0];
    }

    /// <param name="preferGpu">先试 DirectML；失败（没有 DirectX 12 显卡、驱动出错）退回 CPU。</param>
    public static DDColorModel Load(string directory, bool preferGpu = true, int cpuThreads = 4)
    {
        var (_, files) = ColorizeModelPackage.ReadManifest(directory);
        var path = Path.Combine(directory, files.First(f => f.Id == ColorizeModelPackage.ColorizeId).File);
        if (preferGpu)
        {
            try { return new DDColorModel(Open(path, InferenceDevice.DirectML, cpuThreads), InferenceDevice.DirectML); }
            catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException) { }
        }
        try { return new DDColorModel(Open(path, InferenceDevice.Cpu, cpuThreads), InferenceDevice.Cpu); }
        catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new ColorizeModelUnavailableException(L($"无法加载上色模型：{e.Message}"), e);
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

    public ColorMap Predict(float[] grey)
    {
        const int S = ModelSize, N = S * S;
        if (grey.Length < N) throw new ArgumentException(L("输入不是 512 × 512。"));
        var input = new DenseTensor<float>([1, 3, S, S]);
        var b = input.Buffer.Span;
        for (int i = 0; i < N; i++) b[i] = b[N + i] = b[2 * N + i] = grey[i];
        lock (_lock)
        {
            using var res = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, input)]);
            var t = res.First().AsTensor<float>();
            if (t.Length < 2L * N) throw new ColorizeModelUnavailableException(L("上色模型的输出有误"));
            return t is DenseTensor<float> d ? ColorMap.FromPlanes(d.Buffer.Span, S) : ColorMap.FromPlanes(t.ToArray(), S);
        }
    }

    public void Dispose() => _session.Dispose();
}
