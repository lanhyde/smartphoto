#:package Microsoft.ML.OnnxRuntime.DirectML@1.24.4
#:package Microsoft.ML.Tokenizers@3.0.0
#:package Microsoft.Data.Sqlite@11.0.0
#:property TargetFramework=net10.0-windows10.0.19041.0
#:property RuntimeIdentifier=win-x64
#:property JsonSerializerIsReflectionEnabledByDefault=true
// 场景 / 物体搜索 第 0 步（docs/design/scene-search.md 第 12 节）：在自己的图库上抽样实测两个多语言图文模型。
// 不改图库：读 library.db 的一份拷贝，原图只读；缩略图、特征、report.html 写进输出文件夹（不进仓库）。
//
//   dotnet run --file tools/scene/probe.cs -- encode <library.db 拷贝> <模型文件夹> <输出文件夹> [张数=1500] [cpu|dml] [种子=1]
//   dotnet run --file tools/scene/probe.cs -- query  <模型文件夹> <输出文件夹> <queries.txt> [cpu|dml]
//
// encode：每张照片 WIC 解码到短边 320（和应用的缩略图一样：转正、sRGB、Fant），再缩到模型的 224 输入，
//   两个模型各算一次图片特征，存进输出文件夹（emb_siglip2.bin、emb_xlmr.bin、photos.json、img/）。
// query：queries.txt 每行「中文|日文|英文」，三种语言各算文字特征，和全部照片比，写 report.html（每个词每个模型前 12 张 + 分数分布）。
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

var mode = args[0];
var allModels = new[] { new ModelInfo("siglip2", 768, Squash: true, Mean: [0.5f, 0.5f, 0.5f], Std: [0.5f, 0.5f, 0.5f]),
                     new ModelInfo("xlmr", 512, Squash: false, Mean: [0.48145466f, 0.4578275f, 0.40821073f], Std: [0.26862954f, 0.26130258f, 0.27577711f]) };
// SCENE_MODELS=xlmr_fp16,xlmr_t8：只跑这几个文件夹（名字以 siglip / xlmr 开头，决定预处理和分词）
var models = Environment.GetEnvironmentVariable("SCENE_MODELS") is { Length: > 0 } only
    ? only.Split(',').Select(n => allModels.First(a => n.StartsWith(a.Name)) with { Name = n }).ToArray() : allModels;
// SigLIP 2 ViT-B/16 的打分参数（google/siglip2-base-patch16-224 的 logit_scale、logit_bias）：概率 = sigmoid(余弦 × e^4.7245 − 16.7717)
const double SigScale = 112.6795, SigBias = -16.7717;

if (mode == "encode") await Encode(args[1], args[2], args[3], args.Length > 4 ? int.Parse(args[4]) : 1500,
    args.Length <= 5 || args[5] == "dml", args.Length > 6 ? int.Parse(args[6]) : 1);
else Query(args[1], args[2], args[3], args.Length <= 4 || args[4] == "dml");
return;

// ======================================================================

InferenceSession Open(string modelDir, string file, bool dml)
{
    var o = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
    if (dml) { o.EnableMemoryPattern = false; o.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL; o.AppendExecutionProvider_DML(0); }
    else o.IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2);
    var sw = Stopwatch.StartNew();
    var s = new InferenceSession(Path.Combine(modelDir, file), o);
    Console.WriteLine($"加载 {file} {sw.ElapsedMilliseconds} ms（{(dml ? "DirectML" : "CPU")}）");
    return s;
}

