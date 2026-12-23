// 简单视频编辑第 0 步（docs/design/video-edit.md 第 15 节）。只读视频，输出写到给的文件夹。
//
// dotnet run -c Release -- play <输出文件夹> <名字> <视频> <秒数>
//   MediaPlayer 的 frame server 按正常速度放 <秒数>，每帧拷到显卡上、按配方画（不改 / 一套重的调色 + 滤镜 + 裁剪 + 拉直），
//   画到不超过 1920×1080 的画面上，再读回 1 个像素（等显卡画完，像显示到屏幕上一样）。
//   量：每秒画了多少帧（和视频的帧率比）、画一帧要多久；存第一帧和中间一帧的 PNG（看方向、HDR 颜色）。
// dotnet run -c Release -- app <输出文件夹> <名字> <视频> <开始毫秒|-> <结束毫秒|-> <none|look> [mute]
//   用应用里的 VideoEditExporter（第 2 步）导出，写下时间和大小。
// dotnet run -c Release -- draw <输出文件夹> <名字> <视频> <秒数>
//   用应用里的 EditedVideoDrawer（第 2 步）边放边画到 1920×1080 的交换链上，量每秒画了多少帧、一帧多久。
// dotnet run -c Release -- export <输出文件夹> <名字> <视频> <开始秒> <结束秒> <Mbps> <none|look>
//   剪 [开始, 结束)，按配方画，H.264 + AAC 编成 MP4。量时间；写下第一帧的时间。
//   配方：none / look（上面那套）/ color / geo / sharp / vig / filter / expo（找黑帧时一项一项试的）。
//   默认把画好的帧读回内存再交给编码器（GPU_SAMPLE=1 = 直接交显卡上的画面：会偶尔出黑帧，第 15 节）；
//   LOG_BLACK=1 打印每帧画完以后是不是黑的、SYNC_SRC=1 画之前先读一下原画面（试过，没用）。
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Video;
using SmartPhoto.Imaging;
using Windows.Graphics.DirectX;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Media.Transcoding;
using Windows.Storage;

var look = new EditRecipe
{
    Geometry = new GeometrySettings { Straighten = 3, Crop = new CropRect { X = 0.08, Y = 0.08, Width = 0.84, Height = 0.84 } },
    Adjust = new Adjustments { Exposure = 0.3, Contrast = 0.2, Highlights = -0.3, Shadows = 0.3, Saturation = 0.2, Warmth = 0.3, Sharpness = 0.5, Vignette = 0.4 },
    Filter = new FilterSettings { Name = "vivid" },
};
var none = new EditRecipe();

