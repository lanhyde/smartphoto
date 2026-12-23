// 回忆导出 MP4 第 2 步的核对（docs/design/memory-export.md 第 8 节）。直接编译应用的 Imaging/MemoryVideoExporter.cs，
// 用生成的纯色图片（一张竖的）和生成的正弦波声音导出 320×180 的小视频，再用系统（MediaComposition、GetVideoPropertiesAsync）读回来核对：
// 大小、时长、两条轨、moov 在前、标题卡 / 每张 / 竖的黑边 / 结尾变黑的颜色、读不出来的照片用前一张顶上、取消以后不留文件。不读图库。
// E：视频片段（docs/design/memory-clips.md 第 4 步）：用 ffmpeg 生成两段小视频（找不到 ffmpeg 就跳过），核对从 1/3 处开始、帧跟着时间走、
//    竖拍（旋转 90°）转正加模糊背景、最后一段停在最后一帧、放不了的片段用前一张照片顶上。
// Y：年度回顾（docs/design/year-review.md 第 4 节）：章节字幕、结尾卡；存几帧 y_*.jpg 看字。
// G：竖屏和铺满（docs/design/memory-export.md 第 13 节）：180×320 的竖画面，3:4 的照片铺满、往脸那边挪，横的照片模糊背景，标题卡。
//
// dotnet run -c Release -- <输出文件夹> [--full <曲子.m4a> <bpm> <第一拍秒> <曲长秒> [画面高度，默认 1080]]
//   --full：另外按真的曲子导一段 1080p（20 张 4032×3024 的生成图片），量速度，文件留着看；再加 --portrait 导竖屏（1080×1920）
// dotnet run -c Release -- --clips-scan <输出文件夹> [--photos-only]：1080p 硬件编码导一段夹着 14 段片段的回忆（见 ClipsScan.cs），
//   再 python scan.py <mp4> 逐帧找黑帧
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Video;
using SmartPhoto.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

if (args[0] == "--clips-scan")
    return await ClipsScan.RunAsync(Path.GetFullPath(args[1]), args.Contains("--photos-only"), Ffmpeg() ?? @"C:\ffmpeg\bin\ffmpeg.exe");

var outDir = Path.GetFullPath(args[0]);
Directory.CreateDirectory(outDir);
int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "  通过" : "× 失败")}  {what}");
    if (!ok) failures++;
}

// ---------- 生成的照片和声音 ----------
(byte R, byte G, byte B)[] colors =
[
    (200, 40, 40), (40, 180, 60), (40, 60, 200), (220, 200, 40), (190, 50, 190), (40, 190, 190),
];
const int Portrait = 3;

Task<SoftwareBitmap?> Solid(int index, double maxW, double maxH, int baseW = 640, int baseH = 480)
{
    bool portrait = index == Portrait;
    int w = portrait ? baseH * 3 / 4 : baseW, h = baseH;
    double s = Math.Min(1, Math.Min(maxW / w, maxH / h));
    w = Math.Max(2, (int)(w * s)); h = Math.Max(2, (int)(h * s));
    var c = colors[index % colors.Length];
    var px = new byte[w * h * 4];
    for (int i = 0; i < px.Length; i += 4) { px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255; }
    var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
    sb.CopyFromBuffer(px.AsBuffer());
    return Task.FromResult<SoftwareBitmap?>(sb);
}

// 2 秒 440 Hz 的正弦波，44.1 kHz 单声道（系统要转成 48 kHz 立体声；比视频短，要循环）
string tone = Path.Combine(outDir, "tone.wav");
{
    const int rate = 44100, n = rate * 2;
    var data = new byte[44 + n * 2];
    void W32(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(at), v);
    void W16(int at, short v) => BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(at), v);
    "RIFF"u8.CopyTo(data); W32(4, data.Length - 8); "WAVE"u8.CopyTo(data.AsSpan(8));
    "fmt "u8.CopyTo(data.AsSpan(12)); W32(16, 16); W16(20, 1); W16(22, 1); W32(24, rate); W32(28, rate * 2); W16(32, 2); W16(34, 16);
    "data"u8.CopyTo(data.AsSpan(36)); W32(40, n * 2);
    for (int i = 0; i < n; i++) W16(44 + i * 2, (short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 12000));
    File.WriteAllBytes(tone, data);
}

