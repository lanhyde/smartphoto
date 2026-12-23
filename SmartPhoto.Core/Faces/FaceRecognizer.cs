using SmartPhoto.Core.Duplicates;

namespace SmartPhoto.Core.Faces;

/// <summary>一张脸 / 一只猫狗能不能拿来分组，和用来判断的几个量。</summary>
public sealed record FaceQuality(float ShortSide, float RollDegrees, float NosePosition, double Sharpness, bool Groupable);

/// <summary>
/// 照片里认出的一张脸或一只猫狗。框和关键点都是相对坐标（0–1，相对转正以后的整张图），
/// 这样和分析时解码到多大无关。特征是单位长度（人 128 维、猫狗 384 维）。
/// </summary>
public sealed record RecognizedFace(
    FaceKind Kind, float X, float Y, float W, float H, float Score, float[] Landmarks, FaceQuality Quality, float[] Embedding);

/// <summary>
/// 一张照片走一遍：找人脸 → 对齐、算特征 → 找猫狗 → 算特征（式样书第 3、4 节、8.3 节）。
/// 能不能分组的条件是第 0 步在自己的图库上定的（docs/design/people-pets.md 第 13 节）。
/// </summary>
public static class FaceRecognizer
{
    /// <summary>脸框短边至少这么多像素（在长边 1280 的图上）。第 0 步从 40 放宽到 32。</summary>
    public const float MinFaceSide = 32;
    public const float MinFaceScore = 0.8f;
    /// <summary>两眼连线最多歪多少度。</summary>
    public const float MaxRollDegrees = 45;
    /// <summary>对齐后 112×112 灰度的拉普拉斯方差至少这么多。第 0 步从 20 放宽到 10。</summary>
    public const double MinFaceSharpness = 10;
    /// <summary>鼻尖在两眼之间的位置（0.5 是正脸）：在这个范围外算侧得太厉害。第 0 步从 0.15 放宽到 0.10。</summary>
    public const float NoseMargin = 0.10f;
    /// <summary>一张照片最多拿多少张脸参与分组（合影、人群：取最大的）。</summary>
    public const int MaxGroupableFacesPerPhoto = 20;

    public const float MinPetSide = 80;
    public const float MinPetScore = 0.5f;

    public static FaceQuality AssessFace(Detection d, BgraImage aligned)
    {
        var lm = d.Landmarks;
        float dx = lm[2] - lm[0], dy = lm[3] - lm[1];
        float roll = MathF.Abs(MathF.Atan2(dy, dx) * 180 / MathF.PI);
        float nose = MathF.Abs(dx) < 1e-3f ? 0 : (lm[4] - lm[0]) / dx;
        double sharp = Sharpness.LaplacianVariance(GrayPixels.FromBgra(aligned.Pixels, aligned.Width, aligned.Height), aligned.Width, aligned.Height);
        bool ok = d.ShortSide >= MinFaceSide && d.Score >= MinFaceScore && roll <= MaxRollDegrees
            && sharp >= MinFaceSharpness && nose > NoseMargin && nose < 1 - NoseMargin;
        return new FaceQuality(d.ShortSide, roll, nose, sharp, ok);
    }

    public static FaceQuality AssessPet(Detection d) =>
        new(d.ShortSide, 0, 0.5f, 0, d.ShortSide >= MinPetSide && d.Score >= MinPetScore);

    /// <summary>
    /// 识别一张图（应用项目解码到长边 <see cref="FaceDetection.AnalyzeLongSide"/>、已转正）。
    /// 人脸全部记下来（不能分组的也算特征，以后放宽条件不用重做）；能分组的超过 20 张时只留最大的 20 张。
    /// </summary>
    public static List<RecognizedFace> Recognize(FaceModels models, BgraImage img, CancellationToken ct = default)
    {
        var result = new List<RecognizedFace>();
        float sx = 1f / img.Width, sy = 1f / img.Height;
        float[] Rel(float[] lm) => lm.Select((v, i) => i % 2 == 0 ? v * sx : v * sy).ToArray();

        var people = new List<RecognizedFace>();
        foreach (var d in FaceDetection.DetectFaces(models, img))
        {
            ct.ThrowIfCancellationRequested();
            var aligned = FaceEmbedding.AlignFace(img, d.Landmarks);
            var q = AssessFace(d, aligned);
            var emb = FaceEmbedding.EmbedFace(models, aligned);
            people.Add(new RecognizedFace(FaceKind.Person, d.X * sx, d.Y * sy, d.W * sx, d.H * sy, d.Score, Rel(d.Landmarks), q, emb));
        }
        // 最大的 20 张以外的不参与分组（按框的短边，平局按检测顺序）
        var tooMany = people.Select((f, i) => (f, i)).Where(x => x.f.Quality.Groupable)
            .OrderByDescending(x => x.f.Quality.ShortSide).ThenBy(x => x.i).Skip(MaxGroupableFacesPerPhoto).Select(x => x.i).ToHashSet();
        for (int i = 0; i < people.Count; i++)
            result.Add(tooMany.Contains(i) ? people[i] with { Quality = people[i].Quality with { Groupable = false } } : people[i]);

        ct.ThrowIfCancellationRequested();
        foreach (var d in FaceDetection.DetectPets(models, img))
        {
            ct.ThrowIfCancellationRequested();
            var emb = FaceEmbedding.EmbedPet(models, FaceEmbedding.CropPet(img, d));
            result.Add(new RecognizedFace(d.Kind, d.X * sx, d.Y * sy, d.W * sx, d.H * sy, d.Score, [], AssessPet(d), emb));
        }
        return result;
    }
}
