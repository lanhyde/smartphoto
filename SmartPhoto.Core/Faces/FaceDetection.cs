using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace SmartPhoto.Core.Faces;

/// <summary>存进数据库的值，不能改。</summary>
public enum FaceKind { Person = 0, Cat = 1, Dog = 2 }

/// <summary>检测框（像素坐标，在分析用的那张图上）。人脸带五个关键点：右眼、左眼（看图的人的左右：先是图左边那只）、鼻尖、两个嘴角。</summary>
public sealed record Detection(FaceKind Kind, float X, float Y, float W, float H, float Score, float[] Landmarks)
{
    public float ShortSide => MathF.Min(W, H);
    public float CenterX => X + W / 2;
    public float CenterY => Y + H / 2;

    public Detection Scaled(float s) => this with { X = X * s, Y = Y * s, W = W * s, H = H * s, Landmarks = Landmarks.Select(v => v * s).ToArray() };

    public static float Iou(Detection a, Detection b)
    {
        float x1 = MathF.Max(a.X, b.X), y1 = MathF.Max(a.Y, b.Y);
        float x2 = MathF.Min(a.X + a.W, b.X + b.W), y2 = MathF.Min(a.Y + a.H, b.Y + b.H);
        float inter = MathF.Max(0, x2 - x1) * MathF.Max(0, y2 - y1);
        float union = a.W * a.H + b.W * b.H - inter;
        return union <= 0 ? 0 : inter / union;
    }

    /// <summary>非极大值抑制：按分数从高到低，和已留下的同类框重叠超过 iou 的去掉。分数相同按原顺序（结果确定）。</summary>
    public static List<Detection> Nms(IEnumerable<Detection> dets, float iou)
    {
        var keep = new List<Detection>();
        foreach (var d in dets.Select((d, i) => (d, i)).OrderByDescending(x => x.d.Score).ThenBy(x => x.i).Select(x => x.d))
            if (keep.All(k => k.Kind != d.Kind || Iou(k, d) <= iou)) keep.Add(d);
        return keep;
    }
}

/// <summary>
/// 找人脸、找猫狗（式样书第 3、4 节；预处理和解码照 opencv_zoo 的 yunet.py / yolox.py，阈值是第 0 步实测定的）。
/// </summary>
public static class FaceDetection
{
    /// <summary>原图解码到的长边（应用项目按这个解码）。</summary>
    public const int AnalyzeLongSide = 1280;

    public const float FaceScoreThreshold = 0.6f;
    public const float FaceNmsIou = 0.3f;
    public const float PetScoreThreshold = 0.3f;
    public const float PetNmsIou = 0.45f;
    public const int CocoCat = 15, CocoDog = 16;
    public const int YoloxSize = 640;

    private static readonly int[] s_strides = [8, 16, 32];

    // ---------- YuNet ----------

    /// <summary>YuNet 的输入：BGR 0–255，宽高补到 32 的倍数（补的地方是 0）。</summary>
    public static (float[] Data, int PaddedWidth, int PaddedHeight) YunetInputOf(BgraImage img)
    {
        int pw = (img.Width + 31) / 32 * 32, ph = (img.Height + 31) / 32 * 32, plane = pw * ph;
        var data = new float[3 * plane];
        var px = img.Pixels;
        for (int y = 0; y < img.Height; y++)
        {
            int src = y * img.Width * 4, dst = y * pw;
            for (int x = 0; x < img.Width; x++, src += 4, dst++)
            {
                data[dst] = px[src];
                data[plane + dst] = px[src + 1];
                data[2 * plane + dst] = px[src + 2];
            }
        }
        return (data, pw, ph);
    }