// 时间表：标题卡 1 秒，6 张每张 1 秒，7 秒结束（最后 1.5 秒淡出音乐），视频 8 秒
var timeline = new ShowTimeline(1.0, [1, 2, 3, 4, 5, 6], 7.0, 1.5);
var temp = Path.Combine(outDir, "temp");
const int W = 320, H = 180;

// ---------- A：正常导出 ----------
Console.WriteLine("A. 正常导出（循环的声音、署名）");
var pathA = Path.Combine(outDir, "a.mp4");
var reqA = new MemoryVideoRequest("测试之旅", "2026年12月7日", timeline, 0, (i, w, h, _) => Solid(i, w, h),
    tone, LoopMusic: true, Credit: "音乐：测试 · CC BY 4.0", Width: W, Height: H);
var progressA = new List<double>();
var resA = await MemoryVideoExporter.ExportAsync(reqA, pathA, temp, new SyncProgress(progressA.Add));
Check(File.Exists(pathA) && !File.Exists(pathA + ".partial") && !File.Exists(pathA + ".raw.partial"), "文件在、没有临时文件");
Check(resA.HasAudio && !resA.AudioFailed && resA.FailedPhotos == 0, $"有声音、没有读不出来的（{resA.Elapsed.TotalSeconds:F1} 秒）");
Check(progressA.Count > 3 && progressA[^1] == 1 && progressA.Zip(progressA.Skip(1)).All(p => p.Second >= p.First - 1e-9), "进度一路往上到 1");
Check(!Directory.Exists(temp) || Directory.GetFiles(temp).Length == 0, "临时的 WAV 删掉了");
using (var fs = File.OpenRead(pathA)) Check(Mp4FastStart.IsFastStart(fs), "moov 在前面");
Check(Handlers(pathA).Order().SequenceEqual(["soun", "vide"]), $"两条轨：{string.Join(",", Handlers(pathA))}");
var vp = await (await StorageFile.GetFileFromPathAsync(pathA)).Properties.GetVideoPropertiesAsync();
Check(vp.Width == W && vp.Height == H, $"画面 {vp.Width}×{vp.Height}");
Check(vp.Title == "测试之旅 · 2026年12月7日", $"标题：{vp.Title}");
Check(Math.Abs(vp.Duration.TotalSeconds - 8.0) < 0.15, $"时长 {vp.Duration.TotalSeconds:F2} 秒");

var frames = new ShowFrames(timeline, 30, credit: true);
await CheckColor(pathA, 0.85, W / 2, 20, Dim(colors[0], 0x73), "标题卡：封面压暗");
for (int i = 0; i < 6; i++)
    if (i != Portrait) await CheckColor(pathA, timeline.SlideStarts[i] + 0.7, W / 2, H / 2, colors[i], $"第 {i + 1} 张");
await CheckColor(pathA, timeline.SlideStarts[Portrait] + 0.7, W / 2, H / 2, colors[Portrait], "竖的一张：中间");
await CheckColor(pathA, timeline.SlideStarts[Portrait] + 0.7, 8, H / 2, Dim(colors[Portrait], 0x59), "竖的一张：两边是模糊、压暗的背景，不是黑边");
await CheckColor(pathA, timeline.SlideStarts[0] + 0.7, W / 2, 4, colors[0], "4:3 的一张：铺满（上下裁掉，没有黑边）");
await CheckColor(pathA, frames.TotalSec - 0.02, W / 2, H / 2, (0, 0, 0), "结尾变黑");

// ---------- B：有一张读不出来、没有声音 ----------
Console.WriteLine("B. 第 3 张读不出来、没有声音");
var pathB = Path.Combine(outDir, "b.mp4");
var reqB = reqA with
{
    MusicPath = null, Credit = null,
    LoadPhoto = (i, w, h, _) => i == 2 ? Task.FromResult<SoftwareBitmap?>(null) : Solid(i, w, h),
};
var resB = await MemoryVideoExporter.ExportAsync(reqB, pathB, temp);
Check(!resB.HasAudio && resB.FailedPhotos == 1, $"没有声音、1 张读不出来（{resB.FailedPhotos}）");
Check(Handlers(pathB).SequenceEqual(["vide"]), "只有画面一条轨");
await CheckColor(pathB, timeline.SlideStarts[2] + 0.7, W / 2, H / 2, colors[1], "读不出来的那张用前一张顶上");
await CheckColor(pathB, timeline.SlideStarts[3] + 0.7, W / 2, H / 2, colors[3], "后面照常");