async Task Encode(string dbPath, string modelDir, string outDir, int count, bool dml, int seed)
{
    Directory.CreateDirectory(Path.Combine(outDir, "img"));
    var visual = models.Select(m => Open(modelDir, $"{m.Name}/visual/model.onnx", dml)).ToArray();
    var all = new List<(long Id, string Path)>();
    using (var con = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
    {
        con.Open();
        var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, f.path, p.rel_path FROM photos p JOIN folders f ON f.id = p.folder_id
            WHERE p.is_deleted = 0 AND p.trashed_at IS NULL AND p.live_hidden = 0 AND p.media_type = 0 AND p.online_only = 0
              AND p.format IN ('jpg','png','heic') ORDER BY p.id
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read()) all.Add((r.GetInt64(0), Path.Combine(r.GetString(1), r.GetString(2))));
    }
    var rng = new Random(seed);
    var sample = all.OrderBy(_ => rng.Next()).Take(count).ToList();
    Console.WriteLine($"图库 {all.Count} 张，抽 {sample.Count} 张（种子 {seed}）");

    var ids = new List<long>();
    var embs = models.Select(_ => new List<float[]>()).ToArray();
    var tDecode = new List<double>(); var tPrep = new List<double>(); var tRun = models.Select(_ => new List<double>()).ToArray();
    int failed = 0;
    foreach (var (id, path) in sample)
    {
        var sw = Stopwatch.StartNew();
        Img img;
        try { img = await Decode(path, 320); }
        catch (Exception e) { failed++; Console.WriteLine($"  读不了 {id}：{e.Message}"); continue; }
        tDecode.Add(sw.Elapsed.TotalMilliseconds);
        SaveJpeg(Resize(img, img.W * 200 / Math.Max(img.W, img.H), img.H * 200 / Math.Max(img.W, img.H)), Path.Combine(outDir, "img", $"{id}.jpg"));
        for (int m = 0; m < models.Length; m++)
        {
            sw.Restart();
            var input = Preprocess(img, models[m]);
            tPrep.Add(sw.Elapsed.TotalMilliseconds);
            sw.Restart();
            var name = visual[m].InputMetadata.Keys.First();
            using var res = visual[m].Run([NamedOnnxValue.CreateFromTensor(name, input)]);
            var e = Normalize(res.First().AsEnumerable<float>().ToArray());
            tRun[m].Add(sw.Elapsed.TotalMilliseconds);
            embs[m].Add(e);
        }
        ids.Add(id);
        if (ids.Count % 100 == 0) Console.WriteLine($"  {ids.Count} / {sample.Count}");
    }
    File.WriteAllText(Path.Combine(outDir, "photos.json"), JsonSerializer.Serialize(ids));
    for (int m = 0; m < models.Length; m++) WriteEmb(Path.Combine(outDir, $"emb_{models[m].Name}.bin"), embs[m]);
    var sb = new StringBuilder();
    sb.AppendLine($"{(dml ? "DirectML" : "CPU")}，{ids.Count} 张（读不了 {failed}）");
    sb.AppendLine($"解码到短边 320：中位 {Median(tDecode):F0} ms，平均 {tDecode.Average():F0} ms");
    sb.AppendLine($"缩到 224 + 归一化：中位 {Median(tPrep):F1} ms");
    for (int m = 0; m < models.Length; m++)
        sb.AppendLine($"{models[m].Name} 图片编码：中位 {Median(tRun[m]):F1} ms，平均 {tRun[m].Skip(5).Average():F1} ms（去掉前 5 张）");
    Console.Write(sb);
    File.WriteAllText(Path.Combine(outDir, $"timing_encode_{(dml ? "dml" : "cpu")}.txt"), sb.ToString());
}

