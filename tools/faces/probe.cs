#:package Microsoft.ML.OnnxRuntime.DirectML@1.24.4
#:package Microsoft.Data.Sqlite@11.0.0
#:property TargetFramework=net10.0-windows10.0.19041.0
#:property RuntimeIdentifier=win-x64
#:property JsonSerializerIsReflectionEnabledByDefault=true
// 人物与宠物 第 0 步（docs/design/people-pets.md 第 12 节）：在自己的图库上抽样实测。
// 不改图库：读 library.db 的一份拷贝，原图只读；结果（脸 / 猫狗的裁剪图、report.html、results.json）写进输出文件夹。
//
//   dotnet run --file tools/faces/probe.cs -- <library.db 拷贝> <模型文件夹> <输出文件夹> [张数=400] [cpu|dml] [种子=1]
//
// 每张照片：WIC 解码到长边 1280（规则和应用的 WicDecoding 一样：转正、sRGB、Fant）→
//   YuNet 在 1280 和 640 两个尺寸上找脸（YuNet 只认大约 10–300 像素的脸，640 那遍补自拍、特写的大脸）→
//   SFace（fp32 和 int8 各算一次，比较差多少）→ YOLOX-S 找猫狗（fp32 和 int8）→ DINOv2-S 算宠物特征（fp32 和 fp16）。
// 然后平均连接聚类，report.html 按组列出裁剪图，用来看阈值合不合适。
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

var dbPath = args[0];
var modelDir = args[1];
var outDir = args[2];
int sampleCount = args.Length > 3 ? int.Parse(args[3]) : 400;
bool useDml = args.Length <= 4 || args[4].StartsWith("dml");
bool petsOnly = args.Length > 4 && args[4].EndsWith("-pets");   // 只找猫狗（整个图库扫一遍看宠物分组）
int seed = args.Length > 5 ? int.Parse(args[5]) : 1;
Directory.CreateDirectory(Path.Combine(outDir, "crops"));

// ---------- 模型 ----------
InferenceSession Open(string file)
{
    // CPU 上 DINOv2 fp16 用 ORT_ENABLE_ALL 加载失败（1.24.4 的 SimplifiedLayerNormFusion 出错），降到 EXTENDED
    var o = new SessionOptions { GraphOptimizationLevel = !useDml && file.Contains("fp16") ? GraphOptimizationLevel.ORT_ENABLE_EXTENDED : GraphOptimizationLevel.ORT_ENABLE_ALL };
    if (useDml)
    {
        o.EnableMemoryPattern = false;
        o.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
        o.AppendExecutionProvider_DML(0);
    }
    var s = new InferenceSession(Path.Combine(modelDir, file), o);
    Console.WriteLine($"{file}");
    foreach (var (k, v) in s.InputMetadata) Console.WriteLine($"   in  {k} {v.ElementDataType} [{string.Join(",", v.Dimensions)}]");
    foreach (var (k, v) in s.OutputMetadata) Console.WriteLine($"   out {k} {v.ElementDataType} [{string.Join(",", v.Dimensions)}]");
    return s;
}
var sw0 = Stopwatch.StartNew();
var yunet = Open("face_detection_yunet_2026may.onnx");
var sface = Open("face_recognition_sface_2021dec.onnx");
var sface8 = Open("face_recognition_sface_2021dec_int8.onnx");
var yolox = Open("object_detection_yolox_2022nov.onnx");
var yolox8 = Open("object_detection_yolox_2022nov_int8.onnx");
var dino = Open("dinov2_small.onnx");
var dino16 = Open("dinov2_small_fp16.onnx");
Console.WriteLine($"加载模型 {sw0.ElapsedMilliseconds} ms（{(useDml ? "DirectML" : "CPU")}）");