// ---------- C：曲子读不了 ----------
Console.WriteLine("C. 曲子读不了");
var bad = Path.Combine(outDir, "bad.m4a");
File.WriteAllBytes(bad, new byte[4096]);
var pathC = Path.Combine(outDir, "c.mp4");
var resC = await MemoryVideoExporter.ExportAsync(reqA with { MusicPath = bad }, pathC, temp);
Check(!resC.HasAudio && resC.AudioFailed && File.Exists(pathC), "没有声音地导出、告诉调用方曲子读不了");

// ---------- D：取消 ----------
Console.WriteLine("D. 取消");
var pathD = Path.Combine(outDir, "d.mp4");
using (var cts = new CancellationTokenSource())
{
    bool cancelled = false;
    try
    {
        await MemoryVideoExporter.ExportAsync(reqA with { Timeline = new ShowTimeline(1, Enumerable.Range(0, 30).Select(i => 1.0 + i).ToArray(), 31, 2) },
            pathD, temp, new SyncProgress(p => { if (p > 0.3) cts.Cancel(); }), cts.Token);
    }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled, "取消抛 OperationCanceledException");
    Check(!File.Exists(pathD) && !File.Exists(pathD + ".partial") && !File.Exists(pathD + ".raw.partial"), "取消以后没有留下文件");
    Check(!Directory.Exists(temp) || Directory.GetFiles(temp).Length == 0, "临时的 WAV 删掉了");
}

// ---------- E：视频片段 ----------
if (Ffmpeg() is { } ffmpeg)
{
    Console.WriteLine("E. 视频片段");
    // 横的：10 秒 320×240，4.5 秒以前蓝、以后绿（片段占 2 个位置 = 2 秒 + 淡出 0.45 秒，从 10 / 3 = 3.33 秒开始：先蓝后绿）
    string clipA = Path.Combine(outDir, "clip-a.mp4"), clipRaw = Path.Combine(outDir, "clip-b-raw.mp4"), clipB = Path.Combine(outDir, "clip-b.mp4");
    Run(ffmpeg, $"-y -v error -f lavfi -i color=c=0x2040C8:s=320x240:r=30:d=10 -vf \"drawbox=c=0x30B040:t=fill:enable='gte(t,4.5)'\" -c:v libx264 -g 30 -pix_fmt yuv420p \"{clipA}\"");
    // 竖拍：1.5 秒 320×240 的黄色，标成要转 90°（显示成 240×320）；比 2 个位置短，放完停在最后一帧
    Run(ffmpeg, $"-y -v error -f lavfi -i color=c=0xDCC828:s=320x240:r=30:d=1.5 -c:v libx264 -g 30 -pix_fmt yuv420p \"{clipRaw}\"");
    Run(ffmpeg, $"-y -v error -display_rotation 90 -i \"{clipRaw}\" -c copy \"{clipB}\"");
    // 照片、照片、片段（2 个位置）、照片、片段（最后，2 个位置）
    var tlE = new ShowTimeline(1.0, [1, 2, 3, 5, 7], 9.0, 1.5);
    MemoryClipSource?[] clipsE = [null, null, new(clipA, 10), null, new(clipB, 1.5)];
    var pathE2 = Path.Combine(outDir, "e.mp4");
    var resE2 = await MemoryVideoExporter.ExportAsync(reqA with { Timeline = tlE, MusicPath = null, Credit = null, Clips = clipsE }, pathE2, temp);
    Check(resE2.FailedPhotos == 0, $"没有读不出来的（{resE2.FailedPhotos}，{resE2.Elapsed.TotalSeconds:F1} 秒）");
    await CheckColor(pathE2, 2.7, W / 2, H / 2, colors[1], "片段前的照片");
    await CheckColor(pathE2, 3.6, W / 2, H / 2, (0x20, 0x40, 0xC8), "片段开头：视频 3.9 秒（蓝）");
    await CheckColor(pathE2, 4.6, W / 2, H / 2, (0x30, 0xB0, 0x40), "片段后面：视频 4.9 秒（绿），帧跟着时间走");
    await CheckColor(pathE2, 4.6, 8, H / 2, (0x30, 0xB0, 0x40), "4:3 的片段铺满（没有黑边）");
    await CheckColor(pathE2, 5.7, W / 2, H / 2, colors[3], "片段后面的照片");
    await CheckColor(pathE2, 8.0, W / 2, H / 2, (0xDC, 0xC8, 0x28), "竖拍的片段：中间");
    await CheckColor(pathE2, 8.0, W / 2 - 80, H / 2, Dim((0xDC, 0xC8, 0x28), 0x59), "竖拍的片段：转正了（240×320 放进 320×180，两边模糊背景）");
    await CheckColor(pathE2, 8.8, W / 2, H / 2, (0xDC, 0xC8, 0x28), "视频放完了（1.5 秒）：停在最后一帧");
    // 9.4 秒：变黑做了 0.4 秒，缓出 1 − (1 − 0.4)² = 0.64
    await CheckColor(pathE2, 9.4, W / 2, H / 2, Dim((0xDC, 0xC8, 0x28), 163), "结尾变黑时片段跟着变黑");

    // 放不了的片段：用前一张照片顶上
    var pathF = Path.Combine(outDir, "f.mp4");
    MemoryClipSource?[] clipsF = [null, null, new(Path.Combine(outDir, "no-such.mp4"), 10), null, null];
    var resF = await MemoryVideoExporter.ExportAsync(reqA with { Timeline = new ShowTimeline(1.0, [1, 2, 3, 5, 6], 7.0, 1.5), MusicPath = null, Credit = null, Clips = clipsF }, pathF, temp);
    Check(resF.FailedPhotos == 1, $"放不了的片段算 1 张读不出来（{resF.FailedPhotos}）");
    await CheckColor(pathF, 4.0, W / 2, H / 2, colors[1], "放不了的片段用前一张照片顶上");
}
else Console.WriteLine("E. 视频片段：找不到 ffmpeg，跳过");

