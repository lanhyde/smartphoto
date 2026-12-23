using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace SmartPhoto.Core.Faces;

public enum InferenceDevice { Cpu, DirectML }

/// <summary>Assets/models/models.json 里的一项。</summary>
public sealed record ModelEntry(string Id, string File, string Sha256, long Size);

/// <summary>模型文件缺了、大小不对、加载不了：人物识别不可用，其余功能照常（式样书第 9 节）。</summary>
public sealed class FaceModelsUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 人物与宠物识别的四个模型（式样书 docs/design/people-pets.md 第 3、4、8.1 节）：
/// YuNet（找人脸）、SFace（人脸特征）、YOLOX-S（找猫狗）、DINOv2-S fp16（宠物特征）。
/// 优先用 DirectML（显卡），加不上或建会话失败时整套退回 CPU。<see cref="InferenceSession.Run(IReadOnlyCollection{NamedOnnxValue})"/>
/// 可以多线程同时调用。
/// </summary>
public sealed class FaceModels : IDisposable
{
    public const string FaceDetectorId = "face-detector";
    public const string FaceEmbedderId = "face-embedder";
    public const string PetDetectorId = "pet-detector";
    public const string PetEmbedderId = "pet-embedder";

    internal InferenceSession FaceDetector { get; }
    internal InferenceSession FaceEmbedder { get; }
    internal InferenceSession PetDetector { get; }
    internal InferenceSession PetEmbedder { get; }

    public InferenceDevice Device { get; }

    /// <summary>models.json 的 version：换了模型就加一，后台按新版本重做。</summary>
    public int Version { get; }

    private FaceModels(InferenceSession fd, InferenceSession fe, InferenceSession pd, InferenceSession pe, InferenceDevice device, int version)
    {
        (FaceDetector, FaceEmbedder, PetDetector, PetEmbedder, Device, Version) = (fd, fe, pd, pe, device, version);
    }

    /// <summary>读 models.json，检查每个文件在、大小对（<paramref name="verifyHashes"/> 时再核对 sha256）。</summary>
    public static (int Version, IReadOnlyList<ModelEntry> Models) ReadManifest(string modelDirectory, bool verifyHashes = false)
    {
        var manifestPath = Path.Combine(modelDirectory, "models.json");
        if (!File.Exists(manifestPath)) throw new FaceModelsUnavailableException(L($"未找到 {manifestPath}"));
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        int version = doc.RootElement.GetProperty("version").GetInt32();
        var models = new List<ModelEntry>();
        foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
        {
            var e = new ModelEntry(m.GetProperty("id").GetString()!, m.GetProperty("file").GetString()!,
                m.GetProperty("sha256").GetString()!, m.GetProperty("size").GetInt64());
            var path = Path.Combine(modelDirectory, e.File);
            var info = new FileInfo(path);
            if (!info.Exists) throw new FaceModelsUnavailableException(L($"缺少模型文件 {e.File}"));
            // Git LFS 没拉下来时是一百多字节的指针文件：大小对不上
            if (info.Length != e.Size) throw new FaceModelsUnavailableException(L($"模型文件 {e.File} 大小不正确（{info.Length}，应为 {e.Size}）"));
            if (verifyHashes)
            {
                using var s = File.OpenRead(path);
                var hash = Convert.ToHexStringLower(SHA256.HashData(s));
                if (hash != e.Sha256) throw new FaceModelsUnavailableException(L($"模型文件 {e.File} 校验失败"));
            }
            models.Add(e);
        }
        return (version, models);
    }

    /// <param name="preferGpu">先试 DirectML；失败（没有 DirectX 12 显卡、x86 版没有 DirectML、驱动出错）退回 CPU。</param>
    /// <param name="cpuThreads">CPU 上每个模型用几个线程（后台识别不要占满所有核）。</param>
    public static FaceModels Load(string modelDirectory, bool preferGpu = true, int cpuThreads = 0)
    {
        var (version, models) = ReadManifest(modelDirectory);
        string PathOf(string id) => Path.Combine(modelDirectory,
            models.FirstOrDefault(m => m.Id == id)?.File ?? throw new FaceModelsUnavailableException(L($"models.json 中未包含 {id}")));
        if (cpuThreads <= 0) cpuThreads = Math.Max(1, Environment.ProcessorCount / 2);

        if (preferGpu)
        {
            try { return Create(PathOf, InferenceDevice.DirectML, cpuThreads, version); }
            catch (Exception) { /* 退回 CPU */ }
        }
        try { return Create(PathOf, InferenceDevice.Cpu, cpuThreads, version); }
        catch (Exception e) { throw new FaceModelsUnavailableException(L("无法加载模型：") + e.Message, e); }
    }

    private static FaceModels Create(Func<string, string> pathOf, InferenceDevice device, int cpuThreads, int version)
    {
        var opened = new List<InferenceSession>();
        try
        {
            InferenceSession Open(string id)
            {
                using var o = new SessionOptions
                {
                    // ONNX Runtime 1.24.4：CPU 上 DINOv2 fp16 用 ORT_ENABLE_ALL 加载失败（SimplifiedLayerNormFusion 找不到节点），
                    // 降到 EXTENDED 就好（第 0 步记录）；DirectML 上没事
                    GraphOptimizationLevel = device == InferenceDevice.Cpu && id == PetEmbedderId
                        ? GraphOptimizationLevel.ORT_ENABLE_EXTENDED : GraphOptimizationLevel.ORT_ENABLE_ALL,
                    IntraOpNumThreads = cpuThreads,
                    InterOpNumThreads = 1,
                    LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                };
                if (device == InferenceDevice.DirectML)
                {
                    // DirectML 要求：关掉内存复用规划、顺序执行
                    o.EnableMemoryPattern = false;
                    o.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                    o.AppendExecutionProvider_DML(0);
                }
                var s = new InferenceSession(pathOf(id), o);
                opened.Add(s);
                return s;
            }
            return new FaceModels(Open(FaceDetectorId), Open(FaceEmbedderId), Open(PetDetectorId), Open(PetEmbedderId), device, version);
        }
        catch
        {
            foreach (var s in opened) s.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        FaceDetector.Dispose();
        FaceEmbedder.Dispose();
        PetDetector.Dispose();
        PetEmbedder.Dispose();
    }
}