// ---------- 抽样 ----------
var all = new List<(long Id, string Path, string Format)>();
using (var con = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
{
    con.Open();
    var cmd = con.CreateCommand();
    cmd.CommandText = """
        SELECT p.id, f.path, p.rel_path, p.format FROM photos p JOIN folders f ON f.id = p.folder_id
        WHERE p.is_deleted = 0 AND p.trashed_at IS NULL AND p.media_type = 0 AND p.online_only = 0
          AND p.format IN ('jpg','png','heic') ORDER BY p.id
        """;
    using var r = cmd.ExecuteReader();
    while (r.Read()) all.Add((r.GetInt64(0), Path.Combine(r.GetString(1), r.GetString(2)), r.GetString(3)));
}
var rng = new Random(seed);
var sample = all.OrderBy(_ => rng.Next()).Take(sampleCount).ToList();
Console.WriteLine($"图库 {all.Count} 张，抽 {sample.Count} 张（种子 {seed}）");

// ---------- 逐张 ----------
var faces = new List<Face>();
var pets = new List<Pet>();
var t = new Dictionary<string, List<double>>();
void Time(string k, double ms) { if (!t.TryGetValue(k, out var l)) t[k] = l = new(); l.Add(ms); }
int failed = 0, done = 0, p8Only = 0;
var swAll = Stopwatch.StartNew();
foreach (var (id, path, format) in sample)
{
    var sw = Stopwatch.StartNew();
    Img img;
    try { img = await Decode(path, 1280); }
    catch (Exception e) { failed++; Console.WriteLine($"  读不了 {path}: {e.Message}"); continue; }
    bool warm = done > 0;   // 第一张含初始化，不计时
    if (warm) Time("解码", sw.Elapsed.TotalMilliseconds);

    // 人脸：1280 和 640 两遍，合并以后 NMS
    if (!petsOnly) {
    sw.Restart();
    var dets = RunYunet(yunet, img, 1.0);
    if (warm) Time("YuNet 1280", sw.Elapsed.TotalMilliseconds);
    var half = img.Downscale2();
    sw.Restart();
    var dets2 = RunYunet(yunet, half, 2.0);
    if (warm) Time("YuNet 640", sw.Elapsed.TotalMilliseconds);
    foreach (var d in dets2) d.FromHalf = true;
    var merged = Nms(dets.Concat(dets2).ToList(), 0.3f);

    foreach (var d in merged.Take(30))
    {
        var f = new Face { PhotoId = id, Path = path, Det = d, ImgW = img.W, ImgH = img.H, Index = faces.Count };
        double dx = d.Lm[2] - d.Lm[0], dy = d.Lm[3] - d.Lm[1];
        f.Roll = Math.Abs(Math.Atan2(dy, dx) * 180 / Math.PI);
        // 正面程度：鼻尖在两眼之间的位置（0.5 是正脸，靠近 0 / 1 是侧脸）
        f.NosePos = Math.Abs(dx) < 1e-3 ? 0 : (d.Lm[4] - d.Lm[0]) / dx;
        var aligned = Align(img, d.Lm);
        f.Sharp = LaplacianVar(aligned, 112, 112);
        f.ShortSide = Math.Min(d.W, d.H);
        f.Groupable = f.ShortSide >= 32 && d.Score >= 0.8 && f.Roll <= 45 && f.Sharp >= 10 && f.NosePos is > 0.10 and < 0.90;   // 第 0 步放宽过的条件
        sw.Restart();
        f.Emb = Normalize(RunSface(sface, aligned));
        if (warm) Time("SFace fp32", sw.Elapsed.TotalMilliseconds);
        sw.Restart();
        f.Emb8 = Normalize(RunSface(sface8, aligned));
        if (warm) Time("SFace int8", sw.Elapsed.TotalMilliseconds);
        SaveJpeg(aligned, 112, 112, Path.Combine(outDir, "crops", $"f{f.Index}.jpg"));
        faces.Add(f);
    }
    }

    // 猫狗
    sw.Restart();
    var animals = RunYolox(yolox, img);
    if (warm) Time("YOLOX fp32", sw.Elapsed.TotalMilliseconds);
    var animals8 = petsOnly ? animals : RunYolox(yolox8, img);
    foreach (var a in animals)
    {
        var p = new Pet { PhotoId = id, Path = path, Det = a, Index = pets.Count };
        p.Int8Found = animals8.Any(b => b.Cls == a.Cls && Iou(a, b) > 0.5);
        p.Groupable = Math.Min(a.W, a.H) >= 80 && a.Score >= 0.5;
        var crop = CropSquare(img, a, 1.1, 224);
        sw.Restart();
        p.Emb = Normalize(RunDino(dino, crop));
        if (warm) Time("DINOv2 fp32", sw.Elapsed.TotalMilliseconds);
        sw.Restart();
        p.Emb16 = petsOnly ? p.Emb : Normalize(RunDino(dino16, crop));
        if (warm && !petsOnly) Time("DINOv2 fp16", sw.Elapsed.TotalMilliseconds);
        SaveJpeg(crop, 224, 224, Path.Combine(outDir, "crops", $"p{p.Index}.jpg"));
        pets.Add(p);
    }
    p8Only += animals8.Count(b => !animals.Any(a => a.Cls == b.Cls && Iou(a, b) > 0.5));

    done++;
    if (done % 25 == 0) Console.WriteLine($"  {done}/{sample.Count}  脸 {faces.Count}  猫狗 {pets.Count}  {swAll.Elapsed.TotalSeconds:F0} 秒");
}
Console.WriteLine($"做完 {done} 张，读不了 {failed} 张，用时 {swAll.Elapsed.TotalSeconds:F0} 秒（{swAll.Elapsed.TotalMilliseconds / Math.Max(1, done):F0} ms/张）");

// ---------- 统计 ----------
var sb = new StringBuilder();
void Line(string s) { Console.WriteLine(s); sb.AppendLine(System.Net.WebUtility.HtmlEncode(s)); }
Line($"执行：{(useDml ? "DirectML" : "CPU")}；{done} 张，{swAll.Elapsed.TotalMilliseconds / Math.Max(1, done):F0} ms/张（含 fp32 / int8 两套都跑）");
foreach (var (k, l) in t) Line($"  {k,-12} 平均 {l.Average(),7:F1} ms  中位 {Median(l),7:F1}  最大 {l.Max(),7:F1}  （{l.Count} 次）");
var g = faces.Where(f => f.Groupable).ToList();
int photosWithFace = faces.Select(f => f.PhotoId).Distinct().Count();
Line($"脸 {faces.Count}（{photosWithFace} 张照片里有），能分组 {g.Count}；只在 640 那遍找到的 {faces.Count(f => f.Det.FromHalf)}（其中能分组 {g.Count(f => f.Det.FromHalf)}）");
Line($"  不能分组的原因：太小 {faces.Count(f => f.ShortSide < 32)}，分数低 {faces.Count(f => f.Det.Score < 0.8)}，歪 {faces.Count(f => f.Roll > 45)}，糊 {faces.Count(f => f.Sharp < 10)}，侧脸 {faces.Count(f => f.NosePos is <= 0.10 or >= 0.90)}");
if (faces.Count > 0)
{
    var c = faces.Select(f => Dot(f.Emb, f.Emb8)).ToList();
    Line($"  SFace int8 和 fp32 同一张脸的相似度：平均 {c.Average():F3}，最低 {c.Min():F3}");
}
Line($"猫 {pets.Count(p => p.Det.Cls == 15)}，狗 {pets.Count(p => p.Det.Cls == 16)}，能分组 {pets.Count(p => p.Groupable)}；int8 漏掉 {pets.Count(p => !p.Int8Found)}，int8 多出 {p8Only}");
if (pets.Count > 0)
{
    var c = pets.Select(p => Dot(p.Emb, p.Emb16)).ToList();
    Line($"  DINOv2 fp16 和 fp32 同一个框的相似度：平均 {c.Average():F4}，最低 {c.Min():F4}");
}

// ---------- 聚类和报告 ----------
var html = new StringBuilder();
html.Append("""
    <!DOCTYPE html><meta charset="utf-8"><title>人物与宠物 第 0 步</title>
    <style>body{font:14px system-ui,'Microsoft YaHei';margin:20px;background:#fafafa}pre{background:#fff;padding:10px;border:1px solid #ddd}
    .g{margin:8px 0;padding:6px;background:#fff;border:1px solid #ddd}.g b{display:block;margin-bottom:4px}
    img{width:72px;height:72px;margin:1px;object-fit:cover}img.p{width:96px;height:96px}h2{margin-top:30px}</style>
    """);
html.Append("<h1>人物与宠物 · 第 0 步抽样</h1><pre>").Append(sb).Append("</pre>");

void Clusters(string title, List<int> idx, Func<int, float[]> emb, double thr, int minSize, Func<int, string> imgTag)
{
    var labels = AverageLinkage(idx.Select(emb).ToList(), 1 - thr);
    var groups = labels.Select((l, i) => (l, i)).GroupBy(x => x.l).Select(gr => gr.Select(x => idx[x.i]).ToList())
        .OrderByDescending(gr => gr.Count).ToList();
    var big = groups.Where(gr => gr.Count >= minSize).ToList();
    var line = $"{title}：阈值 {thr:F2}，{big.Count} 组 ≥ {minSize}（含 {big.Sum(gr => gr.Count)} 个），≥2 的组 {groups.Count(gr => gr.Count >= 2)}，单个 {groups.Count(gr => gr.Count == 1)}";
    Console.WriteLine(line);
    html.Append($"<h2>{System.Net.WebUtility.HtmlEncode(line)}</h2>");
    foreach (var gr in groups.Where(gr => gr.Count >= 2))
        html.Append($"<div class=g><b>{gr.Count}</b>").Append(string.Concat(gr.Select(imgTag))).Append("</div>");
}
string FaceTag(int i) => $"<img src=\"crops/f{i}.jpg\" title=\"{System.Net.WebUtility.HtmlEncode(faces[i].Path)} 分数 {faces[i].Det.Score:F2} 边 {faces[i].ShortSide:F0} 清晰 {faces[i].Sharp:F0}\">";
string PetTag(int i) => $"<img class=p src=\"crops/p{i}.jpg\" title=\"{System.Net.WebUtility.HtmlEncode(pets[i].Path)} {(pets[i].Det.Cls == 15 ? "猫" : "狗")} {pets[i].Det.Score:F2}\">";

var gi = g.Select(f => f.Index).ToList();
foreach (var thr in new[] { 0.36, 0.42 }) Clusters("人脸 fp32", gi, i => faces[i].Emb, thr, 3, FaceTag);
Clusters("人脸 int8", gi, i => faces[i].Emb8, 0.36, 3, FaceTag);
foreach (var cls in new[] { 15, 16 })
{
    var pi = pets.Where(p => p.Groupable && p.Det.Cls == cls).Select(p => p.Index).ToList();
    foreach (var thr in new[] { 0.6, 0.7, 0.8 }) Clusters(cls == 15 ? "猫" : "狗", pi, i => pets[i].Emb, thr, 2, PetTag);
}
html.Append("<h2>不能分组的脸（前 200 个）</h2><div class=g>").Append(string.Concat(faces.Where(f => !f.Groupable).Take(200).Select(f => FaceTag(f.Index)))).Append("</div>");
html.Append("<h2>不能分组的猫狗</h2><div class=g>").Append(string.Concat(pets.Where(p => !p.Groupable).Select(p => PetTag(p.Index)))).Append("</div>");
File.WriteAllText(Path.Combine(outDir, "report.html"), html.ToString());
File.WriteAllText(Path.Combine(outDir, "results.json"), JsonSerializer.Serialize(new { faces, pets }, new JsonSerializerOptions { IncludeFields = true }));
Console.WriteLine($"报告：{Path.Combine(outDir, "report.html")}");
return;

// ======================================================================

static async Task<Img> Decode(string path, int maxLong)
{
    var bytes = await File.ReadAllBytesAsync(path);
    var stream = new InMemoryRandomAccessStream();
    await stream.WriteAsync(bytes.AsBuffer());
    stream.Seek(0);
    var dec = await BitmapDecoder.CreateAsync(stream);
    var mode = dec.DecoderInformation.CodecId == BitmapDecoder.HeifDecoderId
        ? ExifOrientationMode.IgnoreExifOrientation : ExifOrientationMode.RespectExifOrientation;
    var (ow, oh) = mode == ExifOrientationMode.RespectExifOrientation
        ? (dec.OrientedPixelWidth, dec.OrientedPixelHeight) : (dec.PixelWidth, dec.PixelHeight);
    double scale = Math.Min(1.0, maxLong / (double)Math.Max(ow, oh));
    uint w = dec.PixelWidth, h = dec.PixelHeight;
    uint sw = Math.Max(1u, (uint)Math.Round(w * scale)), sh = Math.Max(1u, (uint)Math.Round(h * scale));
    var tr = new BitmapTransform { ScaledWidth = sw, ScaledHeight = sh, InterpolationMode = BitmapInterpolationMode.Fant };
    var bmp = await dec.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, tr, mode, ColorManagementMode.ColorManageToSRgb);
    bool swaps = mode == ExifOrientationMode.RespectExifOrientation && dec.OrientedPixelWidth != dec.PixelWidth;
    if (swaps && w != h && bmp.PixelWidth == sw && bmp.PixelHeight == sh)
    {
        bmp.Dispose();
        (tr.ScaledWidth, tr.ScaledHeight) = (sh, sw);
        bmp = await dec.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, tr, mode, ColorManagementMode.ColorManageToSRgb);
    }
    var px = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
    bmp.CopyToBuffer(px.AsBuffer());
    var img = new Img(px, bmp.PixelWidth, bmp.PixelHeight);
    bmp.Dispose();
    return img;
}