void Query(string modelDir, string outDir, string queriesPath, bool dml)
{
    var ids = JsonSerializer.Deserialize<List<long>>(File.ReadAllText(Path.Combine(outDir, "photos.json")))!;
    var embs = models.Select(m => ReadEmb(Path.Combine(outDir, $"emb_{m.Name}.bin"), m.Dim)).ToArray();
    var textual = models.Select(m => Open(modelDir, $"{m.Name}/textual/model.onnx", dml)).ToArray();
    var toks = models.Select(mi =>
    {
        using var st = File.OpenRead(Path.Combine(modelDir, mi.Name, "textual", mi.IsSig ? "tokenizer.model" : "tokenizer.json"));
        return mi.IsSig ? (Tokenizer)SentencePieceTokenizer.Create(st, false, false) : SentencePieceTokenizer.CreateFromTokenizerJson(st, false, false);
    }).ToArray();

    var queries = File.ReadAllLines(queriesPath).Where(l => l.Trim().Length > 0 && !l.StartsWith('#'))
        .Select(l => l.Split('|').Select(x => x.Trim()).ToArray()).ToList();
    var tText = models.Select(_ => new List<double>()).ToArray();
    var html = new StringBuilder();
    html.Append("""
        <!doctype html><meta charset="utf-8"><title>场景搜索实测</title>
        <style>body{font:13px system-ui;margin:16px;background:#fafafa}h2{margin:28px 0 6px}h3{margin:10px 0 4px;font-size:13px;color:#555}
        .row{display:flex;gap:4px;flex-wrap:nowrap;overflow-x:auto;margin-bottom:2px}.c{position:relative;flex:none}
        .c img{height:96px;display:block;border-radius:3px}.c span{position:absolute;left:2px;bottom:2px;background:#000a;color:#fff;font-size:10px;padding:0 3px;border-radius:2px}
        .q{font-weight:600;width:110px;flex:none;align-self:center}.s{color:#777;font-size:11px;margin:0 0 6px 110px}</style>
        """);
    var summary = new List<string>();
    var dump = models.Select(_ => new StringBuilder("query," + string.Join(",", ids) + Environment.NewLine)).ToArray();
    Directory.CreateDirectory(Path.Combine(outDir, "sheets"));
    Directory.CreateDirectory(Path.Combine(outDir, "bands"));
    int qn = 0;
    foreach (var langs in queries)
    {
        var sheetRows = new List<long[]>();
        html.Append($"<h2>{Esc(string.Join(" / ", langs))}</h2>");
        for (int m = 0; m < models.Length; m++)
        {
            html.Append($"<h3>{models[m].Name}</h3>");
            var tops = new List<HashSet<int>>();
            foreach (var q in langs)
            {
                var sw = Stopwatch.StartNew();
                var t = EncodeText(textual[m], toks[m], models[m], q);
                tText[m].Add(sw.Elapsed.TotalMilliseconds);
                var scores = new double[ids.Count];
                for (int i = 0; i < ids.Count; i++)
                {
                    double cos = Dot(embs[m][i], t);
                    scores[i] = models[m].IsSig ? 1 / (1 + Math.Exp(-(cos * SigScale + SigBias))) : cos;
                }
                var order = Enumerable.Range(0, ids.Count).OrderByDescending(i => scores[i]).ToArray();
                dump[m].AppendLine(q + "," + string.Join(",", scores.Select(x => x.ToString("G5"))));
                if (!models[m].IsSig) BandSheet(outDir, ids, scores, q, qn + 1, langs.ToList().IndexOf(q));
                tops.Add(order.Take(20).ToHashSet());
                sheetRows.Add(order.Take(10).Select(i => ids[i]).ToArray());
                html.Append($"<div class=row><div class=q>{Esc(q)}</div>");
                foreach (var i in order.Take(12))
                    html.Append($"<div class=c><img src=\"img/{ids[i]}.jpg\" title=\"{ids[i]}\"><span>{Fmt(models[m].IsSig ? -1 : 1, scores[i])}</span></div>");
                html.Append("</div>");
                var sorted = scores.OrderByDescending(x => x).ToArray();
                string counts = models[m].IsSig
                    ? $"p≥0.5：{scores.Count(x => x >= 0.5)} 张，≥0.1：{scores.Count(x => x >= 0.1)}，≥0.01：{scores.Count(x => x >= 0.01)}，≥0.001：{scores.Count(x => x >= 0.001)}"
                    : $"cos≥0.30：{scores.Count(x => x >= 0.30)} 张，≥0.27：{scores.Count(x => x >= 0.27)}，≥0.24：{scores.Count(x => x >= 0.24)}，≥0.21：{scores.Count(x => x >= 0.21)}";
                html.Append($"<div class=s>{counts} · 第 1 / 12 / 50 / 200 名：{Fmt(models[m].IsSig ? -1 : 1, sorted[0])} / {Fmt(models[m].IsSig ? -1 : 1, sorted[Math.Min(11, sorted.Length - 1)])} / {Fmt(models[m].IsSig ? -1 : 1, sorted[Math.Min(49, sorted.Length - 1)])} / {Fmt(models[m].IsSig ? -1 : 1, sorted[Math.Min(199, sorted.Length - 1)])}</div>");
                summary.Add($"{models[m].Name}\t{q}\t{counts}");
            }
            if (tops.Count == 3)
            {
                html.Append($"<div class=s>前 20 名重合：中∩日 {tops[0].Intersect(tops[1]).Count()}，中∩英 {tops[0].Intersect(tops[2]).Count()}，日∩英 {tops[1].Intersect(tops[2]).Count()}</div>");
                summary.Add($"{models[m].Name}\t{langs[2]}\t前 20 重合 中日 {tops[0].Intersect(tops[1]).Count()} 中英 {tops[0].Intersect(tops[2]).Count()} 日英 {tops[1].Intersect(tops[2]).Count()}");
            }
        }
        SaveSheet(outDir, sheetRows, Path.Combine(outDir, "sheets", $"{++qn:D2}_{langs[^1].Replace(' ', '_')}.jpg"));
    }
    var timing = string.Join("\n", models.Select((mi, m) => $"{mi.Name} 文字编码：中位 {Median(tText[m]):F1} ms（{(dml ? "DirectML" : "CPU")}）"));
    html.Append($"<pre>{Esc(timing)}</pre>");
    File.WriteAllText(Path.Combine(outDir, "report.html"), html.ToString());
    File.WriteAllLines(Path.Combine(outDir, "summary.tsv"), summary);
    for (int m = 0; m < models.Length; m++) File.WriteAllText(Path.Combine(outDir, $"scores_{models[m].Name}.csv"), dump[m].ToString());
    Console.WriteLine(timing);
    Console.WriteLine($"报告：{Path.Combine(outDir, "report.html")}");
}

