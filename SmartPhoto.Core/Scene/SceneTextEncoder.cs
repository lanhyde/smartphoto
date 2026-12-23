using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Scene;

/// <summary>
/// 搜索词 → 512 维特征（式样书第 3、5 节）。XLM-R 分词：&lt;s&gt;(0) + 分词 + &lt;/s&gt;(2)，用 &lt;pad&gt;(1) 补到 77
/// （模型按 pad 自己算注意力掩码）。文字编码器是 int8，只在搜索时用，跑在 CPU 上（第 0 步实测一个词约 30 ms），
/// 第一次搜索时再加载（约 1 秒，不占后台分析的内存）。<see cref="Encode"/> 可以多线程同时调用。
/// </summary>
public sealed class SceneTextEncoder : IDisposable
{
    public const int ContextLength = 77;
    public const int BosId = 0, PadId = 1, EosId = 2;

    private readonly InferenceSession _session;
    private readonly Tokenizer _tokenizer;
    private readonly string _input;

    public int Version { get; }

    private SceneTextEncoder(InferenceSession session, Tokenizer tokenizer, int version)
    {
        (_session, _tokenizer, Version) = (session, tokenizer, version);
        _input = session.InputMetadata.Keys.First();
    }

    public static SceneTextEncoder Load(string directory, int cpuThreads = 2)
    {
        var (version, files) = SceneModels.ReadManifest(directory);
        try
        {
            Tokenizer tok;
            using (var st = File.OpenRead(SceneModels.PathOf(directory, files, SceneModels.TokenizerId)))
                tok = SentencePieceTokenizer.CreateFromTokenizerJson(st, false, false);
            var session = SceneModels.Open(SceneModels.PathOf(directory, files, SceneModels.TextEncoderId), InferenceDevice.Cpu, cpuThreads);
            return new SceneTextEncoder(session, tok, version);
        }
        catch (Exception e) when (e is not SceneModelsUnavailableException)
        {
            throw new SceneModelsUnavailableException(L("无法加载文字模型：") + e.Message, e);
        }
    }

    /// <summary>分词结果 → 模型输入：开头 &lt;s&gt;、结尾 &lt;/s&gt;，太长截掉，用 &lt;pad&gt; 补到 77。</summary>
    public static int[] BuildInput(IReadOnlyList<int> pieces)
    {
        var ids = new int[ContextLength];
        Array.Fill(ids, PadId);
        ids[0] = BosId;
        int n = Math.Min(pieces.Count, ContextLength - 2);
        for (int i = 0; i < n; i++) ids[i + 1] = pieces[i];
        ids[n + 1] = EosId;
        return ids;
    }

    public IReadOnlyList<int> Tokenize(string text) => _tokenizer.EncodeToIds(text.Trim());

    public float[] Encode(string text)
    {
        var t = new DenseTensor<int>(BuildInput(Tokenize(text)), [1, ContextLength]);
        using var res = _session.Run([NamedOnnxValue.CreateFromTensor(_input, t)]);
        return SceneVectors.Normalize(res.First().AsEnumerable<float>().ToArray());
    }

    public void Dispose() => _session.Dispose();
}