    /// <summary>
    /// 解码 YuNet 的输出（每个步长 8 / 16 / 32 各有 cls、obj、bbox、kps）：分数 = √(cls × obj)，
    /// 框中心 = (格子 + 偏移) × 步长，宽高 = e^值 × 步长，关键点 = (偏移 + 格子) × 步长。没做 NMS。
    /// </summary>
    public static List<Detection> DecodeYunet(IReadOnlyDictionary<string, float[]> outputs, int paddedWidth, int paddedHeight, float scoreThreshold = FaceScoreThreshold)
    {
        var dets = new List<Detection>();
        foreach (int st in s_strides)
        {
            int cols = paddedWidth / st, rows = paddedHeight / st;
            var cls = outputs[$"cls_{st}"]; var obj = outputs[$"obj_{st}"];
            var box = outputs[$"bbox_{st}"]; var kps = outputs[$"kps_{st}"];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    int i = r * cols + c;
                    float score = MathF.Sqrt(Math.Clamp(cls[i], 0, 1) * Math.Clamp(obj[i], 0, 1));
                    if (score < scoreThreshold) continue;
                    float cx = (c + box[i * 4]) * st, cy = (r + box[i * 4 + 1]) * st;
                    float w = MathF.Exp(box[i * 4 + 2]) * st, h = MathF.Exp(box[i * 4 + 3]) * st;
                    var lm = new float[10];
                    for (int n = 0; n < 5; n++)
                    {
                        lm[2 * n] = (kps[i * 10 + 2 * n] + c) * st;
                        lm[2 * n + 1] = (kps[i * 10 + 2 * n + 1] + r) * st;
                    }
                    dets.Add(new Detection(FaceKind.Person, cx - w / 2, cy - h / 2, w, h, score, lm));
                }
        }
        return dets;
    }

    /// <summary>
    /// 找人脸：原尺寸和缩小一半各跑一遍（YuNet 只认大约 10–300 像素的脸，缩小那遍补自拍、特写的大脸；
    /// 第 0 步 400 张里多找到 68 张），合并以后 NMS。框和关键点是 <paramref name="img"/> 上的像素坐标。
    /// </summary>
    public static List<Detection> DetectFaces(FaceModels models, BgraImage img) => DetectFaces(models.FaceDetector, img);

    internal static List<Detection> DetectFaces(InferenceSession yunet, BgraImage img)
    {
        var all = RunYunet(yunet, img);
        if (img.Width >= 64 && img.Height >= 64)
            all.AddRange(RunYunet(yunet, img.Half()).Select(d => d.Scaled(2)));
        return Detection.Nms(all, FaceNmsIou);
    }

    private static List<Detection> RunYunet(InferenceSession s, BgraImage img)
    {
        var (data, pw, ph) = YunetInputOf(img);
        var input = NamedOnnxValue.CreateFromTensor(s.InputMetadata.Keys.First(), new DenseTensor<float>(data, [1, 3, ph, pw]));
        using var res = s.Run([input]);
        var outs = res.ToDictionary(r => r.Name, r => r.AsTensor<float>().ToArray());
        return Detection.Nms(DecodeYunet(outs, pw, ph), FaceNmsIou);
    }

    // ---------- YOLOX ----------

    /// <summary>YOLOX 的输入：等比缩放进 640×640 的左上角（双线性），其余填灰 114；BGR 0–255。返回缩放比例。</summary>
    public static (float[] Data, float Ratio) YoloxInputOf(BgraImage img)
    {
        const int S = YoloxSize, plane = S * S;
        float r = MathF.Min(S / (float)img.Width, S / (float)img.Height);
        int rw = Math.Min(S, (int)(img.Width * r)), rh = Math.Min(S, (int)(img.Height * r));
        var data = new float[3 * plane];
        Array.Fill(data, 114f);
        Span<byte> tmp = stackalloc byte[4];
        for (int y = 0; y < rh; y++)
            for (int x = 0; x < rw; x++)
            {
                img.Sample((x + 0.5f) / r - 0.5f, (y + 0.5f) / r - 0.5f, tmp, 0);
                int q = y * S + x;
                data[q] = tmp[0]; data[plane + q] = tmp[1]; data[2 * plane + q] = tmp[2];
            }
        return (data, r);
    }

    /// <summary>
    /// 解码 YOLOX 的输出（8400 × 85：每个格子 cx、cy、w、h、物体分数、80 类分数，按步长 8 / 16 / 32、行优先排）。
    /// 只要猫、狗；分数 = 物体分数 × 类分数；坐标除以缩放比例换回原图。没做 NMS。
    /// </summary>
    public static List<Detection> DecodeYolox(ReadOnlySpan<float> o, float ratio, float scoreThreshold = PetScoreThreshold)
    {
        var dets = new List<Detection>();
        int idx = 0;
        foreach (int st in s_strides)
        {
            int n = YoloxSize / st;
            for (int gy = 0; gy < n; gy++)
                for (int gx = 0; gx < n; gx++, idx++)
                {
                    int b = idx * 85;
                    float obj = o[b + 4];
                    foreach (var (cls, kind) in new[] { (CocoCat, FaceKind.Cat), (CocoDog, FaceKind.Dog) })
                    {
                        float score = obj * o[b + 5 + cls];
                        if (score < scoreThreshold) continue;
                        float cx = (o[b] + gx) * st, cy = (o[b + 1] + gy) * st;
                        float w = MathF.Exp(o[b + 2]) * st, h = MathF.Exp(o[b + 3]) * st;
                        dets.Add(new Detection(kind, (cx - w / 2) / ratio, (cy - h / 2) / ratio, w / ratio, h / ratio, score, []));
                    }
                }
        }
        return dets;
    }

    /// <summary>找猫狗。框是 <paramref name="img"/> 上的像素坐标（裁到图内）。</summary>
    public static List<Detection> DetectPets(FaceModels models, BgraImage img) => DetectPets(models.PetDetector, img);

    internal static List<Detection> DetectPets(InferenceSession s, BgraImage img)
    {
        var (data, ratio) = YoloxInputOf(img);
        var input = NamedOnnxValue.CreateFromTensor(s.InputMetadata.Keys.First(), new DenseTensor<float>(data, [1, 3, YoloxSize, YoloxSize]));
        using var res = s.Run([input]);
        var raw = res.First().AsTensor<float>().ToArray();
        return Detection.Nms(DecodeYolox(raw, ratio), PetNmsIou).Select(d => ClipToImage(d, img.Width, img.Height)).Where(d => d.W >= 1 && d.H >= 1).ToList();
    }

    internal static Detection ClipToImage(Detection d, int width, int height)
    {
        float x1 = Math.Clamp(d.X, 0, width), y1 = Math.Clamp(d.Y, 0, height);
        float x2 = Math.Clamp(d.X + d.W, 0, width), y2 = Math.Clamp(d.Y + d.H, 0, height);
        return d with { X = x1, Y = y1, W = x2 - x1, H = y2 - y1 };
    }
}
