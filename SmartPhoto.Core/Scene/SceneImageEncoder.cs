using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Scene;

/// <summary>
/// 图片 → 512 维特征（式样书第 6 节）。输入是缩略图（短边 320）解码出来的图：短边缩到 224、取中间 224×224，
/// RGB，减 CLIP 的均值、除标准差。特征归一化成单位长度，和文字特征的点积就是余弦相似度。
/// 优先用 DirectML，失败退回 CPU。<see cref="Encode"/> 可以多线程同时调用。
/// </summary>
public sealed class SceneImageEncoder : IDisposable
{
    public const int InputSize = 224;
    private static readonly float[] s_mean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] s_std = [0.26862954f, 0.26130258f, 0.27577711f];

    private readonly InferenceSession _session;
    private readonly string _input;

    public InferenceDevice Device { get; }

    /// <summary>scene-models.json 的 version：换了模型就加一，后台按新版本重做。</summary>
    public int Version { get; }

    private SceneImageEncoder(InferenceSession session, InferenceDevice device, int version)
    {
        (_session, Device, Version) = (session, device, version);
        _input = session.InputMetadata.Keys.First();
    }

    public static SceneImageEncoder Load(string directory, bool preferGpu = true, int cpuThreads = 0)
    {
        var (version, files) = SceneModels.ReadManifest(directory);
        var path = SceneModels.PathOf(directory, files, SceneModels.ImageEncoderId);
        if (cpuThreads <= 0) cpuThreads = Math.Max(1, Environment.ProcessorCount / 2);
        if (preferGpu)
        {
            try { return new SceneImageEncoder(SceneModels.Open(path, InferenceDevice.DirectML, cpuThreads), InferenceDevice.DirectML, version); }
            catch (Exception) { /* 退回 CPU */ }
        }
        try { return new SceneImageEncoder(SceneModels.Open(path, InferenceDevice.Cpu, cpuThreads), InferenceDevice.Cpu, version); }
        catch (Exception e) { throw new SceneModelsUnavailableException(L("无法加载图片模型：") + e.Message, e); }
    }

    /// <summary>短边缩到 224、取中间的正方形（双线性），按 RGB 排、归一化。</summary>
    public static DenseTensor<float> Preprocess(BgraImage img)
    {
        float side = Math.Min(img.Width, img.Height);
        var sq = img.CropSquare(img.Width / 2f, img.Height / 2f, side, InputSize);
        var t = new DenseTensor<float>([1, 3, InputSize, InputSize]);
        var span = t.Buffer.Span;
        const int plane = InputSize * InputSize;
        for (int i = 0; i < plane; i++)
        {
            int o = i * 4;
            span[i] = (sq.Pixels[o + 2] / 255f - s_mean[0]) / s_std[0];
            span[plane + i] = (sq.Pixels[o + 1] / 255f - s_mean[1]) / s_std[1];
            span[2 * plane + i] = (sq.Pixels[o] / 255f - s_mean[2]) / s_std[2];
        }
        return t;
    }

    public float[] Encode(BgraImage img)
    {
        using var res = _session.Run([NamedOnnxValue.CreateFromTensor(_input, Preprocess(img))]);
        return SceneVectors.Normalize(res.First().AsEnumerable<float>().ToArray());
    }

    public void Dispose() => _session.Dispose();
}
