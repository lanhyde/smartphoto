using SmartPhoto.Core.Scene;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Memories;

/// <summary>
/// 认「拍文件」的照片（docs/design/year-review.md 第 3 节、第 10 节第 5 条）：单据、药瓶、证件、手机界面……
/// 文字识别对竖排、小字、标签认不出来，所以用场景搜索的模型：照片的图像特征（scene_embeddings 里已经有）和
/// 「文件」「普通照片」两组词比，softmax 以后文件那组加起来就是概率（和认误拍的视频片段一样的算法，<see cref="ClipQuality"/>）。
/// 只在装了场景模型时有；概率 ≥ <see cref="Threshold"/> 的回忆里不挑。
/// </summary>
public static class DocumentPhotos
{
    /// <summary>概率达到它就算拍文件。第 0 步看了 3,961 张：≥ 0.8 的几乎全是；0.5–0.7 有博物馆的展品、货架、海报前的人。</summary>
    public const double Threshold = 0.8;

    public static readonly IReadOnlyList<string> DocumentPrompts =
    [
        "a document", "a receipt", "a form", "a printed page", "a certificate", "a medicine bottle", "a prescription",
        "a paper with text", "a label", "a menu", "a ticket", "a whiteboard", "a book page", "an invoice",
        "a screenshot", "a package box", "a product on a table",
    ];

    public static readonly IReadOnlyList<string> NormalPrompts =
    [
        "a landscape", "mountains", "the sky", "clouds", "a city at night", "people", "a woman", "a man", "a child",
        "a baby", "a family", "friends", "a cat", "a dog", "a bird", "flowers", "trees", "autumn leaves", "a building", "a temple",
        "a church", "a tower", "the sea", "a lake", "a river", "food", "a meal", "a sunset", "a street", "a park", "a garden",
        "a statue", "a museum", "a shop", "a train", "an airplane", "a bridge", "an aquarium", "fish", "a toy", "a painting",
    ];

    /// <summary>全部的词：前面是文件的，后面是普通的（<see cref="Probability"/> 按这个顺序收文本特征）。</summary>
    public static IReadOnlyList<string> AllPrompts => [.. DocumentPrompts, .. NormalPrompts];

    /// <summary>拍文件的概率：<paramref name="prompts"/> 是 <see cref="AllPrompts"/> 的文本特征（单位长度）。</summary>
    public static double Probability(ReadOnlySpan<float> image, IReadOnlyList<float[]> prompts) =>
        ClipQuality.PromptShare(image, prompts, DocumentPrompts.Count);

    /// <summary>用文字模型把词算一次（算完就释放）。加载不了抛 <see cref="SceneModelsUnavailableException"/>。</summary>
    public static float[][] EncodePrompts(string sceneModelDirectory)
    {
        using var text = SceneTextEncoder.Load(sceneModelDirectory);
        return [.. AllPrompts.Select(text.Encode)];
    }

    /// <summary>图库里有特征的照片各自拍文件的概率。</summary>
    public static Dictionary<long, double> Score(LibraryDatabase db, int modelVersion, IReadOnlyList<float[]> prompts)
    {
        var result = new Dictionary<long, double>();
        foreach (var (id, vector) in db.GetSceneEmbeddings(modelVersion)) result[id] = Probability(vector, prompts);
        return result;
    }
}