static void SaveJpeg(byte[] bgra, int w, int h, string path)
{
    using var bmp = SoftwareBitmap.CreateCopyFromBuffer(bgra.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
    using var ms = new InMemoryRandomAccessStream();
    var enc = BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ms).AsTask().GetAwaiter().GetResult();
    enc.SetSoftwareBitmap(bmp);
    enc.FlushAsync().AsTask().GetAwaiter().GetResult();
    var buf = new byte[ms.Size];
    ms.Seek(0);
    ms.ReadAsync(buf.AsBuffer(), (uint)buf.Length, InputStreamOptions.None).AsTask().GetAwaiter().GetResult();
    File.WriteAllBytes(path, buf);
}

// YuNet：输入 BGR 0–255，宽高补到 32 的倍数；输出每个步长（8/16/32）的 cls、obj、bbox、kps
static List<Det> RunYunet(InferenceSession s, Img img, double toFull)
{
    int pw = (img.W + 31) / 32 * 32, ph = (img.H + 31) / 32 * 32;
    var buf = new float[3 * ph * pw];
    int plane = ph * pw;
    for (int y = 0; y < img.H; y++)
        for (int xx = 0; xx < img.W; xx++)
        {
            int o = (y * img.W + xx) * 4, q = y * pw + xx;
            buf[q] = img.Px[o]; buf[plane + q] = img.Px[o + 1]; buf[2 * plane + q] = img.Px[o + 2];
        }
    var x = new DenseTensor<float>(buf, new[] { 1, 3, ph, pw });
    using var res = s.Run(new[] { NamedOnnxValue.CreateFromTensor(s.InputMetadata.Keys.First(), x) });
    var outs = res.ToDictionary(r => r.Name, r => r.AsTensor<float>().ToArray());
    var dets = new List<Det>();
    foreach (int st in new[] { 8, 16, 32 })
    {
        int cols = pw / st, rows = ph / st;
        var cls = outs[$"cls_{st}"]; var obj = outs[$"obj_{st}"]; var box = outs[$"bbox_{st}"]; var kps = outs[$"kps_{st}"];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                int i = r * cols + c;
                float score = MathF.Sqrt(Math.Clamp(cls[i], 0, 1) * Math.Clamp(obj[i], 0, 1));
                if (score < 0.6f) continue;
                float cx = (c + box[i * 4]) * st, cy = (r + box[i * 4 + 1]) * st;
                float w = MathF.Exp(box[i * 4 + 2]) * st, h = MathF.Exp(box[i * 4 + 3]) * st;
                var lm = new float[10];
                for (int n = 0; n < 5; n++) { lm[2 * n] = (kps[i * 10 + 2 * n] + c) * st; lm[2 * n + 1] = (kps[i * 10 + 2 * n + 1] + r) * st; }
                var d = new Det { X = cx - w / 2, Y = cy - h / 2, W = w, H = h, Score = score, Lm = lm };
                d.Scale((float)toFull);
                dets.Add(d);
            }
    }
    return Nms(dets, 0.3f);
}