// ---------- Y：年度回顾的章节字幕、结尾卡（docs/design/year-review.md 第 4 节） ----------
{
    Console.WriteLine("Y. 年度回顾 640×360：章节字幕、结尾卡");
    const int YW = 640, YH = 360;
    // 标题卡 1 秒，4 张各 3 秒，结尾卡 13–16 秒；第 1、3 张有字幕
    var tlY = new ShowTimeline(1.0, [1, 4, 7, 10], 16.0, 1.0) { EndCardSec = 13 };
    var pathY = Path.Combine(outDir, "y.mp4");
    var reqY = new MemoryVideoRequest("2019年", "年度回顾", tlY, 0, (i, w, h, _) => Solid(i == 3 ? 1 : i, w, h),
        null, false, null, Width: YW, Height: YH)
    {
        Captions = ["1月", null, "4月 · 成都之旅", null],
        EndCard = "2019年 · 3,552 张照片 · 1 次旅行 · 10 个事件",
    };
    var resY = await MemoryVideoExporter.ExportAsync(reqY, pathY, temp);
    Check(resY.FailedPhotos == 0, $"没有读不出来的（{resY.Elapsed.TotalSeconds:F1} 秒）");
    var vpY = await (await StorageFile.GetFileFromPathAsync(pathY)).Properties.GetVideoPropertiesAsync();
    Check(Math.Abs(vpY.Duration.TotalSeconds - 17.0) < 0.15, $"时长 {vpY.Duration.TotalSeconds:F2} 秒（结尾卡到 16 秒，再变黑 1 秒）");
    await CheckColor(pathY, 2.0, YW / 2, YH / 2, colors[0], "第 1 张没有压暗", tw: YW, th: YH);
    await CheckColor(pathY, 14.5, YW / 2, 20, Dim(colors[1], 0x73), "结尾卡：最后一张压暗", tw: YW, th: YH);
    await CheckColor(pathY, 4.7, YW / 2, YH / 2, colors[1], "第 2 张", tw: YW, th: YH);
    foreach (var (sec, name) in new[] { (2.0, "y_caption1.jpg"), (3.8, "y_caption1_fading.jpg"), (5.0, "y_nocaption.jpg"), (8.0, "y_caption3.jpg"), (14.5, "y_endcard.jpg") })
        await SaveFrame(pathY, sec, Path.Combine(outDir, name), YW, YH);
    Console.WriteLine($"  看帧：{Path.Combine(outDir, "y_*.jpg")}");
}