/// <summary>XLM-R 按名次分段的拼图：第 1–10、11–20、21–40、41–80、81–160、161–320 名，每段均匀取 10 张；分数写进 bands.tsv。</summary>
static void BandSheet(string outDir, List<long> ids, double[] scores, string q, int qn, int lang)
{
    int[] edges = [0, 10, 20, 40, 80, 160, 320];
    var order = Enumerable.Range(0, ids.Count).OrderByDescending(i => scores[i]).ToArray();
    double mean = scores.Average(), sd = Math.Sqrt(scores.Average(x => (x - mean) * (x - mean)));
    var rows = new List<long[]>();
    var line = new StringBuilder($"{q}	mean {mean:F3} sd {sd:F3}");
    for (int b = 0; b + 1 < edges.Length; b++)
    {
        int n = edges[b + 1] - edges[b];
        var pick = Enumerable.Range(0, 10).Select(k => order[edges[b] + k * n / 10]).ToArray();
        rows.Add(pick.Select(i => ids[i]).ToArray());
        double hi = scores[order[edges[b]]], lo = scores[order[edges[b + 1] - 1]];
        line.Append($"	#{edges[b] + 1}-{edges[b + 1]} {hi:F3}..{lo:F3} z {(hi - mean) / sd:F1}..{(lo - mean) / sd:F1}");
    }
    File.AppendAllText(Path.Combine(outDir, "bands.tsv"), line + Environment.NewLine);
    SaveSheet(outDir, rows, Path.Combine(outDir, "bands", $"{qn:D2}_{lang}_{string.Concat(q.Split(Path.GetInvalidFileNameChars())).Replace(' ', '_')}.jpg"), split: false);
}