static List<Det> Nms(List<Det> dets, float iou)
{
    var keep = new List<Det>();
    foreach (var d in dets.OrderByDescending(d => d.Score))
        if (keep.All(k => k.Cls != d.Cls || Iou(k, d) <= iou)) keep.Add(d);
    return keep;
}

static float Iou(Det a, Det b)
{
    float x1 = Math.Max(a.X, b.X), y1 = Math.Max(a.Y, b.Y), x2 = Math.Min(a.X + a.W, b.X + b.W), y2 = Math.Min(a.Y + a.H, b.Y + b.H);
    float inter = Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
    return inter / (a.W * a.H + b.W * b.H - inter + 1e-6f);
}

// 按五个关键点对齐到 112×112（OpenCV FaceRecognizerSF 的模板），最小二乘相似变换（复数形式）
static byte[] Align(Img img, float[] lm)
{
    float[] dst = { 38.2946f, 51.6963f, 73.5318f, 51.5014f, 56.0252f, 71.7366f, 41.5493f, 92.3655f, 70.7299f, 92.2041f };
    Complex ms = 0, md = 0;
    for (int n = 0; n < 5; n++) { ms += new Complex(lm[2 * n], lm[2 * n + 1]); md += new Complex(dst[2 * n], dst[2 * n + 1]); }
    ms /= 5; md /= 5;
    Complex num = 0; double den = 0;
    for (int n = 0; n < 5; n++)
    {
        var s = new Complex(lm[2 * n], lm[2 * n + 1]) - ms; var d = new Complex(dst[2 * n], dst[2 * n + 1]) - md;
        num += d * Complex.Conjugate(s); den += s.Magnitude * s.Magnitude;
    }
    var a = num / den; var b = md - a * ms;
    var outPx = new byte[112 * 112 * 4];
    for (int v = 0; v < 112; v++)
        for (int u = 0; u < 112; u++)
        {
            var src = (new Complex(u, v) - b) / a;
            img.Sample((float)src.Real, (float)src.Imaginary, outPx, (v * 112 + u) * 4);
        }
    return outPx;
}

