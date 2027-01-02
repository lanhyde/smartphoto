using Microsoft.ML.OnnxRuntime;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Upscaling;

/// <summary>放大模型缺了、坏了、加载不了、跑不了。</summary>
public sealed class UpscaleModelUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>放大一块：RGB 平面、0..1，输入边长 <see cref="UpscalePlanner.InputSize"/>，输出边长是它的 <see cref="Scale"/> 倍。</summary>
public interface IUpscaleModel
{
    const int Scale = 4;

    /// <param name="input">3 × InputSize × InputSize。</param>
    /// <param name="output">3 × (InputSize × 4) × (InputSize × 4)，写满。</param>
    void Predict(float[] input, float[] output);
}

/// <summary>
/// Real-ESRGAN realesr-general-x4v3（BSD-3-Clause，随程序安装；tools/upscale/），固定输入 1×3×320×320。
/// 先试 DirectML，加不上退回 CPU（第 0 步：GTX 1080 一块 0.04 秒，i7-8700K 0.93 秒）。
/// 运行时显卡出错抛 <see cref="OnnxRuntimeException"/>，由调用方换 CPU 重新加载、从头再跑。
/// </summary>
public sealed class UpscaleModel : IUpscaleModel, IDisposable
{
    /// <summary>models.json 里的 id。</summary>
    public const string ModelId = "upscaler";

    private static readonly long[] InputShape = [1, 3, UpscalePlanner.InputSize, UpscalePlanner.InputSize];
    private static readonly long[] OutputShape =
        [1, 3, UpscalePlanner.InputSize * IUpscaleModel.Scale, UpscalePlanner.InputSize * IUpscaleModel.Scale];

    private readonly InferenceSession _session;
    private readonly string[] _inputNames, _outputNames;
    private readonly object _lock = new();

    public InferenceDevice Device { get; }

    private UpscaleModel(InferenceSession session, InferenceDevice device)
    {
        _session = session;
        Device = device;
        _inputNames = [.. session.InputMetadata.Keys];
        _outputNames = [.. session.OutputMetadata.Keys];
    }

    /// <param name="modelDirectory">Assets/models。</param>
    /// <param name="preferGpu">先试 DirectML；失败（没有 DirectX 12 显卡、驱动出错）退回 CPU。</param>
    /// <param name="cpuThreads">0 = 一半的逻辑核。</param>
    public static UpscaleModel Load(string modelDirectory, bool preferGpu = true, int cpuThreads = 0)
    {
        string path;
        try
        {
            var (_, models) = FaceModels.ReadManifest(modelDirectory);
            path = Path.Combine(modelDirectory, models.FirstOrDefault(m => m.Id == ModelId)?.File
                ?? throw new UpscaleModelUnavailableException(L($"models.json 中未包含 {ModelId}")));
        }
        catch (FaceModelsUnavailableException e) { throw new UpscaleModelUnavailableException(e.Message, e); }
        if (cpuThreads <= 0) cpuThreads = Math.Max(1, Environment.ProcessorCount / 2);

        if (preferGpu)
        {
            try { return new UpscaleModel(Open(path, InferenceDevice.DirectML, cpuThreads), InferenceDevice.DirectML); }
            catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException) { }
        }
        try { return new UpscaleModel(Open(path, InferenceDevice.Cpu, cpuThreads), InferenceDevice.Cpu); }
        catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new UpscaleModelUnavailableException(L("无法加载模型：") + e.Message, e);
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

    public void Predict(float[] input, float[] output)
    {
        using var x = OrtValue.CreateTensorValueFromMemory(input, InputShape);
        using var y = OrtValue.CreateTensorValueFromMemory(output, OutputShape);
        using var run = new RunOptions();
        lock (_lock) _session.Run(run, _inputNames, [x], _outputNames, [y]);
    }

    public void Dispose() => _session.Dispose();
}
