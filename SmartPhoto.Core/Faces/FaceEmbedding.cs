using System.Numerics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SmartPhoto.Core.Faces;

/// <summary>
/// 算特征（式样书第 3、4 节）：人脸按五个关键点对齐到 112×112 → SFace 128 维；猫狗按框裁成正方形 224×224 → DINOv2 384 维。
/// 特征都归一化成单位长度，两个特征的点积就是余弦相似度。
/// </summary>
public static class FaceEmbedding
{
    public const int FaceSize = 112;
    public const int FaceDimensions = 128;
    public const int PetSize = 224;
    public const int PetDimensions = 384;
    /// <summary>猫狗的框放大一点再裁（留一圈轮廓）。</summary>
    public const float PetCropGrow = 1.1f;

    /// <summary>OpenCV FaceRecognizerSF.alignCrop 用的 112×112 模板（五个关键点的位置）。</summary>
    private static readonly float[] s_template = [38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f, 41.5493f, 92.3655f, 70.7299f, 92.2041f];

    /// <summary>
    /// 把五个关键点映到模板上的相似变换（旋转 + 等比缩放 + 平移，最小二乘）。用复数写：模板点 ≈ a × 关键点 + b。
    /// </summary>
    public static (Complex A, Complex B) SimilarityToTemplate(ReadOnlySpan<float> landmarks)
    {
        if (landmarks.Length < 10) throw new ArgumentException(L("需要五个关键点（10 个数值）。"), nameof(landmarks));
        Complex ms = 0, md = 0;
        for (int n = 0; n < 5; n++)
        {
            ms += new Complex(landmarks[2 * n], landmarks[2 * n + 1]);
            md += new Complex(s_template[2 * n], s_template[2 * n + 1]);
        }
        ms /= 5; md /= 5;
        Complex num = 0; double den = 0;
        for (int n = 0; n < 5; n++)
        {
            var s = new Complex(landmarks[2 * n], landmarks[2 * n + 1]) - ms;
            var d = new Complex(s_template[2 * n], s_template[2 * n + 1]) - md;
            num += d * Complex.Conjugate(s);
            den += s.Real * s.Real + s.Imaginary * s.Imaginary;
        }
        if (den < 1e-9) throw new ArgumentException(L("关键点重合。"), nameof(landmarks));
        var a = num / den;
        return (a, md - a * ms);
    }

    /// <summary>对齐后的 112×112 人脸（BGRA）。</summary>
    public static BgraImage AlignFace(BgraImage img, ReadOnlySpan<float> landmarks)
    {
        var (a, b) = SimilarityToTemplate(landmarks);
        var inv = 1 / a;
        var p = new byte[FaceSize * FaceSize * 4];
        for (int v = 0; v < FaceSize; v++)
            for (int u = 0; u < FaceSize; u++)
            {
                var src = (new Complex(u, v) - b) * inv;
                img.Sample((float)src.Real, (float)src.Imaginary, p, (v * FaceSize + u) * 4);
            }
        return new BgraImage(p, FaceSize, FaceSize);
    }

    /// <summary>SFace：对齐好的人脸，RGB 0–255 不归一化（OpenCV 里 blobFromImage(swapRB: true)）。</summary>
    public static float[] EmbedFace(FaceModels models, BgraImage aligned)
    {
        if (aligned.Width != FaceSize || aligned.Height != FaceSize) throw new ArgumentException(L("需要 112×112 的对齐人脸。"), nameof(aligned));
        const int P = FaceSize * FaceSize;
        var data = new float[3 * P];
        var px = aligned.Pixels;
        for (int i = 0; i < P; i++)
        {
            data[i] = px[i * 4 + 2];
            data[P + i] = px[i * 4 + 1];
            data[2 * P + i] = px[i * 4];
        }
        var s = models.FaceEmbedder;
        using var res = s.Run([NamedOnnxValue.CreateFromTensor(s.InputMetadata.Keys.First(), new DenseTensor<float>(data, [1, 3, FaceSize, FaceSize]))]);
        return Normalize(res.First().AsTensor<float>().ToArray());
    }

    /// <summary>猫狗的框放大 <see cref="PetCropGrow"/> 倍、裁成正方形、缩到 224×224。</summary>
    public static BgraImage CropPet(BgraImage img, Detection d) =>
        img.CropSquare(d.CenterX, d.CenterY, MathF.Max(d.W, d.H) * PetCropGrow, PetSize);

    private static readonly float[] s_mean = [0.485f, 0.456f, 0.406f], s_std = [0.229f, 0.224f, 0.225f];

    /// <summary>DINOv2：224×224，RGB / 255 再按 ImageNet 均值、方差归一化；取 last_hidden_state 的第一个（CLS）。</summary>
    public static float[] EmbedPet(FaceModels models, BgraImage crop)
    {
        if (crop.Width != PetSize || crop.Height != PetSize) throw new ArgumentException(L("需要 224×224 的裁剪图像。"), nameof(crop));
        const int P = PetSize * PetSize;
        var data = new float[3 * P];
        var px = crop.Pixels;
        for (int i = 0; i < P; i++)
            for (int c = 0; c < 3; c++)
                data[c * P + i] = (px[i * 4 + 2 - c] / 255f - s_mean[c]) / s_std[c];
        var s = models.PetEmbedder;
        var meta = s.InputMetadata.First();
        // onnx-community 的 fp16 导出输入输出还是 float32；万一换成 float16 输入的版本也能用
        NamedOnnxValue input = meta.Value.ElementDataType == TensorElementType.Float16
            ? NamedOnnxValue.CreateFromTensor(meta.Key, new DenseTensor<Float16>(data.Select(f => (Float16)f).ToArray(), [1, 3, PetSize, PetSize]))
            : NamedOnnxValue.CreateFromTensor(meta.Key, new DenseTensor<float>(data, [1, 3, PetSize, PetSize]));
        using var res = s.Run([input]);
        var output = res.First(r => r.Name == "last_hidden_state");
        float[] cls = output.ElementType == TensorElementType.Float16
            ? output.AsTensor<Float16>().Take(PetDimensions).Select(h => (float)h).ToArray()
            : output.AsTensor<float>().Take(PetDimensions).ToArray();
        return Normalize(cls);
    }

    public static float[] Normalize(float[] v)
    {
        double n = 0;
        foreach (var x in v) n += (double)x * x;
        n = Math.Sqrt(n);
        if (n < 1e-12) return v;
        for (int i = 0; i < v.Length; i++) v[i] = (float)(v[i] / n);
        return v;
    }

    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length) throw new ArgumentException(L("特征长度不一致。"));
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return (float)s;
    }
}