string mode = args[0], outDir = Path.GetFullPath(args[1]), name = args[2], video = Path.GetFullPath(args[3]);
Directory.CreateDirectory(outDir);
using var device = new CanvasDevice();
if (mode == "play") await PlayAsync(double.Parse(args[4]));
else if (mode == "draw")
{
    foreach (var (tag, recipe) in new[] { ("none", none), ("look", look) })
    {
        var player = new MediaPlayer { IsMuted = true, AutoPlay = false };
        var opened = new TaskCompletionSource();
        player.MediaOpened += (_, _) => opened.TrySetResult();
        player.MediaFailed += (_, e) => opened.TrySetException(new Exception($"{e.Error} {e.ErrorMessage}"));
        var (dw, dh, _) = await VideoFrames.GetInfoAsync(video, CancellationToken.None);
        using var drawer = new EditedVideoDrawer(player, device, recipe, dw, dh);
        using var chain = new CanvasSwapChain(device, 1920, 1080, 96);
        drawer.SetSwapChain(chain);
        var ms = new List<double>();
        drawer.FrameDrawn += () => { lock (ms) ms.Add(drawer.LastDrawMs); };
        player.Source = MediaSource.CreateFromStorageFile(await StorageFile.GetFileFromPathAsync(video));
        await opened.Task;
        var s = player.PlaybackSession;
        var sw = Stopwatch.StartNew();
        player.Play();
        await Task.Delay(TimeSpan.FromSeconds(Math.Min(double.Parse(args[4]), s.NaturalDuration.TotalSeconds)));
        player.Pause();
        double el = sw.Elapsed.TotalSeconds;
        drawer.Recipe = recipe with { Adjust = recipe.Adjust with { Exposure = 1 } };
        drawer.Redraw();
        uint nw = s.NaturalVideoWidth, nh = s.NaturalVideoHeight;
        player.Dispose();
        List<double> d; lock (ms) d = [.. ms.Order()];
        var (vw, vh) = EditedVideoDrawer.VisibleSize((int)nw, (int)nh, dw, dh);
        Console.WriteLine($"{name}	draw-{tag}	frame {nw}x{nh} shown {vw}x{vh} (display {dw}x{dh})	src {GetFps(video):F2} fps	got {d.Count / el:F1} fps	draw med {Pct(d, 0.5):F1} p95 {Pct(d, 0.95):F1} ms");
    }
}
else if (mode == "app")
{
    int? ms(string s) => s == "-" ? null : int.Parse(s);
    var r = (args[6] == "look" ? look : none) with { Video = new VideoSettings { TrimStartMs = ms(args[4]), TrimEndMs = ms(args[5]), Muted = args.Length > 7 && args[7] == "mute" } };
    string file = Path.Combine(outDir, $"{name}_app_{args[6]}.mp4");
    var res = await VideoEditExporter.ExportAsync(video, r, file, Path.Combine(outDir, "tmp"),
        new MovieStamp(new DateTime(2026, 5, 1, 9, 30, 0, DateTimeKind.Utc), 35.6895, 139.6917));
    var (vs, au) = SmartPhoto.Core.Metadata.QuickTimeMetadata.ReadTrackStarts(video);
    Console.WriteLine($"{name}	app-{args[6]}{(r.Video.Muted ? "-mute" : "")}	{res.Width}x{res.Height}	frames {res.Frames}	audio {res.HasAudio}	track starts v {vs * 1000:F1} a {au * 1000:F1} ms	{res.Elapsed.TotalSeconds:F1}s	{new FileInfo(file).Length / 1e6:F1} MB");
}
else if (mode == "export") await ExportAsync(double.Parse(args[4]), double.Parse(args[5]), double.Parse(args[6]), args[7] switch
{
    "look" => look,
    "color" => look with { Geometry = new GeometrySettings() },
    "geo" => new EditRecipe { Geometry = look.Geometry },
    "sharp" => new EditRecipe { Adjust = new Adjustments { Sharpness = 0.5 } },
    "vig" => new EditRecipe { Adjust = new Adjustments { Vignette = 0.4 } },
    "filter" => new EditRecipe { Filter = look.Filter },
    "expo" => new EditRecipe { Adjust = new Adjustments { Exposure = 0.3, Contrast = 0.2, Highlights = -0.3, Shadows = 0.3 } },
    _ => none,
});
return;

void Sync(CanvasRenderTarget t) => t.GetPixelColors(0, 0, 1, 1);

async Task SavePng(CanvasRenderTarget t, string file)
{
    await t.SaveAsync(Path.Combine(outDir, file), CanvasBitmapFileFormat.Png);
}

