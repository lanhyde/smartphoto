using Microsoft.ML.OnnxRuntime;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Cartoon;

/// <summary>照片里有什么，用来选提示词（docs/design/cartoon-generative.md 第 6 节）。</summary>
/// <param name="Dark">夜景或很暗的照片。</param>
/// <param name="BlackAndWhitePet">最大的那只猫狗是黑白毛。</param>
public sealed record CartoonScene(bool HasPeople, bool HasPets, bool Dark, bool BlackAndWhitePet)
{
    /// <summary>平均亮度（0..1）低于它算暗。</summary>
    public const double DarkBelow = 0.22;
    /// <summary>脸的宽度至少是短边的这么多才算有人：风景里认错的小东西，说成人就会被画成人。</summary>
    public const double MinFaceShare = 1 / 15.0;

    /// <param name="faces"><see cref="FaceDetection.DetectFaces(FaceModels, BgraImage)"/> 的结果。</param>
    public static CartoonScene From(BgraImage image, IReadOnlyList<Detection> faces, IReadOnlyList<Detection> pets)
    {
        double minFace = Math.Min(image.Width, image.Height) * MinFaceShare;
        // 猫狗的脸有时也会被认成人脸
        bool people = faces.Any(f => f.W >= minFace && !pets.Any(p => Contains(p, f.CenterX, f.CenterY)));
        var pet = pets.MaxBy(p => p.W * p.H);
        return new(people, pet is not null, Brightness(image) < DarkBelow, pet is not null && IsBlackAndWhite(image, pet));
    }

    /// <summary>
    /// 找人脸、找猫狗，再判断。只用 CPU：一张照片只找一次，不到一秒，不和后面的生成抢显存。用完就卸掉。
    /// </summary>
    /// <param name="modelDirectory">Assets/models。</param>
    /// <exception cref="FaceModelsUnavailableException">模型文件缺了、坏了、加载不了。</exception>
    public static CartoonScene Detect(string modelDirectory, BgraImage image)
    {
        var (_, models) = FaceModels.ReadManifest(modelDirectory);
        return From(image, Find(FaceModels.FaceDetectorId, FaceDetection.DetectFaces), Find(FaceModels.PetDetectorId, FaceDetection.DetectPets));

        List<Detection> Find(string id, Func<InferenceSession, BgraImage, List<Detection>> detect)
        {
            var file = models.FirstOrDefault(m => m.Id == id)?.File ?? throw new FaceModelsUnavailableException(L($"models.json 中未包含 {id}"));
            try
            {
                using var options = new SessionOptions { InterOpNumThreads = 1, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
                using var session = new InferenceSession(Path.Combine(modelDirectory, file), options);
                return detect(session, image);
            }
            catch (Exception e) when (e is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException)
            {
                throw new FaceModelsUnavailableException(L("无法加载模型：") + e.Message, e);
            }
        }
    }

    private static bool Contains(Detection box, float x, float y) =>
        x > box.X && x < box.X + box.W && y > box.Y && y < box.Y + box.H;

    private static double Brightness(BgraImage image)
    {
        var p = image.Pixels;
        int n = image.Width * image.Height;
        double sum = 0;
        for (int i = 0; i < n * 4; i += 4) sum += 0.114 * p[i] + 0.587 * p[i + 1] + 0.299 * p[i + 2];
        return sum / n / 255;
    }

    /// <summary>
    /// 看框中间的椭圆：黑的 18% 以上、白的 12% 以上、橘色和棕色合计不到 25%。在图库的 128 处猫狗上试过，认出的 66 处里 63 处对；
    /// 别的毛色猜不准，说错比不说更糟，所以只认这一种。
    /// </summary>
    private static bool IsBlackAndWhite(BgraImage image, Detection pet)
    {
        int x0 = Math.Max(0, (int)pet.X), y0 = Math.Max(0, (int)pet.Y);
        int x1 = Math.Min(image.Width, (int)(pet.X + pet.W)), y1 = Math.Min(image.Height, (int)(pet.Y + pet.H));
        double rx = (x1 - x0) * 0.36, ry = (y1 - y0) * 0.36, cx = (x0 + x1) / 2.0, cy = (y0 + y1) / 2.0;
        int total = 0, black = 0, white = 0, warm = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                double dx = (x - cx) / rx, dy = (y - cy) / ry;
                if (dx * dx + dy * dy >= 1) continue;
                total++;
                int o = (y * image.Width + x) * 4;
                double b = image.Pixels[o] / 255.0, g = image.Pixels[o + 1] / 255.0, r = image.Pixels[o + 2] / 255.0;
                double v = Math.Max(r, Math.Max(g, b)), c = v - Math.Min(r, Math.Min(g, b)), s = v > 0 ? c / v : 0;
                if (v < 0.28) black++;
                else if (v > 0.6 && s <= 0.28) white++;
                else if (s > 0.28 && IsWarm(r, g, b, v, c)) warm++;
            }
        return total > 0 && black >= 0.18 * total && white >= 0.12 * total && warm < 0.25 * total;
    }

    /// <summary>色相在 345°–50°：红、橘、黄棕。</summary>
    private static bool IsWarm(double r, double g, double b, double v, double c)
    {
        double hue = v == r ? 60 * (g - b) / c : v == g ? 120 + 60 * (b - r) / c : 240 + 60 * (r - g) / c;
        return hue is > -15 and < 50;
    }
}