static double LaplacianVar(byte[] bgra, int w, int h)
{
    double Gray(int x, int y) { int o = (y * w + x) * 4; return 0.114 * bgra[o] + 0.587 * bgra[o + 1] + 0.299 * bgra[o + 2]; }
    var vals = new List<double>();
    for (int y = 1; y < h - 1; y++)
        for (int x = 1; x < w - 1; x++)
            vals.Add(Gray(x - 1, y) + Gray(x + 1, y) + Gray(x, y - 1) + Gray(x, y + 1) - 4 * Gray(x, y));
    double m = vals.Average();
    return vals.Average(v => (v - m) * (v - m));
}

// SFace：RGB 0–255，不归一化（OpenCV 里 blobFromImage(swapRB=true)）
static float[] RunSface(InferenceSession s, byte[] bgra)
{
    const int P = 112 * 112;
    var buf = new float[3 * P];
    for (int i = 0; i < P; i++) { buf[i] = bgra[i * 4 + 2]; buf[P + i] = bgra[i * 4 + 1]; buf[2 * P + i] = bgra[i * 4]; }
    var x = new DenseTensor<float>(buf, new[] { 1, 3, 112, 112 });
    using var res = s.Run(new[] { NamedOnnxValue.CreateFromTensor(s.InputMetadata.Keys.First(), x) });
    return res.First().AsTensor<float>().ToArray();
}