/// <summary>一张拼图：每行 10 张（前 3 行 siglip2 中日英，后 3 行 xlmr），每格 120×120，两个模型之间空一条。</summary>
static void SaveSheet(string outDir, List<long[]> rows, string path, bool split = true)
{
    const int C = 120, G = 4;
    int W = 10 * (C + G), H = rows.Count * (C + G) + 16;
    var px = new byte[W * H * 4];
    for (int i = 3; i < px.Length; i += 4) px[i] = 255;
    for (int r = 0; r < rows.Count; r++)
        for (int k = 0; k < rows[r].Length; k++)
        {
            var file = Path.Combine(outDir, "img", $"{rows[r][k]}.jpg");
            var img = Decode(file, 10000).GetAwaiter().GetResult();
            double sc = (double)C / Math.Max(img.W, img.H);
            var t = Resize(img, (int)(img.W * sc), (int)(img.H * sc));
            int ox = k * (C + G) + (C - t.W) / 2, oy = r * (C + G) + (split && r >= 3 ? 16 : 0) + (C - t.H) / 2;
            for (int y = 0; y < t.H; y++) System.Buffer.BlockCopy(t.Px, y * t.W * 4, px, ((oy + y) * W + ox) * 4, t.W * 4);
        }
    SaveJpeg(new Img(px, W, H), path);
}

static string Fmt(int m, double s) => m < 0 ? (s >= 0.01 ? s.ToString("F2") : s.ToString("0.0e0")) : s.ToString("F3");
static string Esc(string s) => System.Net.WebUtility.HtmlEncode(s);

/// <summary>
/// SigLIP 2：open_clip 的 canonicalize（小写、去掉 ASCII 标点、合并空白）→ Gemma 分词 + &lt;eos&gt;(1)，用 &lt;pad&gt;(0) 补到 64。
/// XLM-R：&lt;s&gt;(0) + 分词 + &lt;/s&gt;(2)，用 &lt;pad&gt;(1) 补到 77（open_clip 按 pad 算注意力掩码，模型里自己算）。
/// </summary>
static float[] EncodeText(InferenceSession s, Tokenizer tok, ModelInfo m, string text)
{
    int len = m.IsSig ? 64 : 77;
    List<int> ids;
    if (m.IsSig)
    {
        var clean = new string(text.ToLowerInvariant().Select(c => c < 128 && char.IsPunctuation(c) || c < 128 && char.IsSymbol(c) ? ' ' : c).ToArray());
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        ids = [.. tok.EncodeToIds(clean).Take(len - 1), 1];
        while (ids.Count < len) ids.Add(0);
    }
    else
    {
        ids = [0, .. tok.EncodeToIds(text).Take(len - 2), 2];
        while (ids.Count < len) ids.Add(1);
    }
    var t = new DenseTensor<int>(ids.ToArray(), [1, len]);
    using var res = s.Run([NamedOnnxValue.CreateFromTensor(s.InputMetadata.Keys.First(), t)]);
    return Normalize(res.First().AsEnumerable<float>().ToArray());
}

/// <summary>SigLIP 2：直接拉成 224×224；XLM-R：短边缩到 224 再取中间 224×224。RGB，(x/255 − mean) / std。</summary>
static DenseTensor<float> Preprocess(Img img, ModelInfo m)
{
    Img sq;
    if (m.Squash) sq = Resize(img, 224, 224);
    else
    {
        double sc = 224.0 / Math.Min(img.W, img.H);
        int w = Math.Max(224, (int)Math.Round(img.W * sc)), h = Math.Max(224, (int)Math.Round(img.H * sc));
        var r = Resize(img, w, h);
        var px = new byte[224 * 224 * 4];
        int ox = (w - 224) / 2, oy = (h - 224) / 2;
        for (int y = 0; y < 224; y++) System.Buffer.BlockCopy(r.Px, ((y + oy) * w + ox) * 4, px, y * 224 * 4, 224 * 4);
        sq = new Img(px, 224, 224);
    }
    var t = new DenseTensor<float>([1, 3, 224, 224]);
    for (int y = 0; y < 224; y++)
        for (int x = 0; x < 224; x++)
        {
            int o = (y * 224 + x) * 4;
            t[0, 0, y, x] = (sq.Px[o + 2] / 255f - m.Mean[0]) / m.Std[0];
            t[0, 1, y, x] = (sq.Px[o + 1] / 255f - m.Mean[1]) / m.Std[1];
            t[0, 2, y, x] = (sq.Px[o] / 255f - m.Mean[2]) / m.Std[2];
        }
    return t;
}

