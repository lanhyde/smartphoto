using System.Numerics;
using SmartPhoto.Core.Faces;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>
/// 人物与宠物识别的预处理、解码、对齐、过滤条件（docs/design/people-pets.md 第 3、4 节、第 13 节第 0 步）。
/// 不用模型：模型的输出用手造的数组代替。
/// </summary>
public sealed class FaceRecognitionTests
{
    private static BgraImage Solid(int w, int h, byte b, byte g, byte r)
    {
        var p = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) { p[i * 4] = b; p[i * 4 + 1] = g; p[i * 4 + 2] = r; p[i * 4 + 3] = 255; }
        return new BgraImage(p, w, h);
    }

    private static BgraImage Checker(int w, int h, int cell)
    {
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte v = ((x / cell + y / cell) & 1) == 0 ? (byte)30 : (byte)220;
                int o = (y * w + x) * 4;
                p[o] = p[o + 1] = p[o + 2] = v; p[o + 3] = 255;
            }
        return new BgraImage(p, w, h);
    }

    // ---------- YuNet ----------

    [Fact]
    public void YunetInput_PadsTo32_AndKeepsBgrPlanes()
    {
        var img = Solid(40, 33, b: 10, g: 20, r: 30);
        var (data, pw, ph) = FaceDetection.YunetInputOf(img);
        Assert.Equal((64, 64), (pw, ph));
        int plane = 64 * 64;
        Assert.Equal(3 * plane, data.Length);
        Assert.Equal(10, data[0]);
        Assert.Equal(20, data[plane]);
        Assert.Equal(30, data[2 * plane]);
        Assert.Equal(30, data[2 * plane + 32 * 64 + 39]);   // 图内最右下
        Assert.Equal(0, data[40]);                          // 补的地方
        Assert.Equal(0, data[33 * 64]);
    }

    private static Dictionary<string, float[]> EmptyYunet(int pw, int ph)
    {
        var d = new Dictionary<string, float[]>();
        foreach (int st in new[] { 8, 16, 32 })
        {
            int n = (pw / st) * (ph / st);
            d[$"cls_{st}"] = new float[n]; d[$"obj_{st}"] = new float[n];
            d[$"bbox_{st}"] = new float[n * 4]; d[$"kps_{st}"] = new float[n * 10];
        }
        return d;
    }

    [Fact]
    public void DecodeYunet_ComputesBoxLandmarksAndScore()
    {
        var o = EmptyYunet(64, 64);
        // 步长 8 的第 2 行第 3 列：中心 (3.5, 2.5) × 8，宽高 e^ln2 × 8 = 16
        int i = 2 * 8 + 3;
        o["cls_8"][i] = 0.81f; o["obj_8"][i] = 1f;
        o["bbox_8"][i * 4] = 0.5f; o["bbox_8"][i * 4 + 1] = 0.5f;
        o["bbox_8"][i * 4 + 2] = MathF.Log(2); o["bbox_8"][i * 4 + 3] = MathF.Log(2);
        for (int n = 0; n < 5; n++) { o["kps_8"][i * 10 + 2 * n] = n * 0.1f; o["kps_8"][i * 10 + 2 * n + 1] = -n * 0.1f; }
        // 分数不够的格子：√(0.3 × 1) ≈ 0.55 < 0.6
        o["cls_16"][0] = 0.3f; o["obj_16"][0] = 1f;

        var d = Assert.Single(FaceDetection.DecodeYunet(o, 64, 64));
        Assert.Equal(FaceKind.Person, d.Kind);
        Assert.Equal(0.9f, d.Score, 4);
        Assert.Equal(28 - 8, d.X, 3);
        Assert.Equal(20 - 8, d.Y, 3);
        Assert.Equal(16, d.W, 3);
        Assert.Equal(16, d.H, 3);
        Assert.Equal((3 + 0.4f) * 8, d.Landmarks[8], 3);
        Assert.Equal((2 - 0.4f) * 8, d.Landmarks[9], 3);
    }

    // ---------- YOLOX ----------

    [Fact]
    public void YoloxInput_LetterboxesWithGray114()
    {
        var img = Solid(1280, 640, b: 0, g: 100, r: 200);
        var (data, ratio) = FaceDetection.YoloxInputOf(img);
        Assert.Equal(0.5f, ratio);
        const int S = 640, plane = S * S;
        Assert.Equal(0, data[10 * S + 10]);           // 图内：B
        Assert.Equal(100, data[plane + 10 * S + 10]); // G
        Assert.Equal(200, data[2 * plane + 10 * S + 10]);
        Assert.Equal(114, data[400 * S + 10]);        // 下面一半是填的灰
    }

    [Fact]
    public void DecodeYolox_OnlyCatsAndDogs_ScaledBackByRatio()
    {
        var o = new float[8400 * 85];
        void Set(int idx, float cx, float cy, float lw, float lh, float obj, int cls, float clsScore)
        {
            int b = idx * 85;
            o[b] = cx; o[b + 1] = cy; o[b + 2] = lw; o[b + 3] = lh; o[b + 4] = obj; o[b + 5 + cls] = clsScore;
        }
        // 步长 8 的 (gx 10, gy 5)：中心 ((0.5 + 10) × 8, (0.5 + 5) × 8) = (84, 44)，宽高 e^ln4 × 8 = 32
        Set(5 * 80 + 10, 0.5f, 0.5f, MathF.Log(4), MathF.Log(4), 0.9f, FaceDetection.CocoCat, 0.9f);
        // 步长 16 的第一个格子：狗，分数 0.2 不够
        Set(6400, 0, 0, 0, 0, 0.5f, FaceDetection.CocoDog, 0.4f);
        // 人（COCO 0）：不要
        Set(6401, 0, 0, 0, 0, 1f, 0, 1f);

        var d = Assert.Single(FaceDetection.DecodeYolox(o, ratio: 0.5f));
        Assert.Equal(FaceKind.Cat, d.Kind);
        Assert.Equal(0.81f, d.Score, 4);
        Assert.Equal((84 - 16) / 0.5f, d.X, 2);
        Assert.Equal((44 - 16) / 0.5f, d.Y, 2);
        Assert.Equal(64, d.W, 2);
    }

    // ---------- NMS ----------

    [Fact]
    public void Nms_RemovesOverlapOfSameKindOnly()
    {
        var a = new Detection(FaceKind.Cat, 0, 0, 100, 100, 0.9f, []);
        var b = new Detection(FaceKind.Cat, 10, 10, 100, 100, 0.8f, []);   // 和 a 重叠 0.68
        var c = new Detection(FaceKind.Dog, 10, 10, 100, 100, 0.7f, []);   // 不同类，留下
        var d = new Detection(FaceKind.Cat, 300, 300, 50, 50, 0.95f, []);  // 不重叠
        var keep = Detection.Nms([b, c, a, d], 0.45f);
        Assert.Equal([d, a, c], keep);
    }

    [Fact]
    public void Nms_TiesKeepInputOrder()
    {
        var a = new Detection(FaceKind.Person, 0, 0, 10, 10, 0.9f, []);
        var b = new Detection(FaceKind.Person, 1, 1, 10, 10, 0.9f, []);
        Assert.Equal([a], Detection.Nms([a, b], 0.3f));
        Assert.Equal([b], Detection.Nms([b, a], 0.3f));
    }

    // ---------- 对齐 ----------

    private static readonly float[] s_template = [38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f, 41.5493f, 92.3655f, 70.7299f, 92.2041f];

    /// <summary>把模板点转 θ、放大 k 倍、平移 t：照片里的关键点。</summary>
    private static float[] Transformed(double theta, double k, Complex t)
    {
        var r = Complex.FromPolarCoordinates(k, theta);
        var lm = new float[10];
        for (int n = 0; n < 5; n++)
        {
            var p = r * new Complex(s_template[2 * n], s_template[2 * n + 1]) + t;
            lm[2 * n] = (float)p.Real; lm[2 * n + 1] = (float)p.Imaginary;
        }
        return lm;
    }

    [Fact]
    public void Similarity_RecoversRotationScaleAndShift()
    {
        var lm = Transformed(0.3, 2.5, new Complex(400, 250));
        var (a, b) = FaceEmbedding.SimilarityToTemplate(lm);
        for (int n = 0; n < 5; n++)
        {
            var mapped = a * new Complex(lm[2 * n], lm[2 * n + 1]) + b;
            Assert.Equal(s_template[2 * n], mapped.Real, 1e-3);
            Assert.Equal(s_template[2 * n + 1], mapped.Imaginary, 1e-3);
        }
        Assert.Equal(1 / 2.5, a.Magnitude, 6);
    }

    [Fact]
    public void AlignFace_SamplesThroughInverseTransform()
    {
        // 左半边红、右半边蓝的图；脸不转、放大 2 倍、平移 (100, 50)：对齐后中线还在 x = (200 - 100) / 2 = 50 附近
        int w = 400, h = 300;
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                if (x < 200) p[o + 2] = 255; else p[o] = 255;
                p[o + 3] = 255;
            }
        var aligned = FaceEmbedding.AlignFace(new BgraImage(p, w, h), Transformed(0, 2, new Complex(100, 50)));
        Assert.Equal(112, aligned.Width);
        int Px(int x, int y, int c) => aligned.Pixels[(y * 112 + x) * 4 + c];
        Assert.Equal(255, Px(40, 56, 2));   // 红
        Assert.Equal(0, Px(40, 56, 0));
        Assert.Equal(255, Px(60, 56, 0));   // 蓝
        Assert.Equal(0, Px(60, 56, 2));
    }

    [Fact]
    public void Similarity_RejectsCoincidentPoints()
    {
        Assert.Throws<ArgumentException>(() => FaceEmbedding.SimilarityToTemplate(new float[10]));
    }

    // ---------- 能不能分组 ----------

    private static Detection Face(float side, float score, double rollDeg = 0, float nose = 0.5f)
    {
        // 两眼距离 = 脸宽的 0.4，按 roll 转；鼻尖在两眼连线上按 nose 比例
        float ex = side * 0.4f;
        float dx = ex * MathF.Cos((float)(rollDeg * Math.PI / 180)), dy = ex * MathF.Sin((float)(rollDeg * Math.PI / 180));
        float x0 = 100, y0 = 100;
        float[] lm = [x0, y0, x0 + dx, y0 + dy, x0 + nose * dx, y0 + side * 0.25f, x0, y0 + side * 0.5f, x0 + dx, y0 + side * 0.5f];
        return new Detection(FaceKind.Person, 80, 70, side, side, score, lm);
    }

    [Fact]
    public void AssessFace_ThresholdsFromStep0()
    {
        var sharp = Checker(112, 112, 4);
        var flat = Solid(112, 112, 128, 128, 128);
        Assert.True(FaceRecognizer.AssessFace(Face(32, 0.8f), sharp).Groupable);
        Assert.False(FaceRecognizer.AssessFace(Face(31, 0.95f), sharp).Groupable);                 // 太小
        Assert.False(FaceRecognizer.AssessFace(Face(100, 0.79f), sharp).Groupable);                // 分数低
        Assert.False(FaceRecognizer.AssessFace(Face(100, 0.95f, rollDeg: 50), sharp).Groupable);   // 歪
        Assert.True(FaceRecognizer.AssessFace(Face(100, 0.95f, rollDeg: 40), sharp).Groupable);
        Assert.False(FaceRecognizer.AssessFace(Face(100, 0.95f, nose: 0.05f), sharp).Groupable);   // 侧脸
        Assert.False(FaceRecognizer.AssessFace(Face(100, 0.95f, nose: 0.95f), sharp).Groupable);
        Assert.True(FaceRecognizer.AssessFace(Face(100, 0.95f, nose: 0.2f), sharp).Groupable);
        var blurry = FaceRecognizer.AssessFace(Face(100, 0.95f), flat);                             // 糊
        Assert.False(blurry.Groupable);
        Assert.Equal(0, blurry.Sharpness);
    }

    [Fact]
    public void AssessPet_NeedsSizeAndScore()
    {
        Assert.True(FaceRecognizer.AssessPet(new Detection(FaceKind.Cat, 0, 0, 80, 200, 0.5f, [])).Groupable);
        Assert.False(FaceRecognizer.AssessPet(new Detection(FaceKind.Cat, 0, 0, 79, 200, 0.9f, [])).Groupable);
        Assert.False(FaceRecognizer.AssessPet(new Detection(FaceKind.Dog, 0, 0, 200, 200, 0.49f, [])).Groupable);
    }

    // ---------- 图 ----------

    [Fact]
    public void Half_AveragesTwoByTwo()
    {
        var p = new byte[4 * 2 * 4];
        byte[] vals = [0, 100, 200, 40, 20, 60, 0, 0];   // 4×2 的灰度
        for (int i = 0; i < 8; i++) { p[i * 4] = p[i * 4 + 1] = p[i * 4 + 2] = vals[i]; p[i * 4 + 3] = 255; }
        var half = new BgraImage(p, 4, 2).Half();
        Assert.Equal((2, 1), (half.Width, half.Height));
        Assert.Equal((0 + 100 + 20 + 60 + 2) / 4, half.Pixels[0]);
        Assert.Equal((200 + 40 + 0 + 0 + 2) / 4, half.Pixels[4]);
    }

    [Fact]
    public void CropSquare_OutsideIsBlack()
    {
        var img = Solid(100, 100, 50, 50, 50);
        var crop = img.CropSquare(0, 50, 100, 10);   // 左半边在图外
        Assert.Equal(0, crop.Pixels[(5 * 10 + 0) * 4]);
        Assert.Equal(50, crop.Pixels[(5 * 10 + 9) * 4]);
    }

    [Fact]
    public void Cosine_OfNormalizedVectors()
    {
        var a = FaceEmbedding.Normalize([3, 4]);
        var b = FaceEmbedding.Normalize([4, 3]);
        Assert.Equal(1, FaceEmbedding.Cosine(a, a), 5);
        Assert.Equal(24f / 25, FaceEmbedding.Cosine(a, b), 5);
    }

    // ---------- 模型清单 ----------

    private static void WriteManifest(TempDir dir, long size, string sha = "00")
    {
        dir.Write("models.json", System.Text.Encoding.UTF8.GetBytes(
            $$"""{ "version": 3, "models": [ { "id": "face-detector", "file": "a.onnx", "sha256": "{{sha}}", "size": {{size}} } ] }"""));
    }

    [Fact]
    public void Manifest_MissingOrPointerFile_IsUnavailable()
    {
        using var dir = new TempDir();
        Assert.Throws<FaceModelsUnavailableException>(() => FaceModels.ReadManifest(dir.Path));   // 没有 models.json
        WriteManifest(dir, 1000);
        Assert.Throws<FaceModelsUnavailableException>(() => FaceModels.ReadManifest(dir.Path));   // 缺文件
        dir.Write("a.onnx", new byte[131]);                                                         // LFS 指针那么大
        Assert.Throws<FaceModelsUnavailableException>(() => FaceModels.ReadManifest(dir.Path));
        dir.Write("a.onnx", new byte[1000]);
        var (version, models) = FaceModels.ReadManifest(dir.Path);
        Assert.Equal(3, version);
        Assert.Equal("a.onnx", Assert.Single(models).File);
        Assert.Throws<FaceModelsUnavailableException>(() => FaceModels.ReadManifest(dir.Path, verifyHashes: true));
    }
}