// YOLOX-S：640×640 信箱（灰 114），BGR 0–255；输出 8400×85 要按网格解码（opencv_zoo yolox.py）
static List<Det> RunYolox(InferenceSession s, Img img)
{
    const int S = 640;
    float r = Math.Min(S / (float)img.W, S / (float)img.H);
    int rw = (int)(img.W * r), rh = (int)(img.H * r);
    var buf = new float[3 * S * S];
    Array.Fill(buf, 114f);
    var tmp = new byte[4];
    for (int y = 0; y < rh; y++)
        for (int xx = 0; xx < rw; xx++)
        {
            img.Sample((xx + 0.5f) / r - 0.5f, (y + 0.5f) / r - 0.5f, tmp, 0);
            int q = y * S + xx;
            buf[q] = tmp[0]; buf[S * S + q] = tmp[1]; buf[2 * S * S + q] = tmp[2];
        }
    var x = new DenseTensor<float>(buf, new[] { 1, 3, S, S });
    using var res = s.Run(new[] { NamedOnnxValue.CreateFromTensor(s.InputMetadata.Keys.First(), x) });
    var o = res.First().AsTensor<float>().ToArray();
    var dets = new List<Det>();
    int idx = 0;
    foreach (int st in new[] { 8, 16, 32 })
    {
        int n = S / st;
        for (int gy = 0; gy < n; gy++)
            for (int gx = 0; gx < n; gx++, idx++)
            {
                int b = idx * 85;
                float obj = o[b + 4];
                foreach (int cls in new[] { 15, 16 })   // COCO：猫 15、狗 16
                {
                    float score = obj * o[b + 5 + cls];
                    if (score < 0.3f) continue;
                    float cx = (o[b] + gx) * st, cy = (o[b + 1] + gy) * st, w = MathF.Exp(o[b + 2]) * st, h = MathF.Exp(o[b + 3]) * st;
                    dets.Add(new Det { X = (cx - w / 2) / r, Y = (cy - h / 2) / r, W = w / r, H = h / r, Score = score, Cls = cls, Lm = [] });
                }
            }
    }
    return Nms(dets, 0.45f);
}

