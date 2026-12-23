using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Ml;

namespace SmartPhoto.Core.Scene;

/// <summary>模型文件缺了、大小不对、加载不了：不按内容搜，其余搜索照常（式样书 docs/design/scene-search.md 第 9 节）。</summary>
public sealed class SceneModelsUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 场景 / 物体搜索的模型包（式样书第 4 节、第 13 节第 0 步）：OpenCLIP XLM-R base ViT-B/32，
/// 图片编码器 fp16、文字编码器 int8、XLM-R 的 tokenizer.json。模型包不随应用安装，第一次打开时下载到一个文件夹，
/// 文件夹里的 scene-models.json 写每个文件的 sha256 和大小。
/// </summary>
public static class SceneModels
{
    public const string ManifestFile = "scene-models.json";
    public const string ImageEncoderId = "image-encoder";
    public const string TextEncoderId = "text-encoder";
    public const string TokenizerId = "tokenizer";

    /// <summary>特征的维数。</summary>
    public const int Dimensions = 512;

    /// <summary>模型包在、文件齐全（大小对）时返回清单的版本，否则 null。不核对 sha256（快，后台每轮读一次）。</summary>
    public static int? TryReadVersion(string directory)
    {
        try { return ReadManifest(directory).Version; }
        catch (SceneModelsUnavailableException) { return null; }
    }

    /// <summary>读 scene-models.json，检查每个文件在、大小对（<paramref name="verifyHashes"/> 时再核对 sha256，下载完以后用）。</summary>
    public static (int Version, IReadOnlyList<ModelFile> Files) ReadManifest(string directory, bool verifyHashes = false) =>
        ModelPackage.ReadManifest(directory, ManifestFile, [ImageEncoderId, TextEncoderId, TokenizerId],
            (m, e) => new SceneModelsUnavailableException(m, e), verifyHashes);

    internal static string PathOf(string directory, IReadOnlyList<ModelFile> files, string id) =>
        Path.Combine(directory, files.First(f => f.Id == id).File);

    internal static InferenceSession Open(string path, InferenceDevice device, int cpuThreads)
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
}
