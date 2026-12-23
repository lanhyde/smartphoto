// 实况效果第 2 步的核对（docs/design/live-effects.md 第 15 节）：直接编译应用的 Imaging/LiveEffectRenderer.cs，
// 在给的实况视频上做：分析（对齐、循环点）、长曝光（存 PNG）、循环和来回的小视频（一遍，不套编辑）；第一个视频另外套一个编辑（裁剪、加曝光、滤镜）
// 出循环、再导出一段约 6 秒的来回。每一步量时间。只读视频。
//
// dotnet run -c Release -- <输出文件夹> <视频1> [视频2 …]
// 调试：--seek <视频>（跳到某一帧以后读到的时间）、--store <视频>（来回的顺序取帧，往回读的帧和往前读的一样不一样）
using System.Diagnostics;
using Microsoft.Graphics.Canvas;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Live;
using SmartPhoto.Imaging;

if (args[0] == "--seek")
{
    // 调试：读一遍记下时间，再跳到第 k 帧，看接下来读到的时间
    using var dev = new CanvasDevice();
    using var r = new VideoFrameReader(args[1], 512, 512, dev);
    var ts = new List<TimeSpan>();
    while (r.ReadFrame(null) is { } t0) ts.Add(t0);
    Console.WriteLine($"{ts.Count} 帧：{string.Join(" ", ts.Take(8).Select(t => t.TotalMilliseconds.ToString("F1")))} …");
    foreach (var k in new[] { 40, 20, 5 })
    {
        r.Seek(ts[k] - TimeSpan.FromMilliseconds(1));
        var got = new List<string>();
        for (int i = 0; i < 12 && r.ReadFrame(null) is { } t1; i++) got.Add(t1.TotalMilliseconds.ToString("F1"));
        Console.WriteLine($"跳到第 {k} 帧（{ts[k].TotalMilliseconds:F1}）：{string.Join(" ", got)}");
    }
    return;
}
if (args[0] == "--store")
{
    using var dev = new CanvasDevice();
    var an = LiveEffectRenderer.Analyze(dev, args[1], CancellationToken.None);
    using var store = new LiveEffectRenderer.FrameStore(dev, args[1], an);
    var line = new List<string>();
    var sig = new Dictionary<int, byte[]>();
    foreach (var f in an.Sequence(LiveEffect.Bounce))
    {
        int loads = store.Loads;
        var b = store.Get(f.A);
        if (b is null) { line.Add($"{f.A}:×"); continue; }
        var px = b.GetPixelBytes();
        if (!sig.TryGetValue(f.A, out var first)) { sig[f.A] = px; continue; }
        double d = 0; int c = 0; for (int i = 0; i < px.Length; i += 4 * 37) { d += Math.Abs(px[i + 1] - first[i + 1]); c++; }
        line.Add($"{f.A}{(store.Loads > loads ? "*" : "")}:{d / c:F1}");
    }
    Console.WriteLine(string.Join(" ", line));
    return;
}
var outDir = Path.GetFullPath(args[0]);
Directory.CreateDirectory(outDir);
using var device = new CanvasDevice();
var edited = new EditRecipe
{
    Geometry = new GeometrySettings { Crop = new CropRect { X = 0.1, Y = 0.15, Width = 0.7, Height = 0.6 } },
    Adjust = new Adjustments { Exposure = 0.5 },
    Filter = new FilterSettings { Name = "vivid" },
};
var totals = new Dictionary<string, List<double>>();
void Time(string what, double ms) { (totals.TryGetValue(what, out var l) ? l : totals[what] = []).Add(ms); }

for (int k = 1; k < args.Length; k++)
{
    string video = args[k];
    string tag = $"{k - 1:D2}";
    var sw = Stopwatch.StartNew();
    LiveAnalysis a;
    try { a = LiveEffectRenderer.Analyze(device, video, CancellationToken.None); }
    catch (Exception ex) { Console.WriteLine($"{tag} 读不了：{ex.Message}"); continue; }
    double tA = sw.Elapsed.TotalMilliseconds; Time("分析", tA);
    string loop = a.Loop is { } l ? $"循环 {l.Start}–{l.End}（{(l.End - l.Start) / a.Fps:F1} 秒，接缝 {l.Seam:F2}{(l.PoorSeam ? "，接不上" : "")}）" : "不能循环";
    Console.WriteLine($"{tag} {Path.GetFileName(video)}  {a.Width}×{a.Height}  {a.FrameCount} 帧 {a.Fps:F1} fps  裁边 {a.Alignment.Margin * 100:F1}%{(a.Alignment.Failed ? " 对不齐" : "")}  {loop}  分析 {tA:F0} ms");

    if (a.IsAvailable(LiveEffect.LongExposure))
    {
        sw.Restart();
        var (px, w, h) = LiveEffectRenderer.RenderLongExposure(device, video, a, CancellationToken.None);
        double tL = sw.Elapsed.TotalMilliseconds; Time("长曝光", tL);
        using var bmp = CanvasBitmap.CreateFromBytes(device, px, w, h, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Ignore);
        await bmp.SaveAsync(Path.Combine(outDir, $"{tag}_long.png"), CanvasBitmapFileFormat.Png);
        Console.WriteLine($"    长曝光 {tL:F0} ms");
    }
    foreach (var effect in new[] { LiveEffect.Loop, LiveEffect.Bounce })
    {
        if (!a.IsAvailable(effect)) continue;
        sw.Restart();
        string path = Path.Combine(outDir, $"{tag}_{LiveEffects.Name(effect)}.mp4");
        await LiveEffectRenderer.EncodeAsync(device, video, a, effect, new EditRecipe(), path, 1, null, CancellationToken.None);
        double t = sw.Elapsed.TotalMilliseconds; Time(LiveEffects.Name(effect)!, t);
        Console.WriteLine($"    {LiveEffects.Name(effect)} {a.Sequence(effect).Count} 帧 {t:F0} ms  {new FileInfo(path).Length / 1024} KB");
    }
    if (k == 1)
    {
        sw.Restart();
        await LiveEffectRenderer.EncodeAsync(device, video, a, LiveEffect.Loop, edited with { LiveEffect = LiveEffect.Loop }, Path.Combine(outDir, $"{tag}_loop_edited.mp4"), 1, null, CancellationToken.None);
        Console.WriteLine($"    套编辑的循环 {sw.Elapsed.TotalMilliseconds:F0} ms");
        sw.Restart();
        int repeat = a.RepeatFor(LiveEffect.Bounce, 6.0);
        await LiveEffectRenderer.EncodeAsync(device, video, a, LiveEffect.Bounce, new EditRecipe(), Path.Combine(outDir, $"{tag}_bounce_export.mp4"), repeat, null, CancellationToken.None);
        Console.WriteLine($"    导出来回 ×{repeat} {sw.Elapsed.TotalMilliseconds:F0} ms");
    }
}
Console.WriteLine();
foreach (var (what, l) in totals)
    Console.WriteLine($"{what}：{l.Count} 个，中间 {l.OrderBy(x => x).ElementAt(l.Count / 2):F0} ms，最长 {l.Max():F0} ms");