static byte[] CropSquare(Img img, Det d, double grow, int size)
{
    float side = (float)(Math.Max(d.W, d.H) * grow), cx = d.X + d.W / 2, cy = d.Y + d.H / 2;
    var outPx = new byte[size * size * 4];
    for (int v = 0; v < size; v++)
        for (int u = 0; u < size; u++)
            img.Sample(cx - side / 2 + (u + 0.5f) * side / size - 0.5f, cy - side / 2 + (v + 0.5f) * side / size - 0.5f, outPx, (v * size + u) * 4);
    return outPx;
}

// DINOv2：224×224 RGB，ImageNet 均值 / 方差；取 pooler_output（没有就取 CLS）
static float[] RunDino(InferenceSession s, byte[] bgra)
{
    float[] mean = { 0.485f, 0.456f, 0.406f }, std = { 0.229f, 0.224f, 0.225f };
    var input = s.InputMetadata.First();
    var vals = new float[3 * 224 * 224];
    for (int i = 0; i < 224 * 224; i++)
        for (int c = 0; c < 3; c++)
            vals[c * 224 * 224 + i] = (bgra[i * 4 + 2 - c] / 255f - mean[c]) / std[c];
    NamedOnnxValue v = input.Value.ElementDataType == TensorElementType.Float16
        ? NamedOnnxValue.CreateFromTensor(input.Key, new DenseTensor<Float16>(vals.Select(f => (Float16)f).ToArray(), new[] { 1, 3, 224, 224 }))
        : NamedOnnxValue.CreateFromTensor(input.Key, new DenseTensor<float>(vals, new[] { 1, 3, 224, 224 }));
    using var res = s.Run(new[] { v });
    var pooled = res.FirstOrDefault(r => r.Name == "pooler_output") ?? res.First();
    if (pooled.ElementType == TensorElementType.Float16)
    {
        var h = pooled.AsTensor<Float16>().ToArray();
        return (pooled.Name == "pooler_output" ? h : h.Take(384).ToArray()).Select(f => (float)f).ToArray();
    }
    var a = pooled.AsTensor<float>().ToArray();
    return pooled.Name == "pooler_output" ? a : a.Take(384).ToArray();
}