async Task PlayAsync(double seconds)
{
    foreach (var (tag, recipe) in new[] { ("none", none), ("look", look) })
    {
        var player = new MediaPlayer { IsVideoFrameServerEnabled = true, IsMuted = true, AutoPlay = false };
        var opened = new TaskCompletionSource();
        player.MediaOpened += (_, _) => opened.TrySetResult();
        player.MediaFailed += (_, e) => opened.TrySetException(new Exception($"{e.Error} {e.ErrorMessage}"));
        player.Source = MediaSource.CreateFromStorageFile(await StorageFile.GetFileFromPathAsync(video));
        await opened.Task;
        var session = player.PlaybackSession;
        int vw = (int)session.NaturalVideoWidth, vh = (int)session.NaturalVideoHeight;
        // 显示的画面：不超过 1920×1080（大图里最大也就这么大）
        var outSize = EditPipeline.OutputSize(vw, vh, recipe.Geometry, applyCrop: true);
        double scale = Math.Min(1, Math.Min(1920 / outSize.Width, 1080 / outSize.Height));
        if (outSize.Height > outSize.Width) scale = Math.Min(1, Math.Min(1080 / outSize.Width, 1920 / outSize.Height));
        var frame = new CanvasRenderTarget(device, vw, vh, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
        var effect = EditPipeline.Build(frame, vw, vh, recipe, applyCrop: true, scale, out var shown);
        var screen = new CanvasRenderTarget(device, (float)shown.Width, (float)shown.Height, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
        int frames = 0, busySkips = 0, saved = 0;
        var drawMs = new List<double>();
        var gate = new object();
        bool busy = false;
        var sw = new Stopwatch();
        var pngTasks = new List<Task>();
        player.VideoFrameAvailable += (_, _) =>
        {
            lock (gate) { if (busy) { busySkips++; return; } busy = true; }
            try
            {
                var t0 = Stopwatch.GetTimestamp();
                player.CopyFrameToVideoSurface(frame);
                using (var ds = screen.CreateDrawingSession())
                {
                    ds.Clear(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                    ds.DrawImage(effect);
                }
                Sync(screen);
                drawMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                frames++;
                if ((saved == 0 && frames == 3) || (saved == 1 && sw.Elapsed.TotalSeconds > seconds / 2))
                {
                    saved++;
                    var copy = new CanvasRenderTarget(device, (float)shown.Width, (float)shown.Height, 96);
                    using (var ds = copy.CreateDrawingSession()) ds.DrawImage(screen);
                    pngTasks.Add(SavePng(copy, $"{name}_play_{tag}_{saved}.png"));
                }
            }
            finally { lock (gate) busy = false; }
        };
        sw.Start();
        player.Play();
        double dur = session.NaturalDuration.TotalSeconds;
        double secs = Math.Min(seconds, dur);
        await Task.Delay(TimeSpan.FromSeconds(secs));
        player.Pause();
        double elapsed = sw.Elapsed.TotalSeconds;
        double pos = session.Position.TotalSeconds;
        player.Dispose();
        await Task.WhenAll(pngTasks);
        drawMs.Sort();
        double fps = GetFps(video);
        Console.WriteLine($"{name}\tplay-{tag}\t{vw}x{vh}->{shown.Width}x{shown.Height}\tsrc {fps:F2} fps\tgot {frames / elapsed:F1} fps ({frames} in {elapsed:F1}s, pos {pos:F1}s)\tskips {busySkips}\tdraw med {Pct(drawMs, 0.5):F1} p95 {Pct(drawMs, 0.95):F1} max {(drawMs.Count > 0 ? drawMs[^1] : 0):F1} ms");
    }
}

static double Pct(List<double> s, double p) => s.Count == 0 ? 0 : s[Math.Min(s.Count - 1, (int)(s.Count * p))];

double GetFps(string path)
{
    using var r = new VideoFrameReader(path, 64, 64, device);
    return r.Fps;
}

async Task ExportAsync(double start, double end, double mbps, EditRecipe recipe)
{
    var total = Stopwatch.StartNew();
    using var reader = new VideoFrameReader(video, 8192, 8192, device);
    end = Math.Min(end, reader.Duration.TotalSeconds);
    int w = reader.Width, h = reader.Height;
    var size = EditPipeline.OutputSize(w, h, recipe.Geometry, applyCrop: true);
    int ow = Math.Max(2, (int)Math.Round(size.Width) / 2 * 2), oh = Math.Max(2, (int)Math.Round(size.Height) / 2 * 2);
    double fps = reader.Fps;
    string tag = args[7];
    string file = Path.Combine(outDir, $"{name}_{tag}_{mbps:F0}M.mp4");

    // 声音：系统把这一段转成 48 kHz 双声道 PCM 的 WAV
    var sw = Stopwatch.StartNew();
    short[]? pcm = null;
    try
    {
        var input = await StorageFile.GetFileFromPathAsync(video);
        var folder = await StorageFolder.GetFolderFromPathAsync(outDir);
        var wav = await folder.CreateFileAsync($"{name}_audio.wav", CreationCollisionOption.ReplaceExisting);
        var prof = MediaEncodingProfile.CreateWav(AudioEncodingQuality.High);
        prof.Audio = AudioEncodingProperties.CreatePcm(48000, 2, 16);
        var tr = new MediaTranscoder { TrimStartTime = TimeSpan.FromSeconds(start), TrimStopTime = TimeSpan.FromSeconds(end) };
        var prep = await tr.PrepareFileTranscodeAsync(input, wav, prof);
        if (prep.CanTranscode)
        {
            await prep.TranscodeAsync();
            var bytes = await File.ReadAllBytesAsync(wav.Path);
            var info = ShowAudio.ReadWav(bytes);
            pcm = ShowAudio.Samples(bytes, info).ToArray();
        }
        else Console.WriteLine($"  没有声音：{prep.FailureReason}");
    }
    catch (Exception ex) { Console.WriteLine($"  声音出错：{ex.Message}"); }
    double audioSec = sw.Elapsed.TotalSeconds;

    // 跳到开头前面一点，读到开头那一帧
    // 有的视频（HEVC）跳过去会落在后面的关键帧上：往前多跳一点，直到读到的第一帧不晚于开头
    double back = 0.001;
    while (true)
    {
        reader.Seek(TimeSpan.FromSeconds(Math.Max(0, start - back)));
        var t1 = reader.ReadFrame(null);
        if (t1 is null || t1.Value.TotalSeconds <= start + 0.5 / reader.Fps || start - back <= 0) break;
        back = back < 1 ? 1 : back * 2;
    }
    reader.Seek(TimeSpan.FromSeconds(Math.Max(0, start - back)));
    Console.WriteLine($"  往前跳了 {back:F3} 秒");
    var pool = new Stack<CanvasRenderTarget>();
    var poolLock = new object();
    var startTs = TimeSpan.FromSeconds(start);
    var endTs = TimeSpan.FromSeconds(end);
    double half = 0.5 / fps;
    TimeSpan? firstTs = null;
    int frameCount = 0;
    bool done = false;
    double renderMs = 0;

    var vprops = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)ow, (uint)oh);
    var (num, den) = Rate(fps);
    vprops.FrameRate.Numerator = num; vprops.FrameRate.Denominator = den;
    // 交给编码器的是内存里的 BGRA：每行从上往下（不设的话系统当作从下往上，画面上下颠倒）
    if (Environment.GetEnvironmentVariable("GPU_SAMPLE") != "1")
        vprops.Properties[new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6")] = (uint)(ow * 4);
    var vdesc = new VideoStreamDescriptor(vprops);
    var mss = pcm is null ? new MediaStreamSource(vdesc)
        : new MediaStreamSource(vdesc, new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(48000, 2, 16)));
    mss.Duration = TimeSpan.FromSeconds(end - start);
    mss.BufferTime = TimeSpan.Zero;
    byte[]? audio = pcm is null ? null : MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
    const int chunkFrames = 4800;
    int nextChunk = 0;
    Exception? error = null;
    mss.SampleRequested += (_, e) =>
    {
        try
        {
            if (e.Request.StreamDescriptor is AudioStreamDescriptor)
            {
                const int chunkBytes = chunkFrames * 4;
                long at = (long)nextChunk * chunkBytes;
                if (audio is null || at >= audio.Length) return;
                int len = (int)Math.Min(chunkBytes, audio.Length - at);
                var s = MediaStreamSample.CreateFromBuffer(audio.AsBuffer((int)at, len), TimeSpan.FromTicks((long)(nextChunk * (double)chunkFrames / 48000 * TimeSpan.TicksPerSecond)));
                s.Duration = TimeSpan.FromTicks((long)(len / 4.0 / 48000 * TimeSpan.TicksPerSecond));
                nextChunk++;
                e.Request.Sample = s;
                return;
            }
            if (done) return;
            MediaStreamSample? sample = null;
            while (sample is null)
            {
                var t0 = Stopwatch.GetTimestamp();
                var ts = reader.ReadFrame((bmp, ts) =>
                {
                    if (ts.TotalSeconds < start - half || ts >= endTs) return;
                    CanvasRenderTarget target;
                    lock (poolLock) if (!pool.TryPop(out target!)) target = new CanvasRenderTarget(device, ow, oh, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
                    if (Environment.GetEnvironmentVariable("SYNC_SRC") == "1") bmp.GetPixelColors(0, 0, 1, 1);
                    var fx = EditPipeline.Build(bmp, w, h, recipe, applyCrop: true, 1.0, out var _sz);
                    using (var ds = target.CreateDrawingSession())
                    {
                        ds.Clear(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                        ds.DrawImage(fx);
                    }
                    Sync(target);
                    if (Environment.GetEnvironmentVariable("LOG_BLACK") == "1")
                    {
                        var cs = target.GetPixelColors(ow / 2 - 8, oh / 2 - 8, 16, 16);
                        bool blk = cs.All(c => c.R < 8 && c.G < 8 && c.B < 8);
                        Console.Write(blk ? $"[B {ts.TotalSeconds:F3}]" : $"[{ts.TotalSeconds:F3}]");
                    }
                    if (firstTs is null) { var c0 = bmp.GetPixelColors((int)bmp.SizeInPixels.Width / 2, (int)bmp.SizeInPixels.Height / 2, 1, 1)[0]; Console.WriteLine($"  帧格式 {bmp.Format} {bmp.AlphaMode} 中间像素 {c0}"); }
                    firstTs ??= ts;
                    var rel = ts - firstTs.Value;
                    bool cpu = Environment.GetEnvironmentVariable("GPU_SAMPLE") != "1";
                    sample = cpu
                        ? MediaStreamSample.CreateFromBuffer(target.GetPixelBytes().AsBuffer(), rel)
                        : MediaStreamSample.CreateFromDirect3D11Surface(target, rel);
                    if (cpu) lock (poolLock) pool.Push(target);   // 已经读回内存了，画面马上能再用
                    sample.Duration = TimeSpan.FromSeconds(1 / fps);
                    if (!cpu && Environment.GetEnvironmentVariable("NO_POOL") != "1") sample.Processed += (_, _) => { lock (poolLock) pool.Push(target); };
                    frameCount++;
                });
                renderMs += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (ts is null || ts >= endTs) { done = sample is null; if (sample is null) return; break; }
            }
            e.Request.Sample = sample;
        }
        catch (Exception ex) { error = ex; }
    };

    var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
    profile.Video!.Width = (uint)ow;
    profile.Video.Height = (uint)oh;
    profile.Video.Bitrate = (uint)(mbps * 1_000_000);
    profile.Video.FrameRate.Numerator = num; profile.Video.FrameRate.Denominator = den;
    profile.Audio = pcm is null ? null : AudioEncodingProperties.CreateAac(48000, 2, 192_000);
    var outFolder = await StorageFolder.GetFolderFromPathAsync(outDir);
    var outFile = await outFolder.CreateFileAsync(Path.GetFileName(file), CreationCollisionOption.ReplaceExisting);
    sw.Restart();
    using (var stream = await outFile.OpenAsync(FileAccessMode.ReadWrite))
    {
        var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
        var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, stream, profile);
        if (!prep.CanTranscode) throw new Exception($"不能编码：{prep.FailureReason}");
        await prep.TranscodeAsync();
    }
    double encSec = sw.Elapsed.TotalSeconds;
    if (error is not null) Console.WriteLine($"  出错：{error}");
    long bytesOut = new FileInfo(file).Length;
    double len = end - start;
    Console.WriteLine($"{name}\texport-{tag}-{mbps}M\t{w}x{h}->{ow}x{oh}\t{fps:F2} fps\tclip {len:F1}s\tframes {frameCount}\tfirst {firstTs?.TotalSeconds:F3}s (want {start:F3})\taudio {(pcm is null ? "none" : $"{pcm.Length / 2 / 48000.0:F2}s")} {audioSec:F1}s\tencode {encSec:F1}s ({len / encSec:F1}x realtime)\trender {renderMs / 1000:F1}s\t{bytesOut / 1e6:F1} MB ({bytesOut * 8 / len / 1e6:F1} Mbps)\ttotal {total.Elapsed.TotalSeconds:F1}s");
}

static (uint, uint) Rate(double fps)
{
    foreach (var (n, d) in new (uint, uint)[] { (24000, 1001), (30000, 1001), (60000, 1001) })
        if (Math.Abs(fps - n / (double)d) < 0.02) return (n, d);
    return ((uint)Math.Round(fps * 1000), 1000);
}
