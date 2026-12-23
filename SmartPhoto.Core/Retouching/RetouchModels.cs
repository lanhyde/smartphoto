using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Ml;

namespace SmartPhoto.Core.Retouching;

/// <summary>修补模型缺了、坏了、加载不了：每一笔用自带的补法（docs/design/retouch.md 第 7 节）。</summary>
public sealed class RetouchModelUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>补一块：输入 Size × Size 的 RGB（每像素 3 字节）和遮罩（非 0 = 要补），输出同样大小的 RGB。</summary>
public interface IInpaintModel
{
    int Size { get; }
    byte[] Inpaint(byte[] rgb, byte[] mask);
}

/// <summary>
/// 修补模型包（docs/design/retouch.md 第 3.3 节、第 11 节第 0 步）：LaMa big-lama（Apache-2.0），改成固定 512、能在 DirectML 上跑的版本
///（tools/retouch/）。放在 Hugging Face，地址锁到一次提交，和场景模型一样用 <see cref="ModelPackage"/> 下载、导入、核对。
/// </summary>
public static class RetouchModelPackage
{
    public const string ManifestFile = "retouch-models.json";
    public const string InpaintId = "inpaint";

    /// <summary>模型包的版本（和清单里的 version 一样）。换模型时改版本、换提交、改下面的文件表。</summary>
    public const int Version = 1;

    /// <summary>和场景模型放在同一个仓库（2026-12-08 你定的，第 10 节第 5 条改了），各自锁自己的提交、各有各的清单。</summary>
    public const string Repository = "promisecode81/smartphoto-scene-models";
    /// <summary>空 = 还没有下载地址，设置里只能从文件夹导入。</summary>
    public const string Commit = "42a8d954df75dcb1809a20c864cb7642bbeedc26";
    public static bool CanDownload => Commit.Length > 0;
    public const string BaseUrl = $"https://huggingface.co/{Repository}/resolve/{Commit}/";
    public const string PageUrl = $"https://huggingface.co/{Repository}/tree/{Commit}";

    /// <summary>模型包的文件：清单本身也在里面（它的 sha256 也固定）。</summary>
    public static readonly IReadOnlyList<ModelFile> Files =
    [
        new("manifest", ManifestFile, "11c419125d0de659cff87f8e838cfc6baae6f41c280adfbe71354a4b46ae4f54", 717),
        new(InpaintId, "lama.onnx", "c36f3e462950bbd9a3a0f452f8d17cf3ac72729b116c41cd64235bae732895ba", 209_072_621),
    ];

    /// <summary>一共多少字节（约 209 MB）。</summary>
    public static long TotalBytes => Files.Sum(f => f.Size);

    public static Task DownloadAsync(HttpClient http, string targetDirectory, IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        CanDownload
            ? ModelPackage.DownloadAsync(http, BaseUrl, Files, targetDirectory, progress, ct, Fail)
            : throw new RetouchModelUnavailableException(L("修补模型暂无下载地址"));

    public static Task<IReadOnlyList<string>> ImportAsync(string sourceDirectory, string targetDirectory,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        ModelPackage.ImportAsync(Files, sourceDirectory, targetDirectory, progress, ct);

    public static void Delete(string targetDirectory) => ModelPackage.Delete(targetDirectory);

    public static long PartialBytes(string targetDirectory) => ModelPackage.PartialBytes(targetDirectory, Files);

    /// <summary>模型包在、文件齐全（大小对）时返回版本，否则 null。不核对 sha256。</summary>
    public static int? TryReadVersion(string directory)
    {
        try { return ReadManifest(directory).Version; }
        catch (RetouchModelUnavailableException) { return null; }
    }

    public static (int Version, IReadOnlyList<ModelFile> Files) ReadManifest(string directory, bool verifyHashes = false) =>
        ModelPackage.ReadManifest(directory, ManifestFile, [InpaintId], Fail, verifyHashes);

    private static Exception Fail(string message, Exception? inner) => new RetouchModelUnavailableException(message, inner);
}

/// <summary>
/// LaMa：输入 image float32 [1,3,512,512]（RGB 0..1）、mask float32 [1,1,512,512]（1 = 要补），输出 [1,3,512,512]（RGB 0..255）。
/// 先试 DirectML，加不上退回 CPU（第 0 步：GTX 1080 一块 0.33 秒，i7-8700K CPU 2.6 秒）。同一时间只跑一块（加锁）。
/// </summary>
public sealed class LamaInpaintModel : IInpaintModel, IDisposable
{
    public const int ModelSize = 512;

    private readonly InferenceSession _session;
    private readonly string _imageName, _maskName;
    private readonly object _lock = new();

    public int Size => ModelSize;
    public InferenceDevice Device { get; }

    private LamaInpaintModel(InferenceSession session, InferenceDevice device)
    {
        _session = session;
        Device = device;
        var names = session.InputMetadata.Keys.ToArray();
        if (names.Length != 2) throw new RetouchModelUnavailableException(L($"修补模型的输入数量不正确（{names.Length} 个）"));
        _imageName = names.Contains("image") ? "image" : names[0];
        _maskName = names.Contains("mask") ? "mask" : names[1];
    }

    /// <param name="preferGpu">先试 DirectML；失败（没有 DirectX 12 显卡、驱动出错）退回 CPU。</param>
    public static LamaInpaintModel Load(string directory, bool preferGpu = true, int cpuThreads = 4)
    {
        var (_, files) = RetouchModelPackage.ReadManifest(directory);
        var path = Path.Combine(directory, files.First(f => f.Id == RetouchModelPackage.InpaintId).File);
        if (preferGpu)
        {
            try { return new LamaInpaintModel(Open(path, InferenceDevice.DirectML, cpuThreads), InferenceDevice.DirectML); }
            catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException) { }
        }
        try { return new LamaInpaintModel(Open(path, InferenceDevice.Cpu, cpuThreads), InferenceDevice.Cpu); }
        catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new RetouchModelUnavailableException(L($"无法加载修补模型：{e.Message}"), e);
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

    public byte[] Inpaint(byte[] rgb, byte[] mask)
    {
        const int S = ModelSize, N = S * S;
        if (rgb.Length < N * 3 || mask.Length < N) throw new ArgumentException(L("输入不是 512 × 512。"));
        var img = new DenseTensor<float>([1, 3, S, S]);
        var m = new DenseTensor<float>([1, 1, S, S]);
        var ib = img.Buffer.Span;
        var mb = m.Buffer.Span;
        for (int i = 0; i < N; i++)
        {
            ib[i] = rgb[i * 3] / 255f;
            ib[N + i] = rgb[i * 3 + 1] / 255f;
            ib[2 * N + i] = rgb[i * 3 + 2] / 255f;
            mb[i] = mask[i] != 0 ? 1f : 0f;
        }
        var outRgb = new byte[N * 3];
        lock (_lock)
        {
            using var res = _session.Run([NamedOnnxValue.CreateFromTensor(_imageName, img), NamedOnnxValue.CreateFromTensor(_maskName, m)]);
            var t = res.First().AsTensor<float>();
            var o = t is DenseTensor<float> d ? d.Buffer.Span : t.ToArray();
            for (int i = 0; i < N; i++)
                for (int c = 0; c < 3; c++)
                    outRgb[i * 3 + c] = (byte)Math.Clamp(MathF.Round(o[c * N + i]), 0, 255);
        }
        return outRgb;
    }

    public void Dispose() => _session.Dispose();
}