// ---------- G：竖屏和铺满 ----------
{
    Console.WriteLine("G. 竖屏 180×320");
    const int PW = 180, PH = 320;
    // 第 0 张横的 4:3（红）、第 1 张竖的 3:4（左半蓝、右半绿；脸在左边 1/4）、第 2 张竖的 3:4（黄，没有脸）
    Task<SoftwareBitmap?> PhotoG(int i, double maxW, double maxH)
    {
        int w = i == 0 ? 640 : 360, h = 480;
        double sc = Math.Min(1, Math.Min(maxW / w, maxH / h));
        w = Math.Max(2, (int)(w * sc)); h = Math.Max(2, (int)(h * sc));
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = i == 0 ? colors[0] : i == 2 ? colors[3] : x < w / 2 ? colors[2] : colors[1];
                int at = (y * w + x) * 4;
                px[at] = c.B; px[at + 1] = c.G; px[at + 2] = c.R; px[at + 3] = 255;
            }
        var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
        sb.CopyFromBuffer(px.AsBuffer());
        return Task.FromResult<SoftwareBitmap?>(sb);
    }
    var tlG = new ShowTimeline(1.0, [1, 2, 3], 4.0, 1.0);
    var pathG = Path.Combine(outDir, "g.mp4");
    var reqG = new MemoryVideoRequest("一个很长的标题测试竖屏换行", "2026年12月7日", tlG, 2, (i, w, h, _) => PhotoG(i, w, h),
        null, false, null, Width: PW, Height: PH) { Focus = i => i == 1 ? (0.25, 0.4) : null };
    var resG = await MemoryVideoExporter.ExportAsync(reqG, pathG, temp);
    Check(resG.FailedPhotos == 0, $"没有读不出来的（{resG.Elapsed.TotalSeconds:F1} 秒）");
    var vpG = await (await StorageFile.GetFileFromPathAsync(pathG)).Properties.GetVideoPropertiesAsync();
    Check(vpG.Width == PW && vpG.Height == PH, $"画面 {vpG.Width}×{vpG.Height}");
    await CheckColor(pathG, 0.85, PW / 2, 6, Dim(colors[3], 0x73), "标题卡：竖的封面铺满、压暗", tw: PW, th: PH);
    await CheckColor(pathG, 1.7, PW / 2, PH / 2, colors[0], "横的照片：中间是照片", tw: PW, th: PH);
    await CheckColor(pathG, 1.7, PW / 2, 10, Dim(colors[0], 0x59), "横的照片：上下是模糊、压暗的背景", tw: PW, th: PH);
    // 3:4 铺满 180×320：照片 240×320，左右各多 30；脸在左边 1/4 → 往右挪到边（30），画面中间是照片的 90（左半蓝）
    await CheckColor(pathG, 2.7, PW / 2, PH / 2, colors[2], "3:4 的照片铺满、往脸那边挪：中间是左半边", tw: PW, th: PH);
    await CheckColor(pathG, 2.7, 4, PH / 2, colors[2], "3:4 的照片铺满：左边没有黑边", tw: PW, th: PH);
    await CheckColor(pathG, 2.7, PW - 4, PH / 2, colors[1], "3:4 的照片铺满：右边是右半边", tw: PW, th: PH);
}