/// <summary>双线性缩放（缩小比例不大：短边 320 → 224），BGRA。</summary>
static Img Resize(Img s, int w, int h)
{
    w = Math.Max(1, w); h = Math.Max(1, h);
    var d = new byte[w * h * 4];
    double fx = (double)s.W / w, fy = (double)s.H / h;
    for (int y = 0; y < h; y++)
    {
        double sy = Math.Clamp((y + 0.5) * fy - 0.5, 0, s.H - 1); int y0 = (int)sy, y1 = Math.Min(y0 + 1, s.H - 1); double wy = sy - y0;
        for (int x = 0; x < w; x++)
        {
            double sx = Math.Clamp((x + 0.5) * fx - 0.5, 0, s.W - 1); int x0 = (int)sx, x1 = Math.Min(x0 + 1, s.W - 1); double wx = sx - x0;
            for (int c = 0; c < 4; c++)
            {
                double v = (1 - wy) * ((1 - wx) * s.Px[(y0 * s.W + x0) * 4 + c] + wx * s.Px[(y0 * s.W + x1) * 4 + c])
                         + wy * ((1 - wx) * s.Px[(y1 * s.W + x0) * 4 + c] + wx * s.Px[(y1 * s.W + x1) * 4 + c]);
                d[(y * w + x) * 4 + c] = (byte)Math.Round(v);
            }
        }
    }
    return new Img(d, w, h);
}

/// <summary>WIC 解码，短边缩到 shortSide（不放大）；规则和人物实测一样（HEIF 自己转正）。</summary>
static async Task<Img> Decode(string path, int shortSide)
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
    double scale = Math.Min(1.0, shortSide / (double)Math.Min(ow, oh));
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

static void SaveJpeg(Img img, string path)
{
    using var bmp = SoftwareBitmap.CreateCopyFromBuffer(img.Px.AsBuffer(), BitmapPixelFormat.Bgra8, img.W, img.H, BitmapAlphaMode.Premultiplied);
    using var ms = new InMemoryRandomAccessStream();
    var enc = BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ms).AsTask().GetAwaiter().GetResult();
    enc.SetSoftwareBitmap(bmp);
    enc.FlushAsync().AsTask().GetAwaiter().GetResult();
    var buf = new byte[ms.Size];
    ms.Seek(0);
    ms.ReadAsync(buf.AsBuffer(), (uint)buf.Length, InputStreamOptions.None).AsTask().GetAwaiter().GetResult();
    File.WriteAllBytes(path, buf);
}

static void WriteEmb(string path, List<float[]> e)
{
    using var w = new BinaryWriter(File.Create(path));
    foreach (var v in e) foreach (var x in v) w.Write(x);
}

static List<float[]> ReadEmb(string path, int dim)
{
    var b = File.ReadAllBytes(path);
    var l = new List<float[]>();
    for (int o = 0; o < b.Length; o += dim * 4) { var v = new float[dim]; System.Buffer.BlockCopy(b, o, v, 0, dim * 4); l.Add(v); }
    return l;
}

static float[] Normalize(float[] v) { double n = Math.Sqrt(v.Sum(x => (double)x * x)); return v.Select(x => (float)(x / n)).ToArray(); }
static float Dot(float[] a, float[] b) { double s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return (float)s; }
static double Median(List<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? 0 : s[s.Count / 2]; }

record Img(byte[] Px, int W, int H);
record ModelInfo(string Name, int Dim, bool Squash, float[] Mean, float[] Std) { public bool IsSig => Name.StartsWith("siglip"); }