static float[] Normalize(float[] v) { double n = Math.Sqrt(v.Sum(x => (double)x * x)); return v.Select(x => (float)(x / n)).ToArray(); }
static float Dot(float[] a, float[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return (float)s; }
static double Median(List<double> l) { var s = l.OrderBy(x => x).ToList(); return s[s.Count / 2]; }

// 平均连接层次聚类（最近邻链，O(n²)），余弦距离，切在 cut：返回每个点的组号
static int[] AverageLinkage(List<float[]> e, double cut)
{
    int n = e.Count;
    var parent = Enumerable.Range(0, n).ToArray();
    int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
    if (n < 2) return parent;
    var d = new float[n, n];
    for (int i = 0; i < n; i++) for (int j = i + 1; j < n; j++) d[i, j] = d[j, i] = 1 - Dot(e[i], e[j]);
    var size = Enumerable.Repeat(1, n).ToArray();
    var active = Enumerable.Repeat(true, n).ToArray();
    int left = n;
    var chain = new List<int>();
    var merges = new List<(int A, int B, float D)>();
    var members = Enumerable.Range(0, n).Select(i => new List<int> { i }).ToArray();
    while (left > 1)
    {
        if (chain.Count == 0) chain.Add(Array.IndexOf(active, true));
        int a = chain[^1], best = -1; float bd = float.MaxValue;
        int prev = chain.Count >= 2 ? chain[^2] : -1;
        for (int k = 0; k < n; k++)
            if (active[k] && k != a && (d[a, k] < bd || (d[a, k] == bd && k == prev))) { bd = d[a, k]; best = k; }
        if (best == prev)
        {
            chain.RemoveAt(chain.Count - 1); chain.RemoveAt(chain.Count - 1);
            merges.Add((members[a][0], members[best][0], bd));
            for (int k = 0; k < n; k++)
                if (active[k] && k != a && k != best)
                    d[a, k] = d[k, a] = (size[a] * d[a, k] + size[best] * d[best, k]) / (size[a] + size[best]);
            size[a] += size[best]; members[a].AddRange(members[best]); active[best] = false; left--;
        }
        else chain.Add(best);
    }
    foreach (var (a, b, dist) in merges) if (dist <= cut) parent[Find(a)] = Find(b);
    return Enumerable.Range(0, n).Select(Find).ToArray();
}

sealed record Img(byte[] Px, int W, int H)
{
    // 双线性取样，出界取 0
    public void Sample(float x, float y, byte[] dst, int o)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        for (int c = 0; c < 3; c++)
        {
            float v = P(x0, y0, c) * (1 - fx) * (1 - fy) + P(x0 + 1, y0, c) * fx * (1 - fy) + P(x0, y0 + 1, c) * (1 - fx) * fy + P(x0 + 1, y0 + 1, c) * fx * fy;
            dst[o + c] = (byte)Math.Clamp(v + 0.5f, 0, 255);
        }
        dst[o + 3] = 255;
    }
    float P(int x, int y, int c) => x < 0 || y < 0 || x >= W || y >= H ? 0 : Px[(y * W + x) * 4 + c];
    public Img Downscale2()
    {
        int w = Math.Max(1, W / 2), h = Math.Max(1, H / 2);
        var p = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 4; c++)
                    p[(y * w + x) * 4 + c] = (byte)((P(2 * x, 2 * y, c) + P(2 * x + 1, 2 * y, c) + P(2 * x, 2 * y + 1, c) + P(2 * x + 1, 2 * y + 1, c) + 2) / 4);
        return new Img(p, w, h);
    }
}

sealed class Det
{
    public float X, Y, W, H, Score; public int Cls; public float[] Lm = []; public bool FromHalf;
    public void Scale(float s) { X *= s; Y *= s; W *= s; H *= s; for (int i = 0; i < Lm.Length; i++) Lm[i] *= s; }
}
sealed class Face
{
    public long PhotoId; public string Path = ""; public Det Det = new(); public int ImgW, ImgH, Index;
    public double Roll, NosePos, Sharp, ShortSide; public bool Groupable; public float[] Emb = [], Emb8 = [];
}
sealed class Pet
{
    public long PhotoId; public string Path = ""; public Det Det = new(); public int Index;
    public bool Groupable, Int8Found; public float[] Emb = [], Emb16 = [];
}