// ---------- 真的曲子、1080p ----------
int full = Array.IndexOf(args, "--full");
if (full >= 0)
{
    int fullH = args.Length > full + 5 && int.TryParse(args[full + 5], out var fh) ? fh : 1080;
    Console.WriteLine($"E. {fullH}p、真的曲子、20 张");
    var track = new MusicTrack
    {
        Id = "t", Title = "t", Artist = "a", Mood = MusicMood.Epic, File = args[full + 1], Bpm = double.Parse(args[full + 2]),
        FirstBeatSec = double.Parse(args[full + 3]), DurationSec = double.Parse(args[full + 4]),
        Source = "", License = "", LicenseUrl = "", Credit = "",
    };
    var tl = MusicFitter.Fit(track, 20);
    bool portrait = args.Contains("--portrait");
    var pathE = Path.Combine(outDir, $"full-{fullH}{(portrait ? "-portrait" : "")}.mp4");
    var sw = Stopwatch.StartNew();
    var resE = await MemoryVideoExporter.ExportAsync(
        new MemoryVideoRequest("测试之旅", "2026年12月7日 · 20 张", tl, 0, (i, w, h, _) => Solid(i, w, h, 4032, 3024),
            Path.GetFullPath(args[full + 1]), false, "音乐：测试曲 · Kevin MacLeod (incompetech.com) · CC BY 4.0",
            Width: portrait ? fullH : fullH * 16 / 9, Height: portrait ? fullH * 16 / 9 : fullH),
        pathE, temp);
    var len = new FileInfo(pathE).Length;
    Console.WriteLine($"  {new ShowFrames(tl).TotalSec:F1} 秒的视频，{sw.Elapsed.TotalSeconds:F1} 秒导完，{len / 1e6:F1} MB（估 {MemoryVideoExporter.EstimateBytes(new ShowFrames(tl).TotalSec, fullH) / 1e6:F1} MB）");
    using var fs = File.OpenRead(pathE);
    Check(Mp4FastStart.IsFastStart(fs) && resE.HasAudio, "moov 在前面、有声音");
}

Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项失败");
return failures == 0 ? 0 : 1;

// ---------- 读回来 ----------

static (byte, byte, byte) Dim((byte R, byte G, byte B) c, int alpha)
{
    double k = 1 - alpha / 255.0;
    return ((byte)(c.R * k), (byte)(c.G * k), (byte)(c.B * k));
}

async Task SaveFrame(string path, double sec, string output, int tw, int th)
{
    var comp = new MediaComposition();
    comp.Clips.Add(await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(path)));
    using var img = await comp.GetThumbnailAsync(TimeSpan.FromSeconds(sec), tw, th, VideoFramePrecision.NearestFrame);
    using var outStream = File.Create(output);
    await img.AsStreamForRead().CopyToAsync(outStream);
}

async Task CheckColor(string path, double sec, int x, int y, (byte R, byte G, byte B) want, string what, int tolerance = 24, int tw = W, int th = H)
{
    var file = await StorageFile.GetFileFromPathAsync(path);
    var comp = new MediaComposition();
    comp.Clips.Add(await MediaClip.CreateFromFileAsync(file));
    using var img = await comp.GetThumbnailAsync(TimeSpan.FromSeconds(sec), tw, th, VideoFramePrecision.NearestFrame);
    var dec = await BitmapDecoder.CreateAsync(img);
    var data = (await dec.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
        ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
    int stride = (int)dec.PixelWidth * 4, at = y * stride + x * 4;
    var got = (R: data[at + 2], G: data[at + 1], B: data[at]);
    int diff = Math.Max(Math.Abs(got.R - want.R), Math.Max(Math.Abs(got.G - want.G), Math.Abs(got.B - want.B)));
    Check(diff <= tolerance, $"{what}（{sec:F2} 秒）：({got.R},{got.G},{got.B})，应该 ({want.R},{want.G},{want.B})");
}

// moov/trak/mdia/hdlr 的类型
static List<string> Handlers(string path)
{
    var bytes = File.ReadAllBytes(path);
    var list = new List<string>();
    void Walk(int from, int to)
    {
        int pos = from;
        while (pos + 8 <= to)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(bytes, pos + 4, 4);
            if (size < 8 || pos + size > to) return;
            if (type is "moov" or "trak" or "mdia") Walk(pos + 8, pos + size);
            else if (type == "hdlr") list.Add(System.Text.Encoding.ASCII.GetString(bytes, pos + 16, 4));
            pos += size;
        }
    }
    Walk(0, bytes.Length);
    return list;
}

static string? Ffmpeg()
{
    foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        if (dir.Length > 0 && File.Exists(Path.Combine(dir, "ffmpeg.exe"))) return Path.Combine(dir, "ffmpeg.exe");
    return null;
}

static void Run(string exe, string arguments)
{
    using var p = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false, RedirectStandardError = true })!;
    string err = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) throw new InvalidOperationException($"ffmpeg 失败：{err}");
}

/// <summary>马上回调的进度（Progress&lt;T&gt; 会丢到线程池，顺序不保证）。</summary>
sealed class SyncProgress(Action<double> report) : IProgress<double>
{
    public void Report(double value) { lock (this) report(value); }
}
