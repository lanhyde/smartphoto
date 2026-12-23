// 回忆导出 MP4 第 0 步的试做（docs/design/memory-export.md 第 11 节）。
// 生成 25 张 4032×3024 的测试照片（每 4 张一张竖的），按放映的样子（标题卡 3 秒、每张 3.5 秒、0.45 秒淡入、推拉、最后 1 秒变黑）
// 用 Win2D 一帧一帧画，交给 MediaStreamSource + MediaTranscoder 编成 H.264 + AAC 的 MP4。不读图库。
//
// dotnet run -c Release -- <输出文件夹> [曲子.m4a] [--bytes] [--sw] [--720]
//   --bytes：每帧读回内存再交给编码器（默认直接交 GPU 上的画面）
//   --sw：不用硬件编码
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

var outDir = Path.GetFullPath(args[0]);
var music = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
bool bytesMode = args.Contains("--bytes"), software = args.Contains("--sw"), hd720 = args.Contains("--720");
int W = hd720 ? 1280 : 1920, H = hd720 ? 720 : 1080;
const int Fps = 30, Photos = 25;
const double TitleSec = 3.0, SlideSec = 3.5, FadeIn = 0.45, EndHold = 1.0, KbZoom = 1.08;
double total = TitleSec + Photos * SlideSec + EndHold;
int frameCount = (int)Math.Round(total * Fps);
Directory.CreateDirectory(outDir);
var device = CanvasDevice.GetSharedDevice();
var White = Color.FromArgb(255, 255, 255, 255);
var Black = Color.FromArgb(255, 0, 0, 0);

// ---------- 测试照片 ----------
var srcDir = Path.Combine(outDir, "src");
Directory.CreateDirectory(srcDir);
var sw = Stopwatch.StartNew();
for (int i = 0; i < Photos; i++)
{
    var p = Path.Combine(srcDir, $"{i:00}.jpg");
    if (File.Exists(p)) continue;
    bool portrait = i % 4 == 3;
    int w = portrait ? 3024 : 4032, h = portrait ? 4032 : 3024;
    using var rt = new CanvasRenderTarget(device, w, h, 96);
    using (var ds = rt.CreateDrawingSession())
    {
        var rng = new Random(i);
        Color C() => Color.FromArgb(255, (byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
        using var grad = new Microsoft.Graphics.Canvas.Brushes.CanvasLinearGradientBrush(device, C(), C())
        { StartPoint = new Vector2(0, 0), EndPoint = new Vector2(w, h) };
        ds.FillRectangle(0, 0, w, h, grad);
        for (int k = 0; k < 40; k++) ds.FillCircle(rng.Next(w), rng.Next(h), rng.Next(50, 400), C());
        for (int x = 0; x < w; x += 200) ds.DrawLine(x, 0, x, h, White, 3);
        ds.DrawText($"{i + 1}", w / 2f, h / 2f, White,
            new CanvasTextFormat { FontSize = 900, HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center });
    }
    await rt.SaveAsync(p, CanvasBitmapFileFormat.Jpeg, 0.9f);
}
Console.WriteLine($"测试照片：{sw.Elapsed.TotalSeconds:F1} 秒");

// ---------- 按画面大小解码（和应用一样用 WIC 缩小解码） ----------
long renderTicks = 0, decodeTicks = 0;
async Task<CanvasBitmap> DecodeAsync(int i)
{
    var t0 = Stopwatch.GetTimestamp();
    var file = await StorageFile.GetFileFromPathAsync(Path.Combine(srcDir, $"{i:00}.jpg"));
    using var stream = await file.OpenReadAsync();
    var dec = await BitmapDecoder.CreateAsync(stream);
    double s = Math.Min(1, Math.Min(W * KbZoom / dec.OrientedPixelWidth, H * KbZoom / dec.OrientedPixelHeight));
    var tf = new BitmapTransform
    {
        ScaledWidth = (uint)Math.Max(1, Math.Round(dec.OrientedPixelWidth * s)),
        ScaledHeight = (uint)Math.Max(1, Math.Round(dec.OrientedPixelHeight * s)),
        InterpolationMode = BitmapInterpolationMode.Fant,
    };
    using var sb = await dec.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, tf,
        ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
    var bmp = CanvasBitmap.CreateFromSoftwareBitmap(device, sb);
    Interlocked.Add(ref decodeTicks, Stopwatch.GetTimestamp() - t0);
    return bmp;
}
var cache = new Dictionary<int, Task<CanvasBitmap>>();
Task<CanvasBitmap> Photo(int i)
{
    lock (cache)
    {
        if (!cache.TryGetValue(i, out var t)) cache[i] = t = Task.Run(() => DecodeAsync(i));
        // 用过的扔掉：只留 i-1、i 和预先解码的 i+1
        foreach (var k in cache.Keys.Where(k => k < i - 1).ToList()) { if (cache[k].IsCompletedSuccessfully) cache[k].Result.Dispose(); cache.Remove(k); }
        if (i + 1 < Photos && !cache.ContainsKey(i + 1)) { int n = i + 1; cache[n] = Task.Run(() => DecodeAsync(n)); }
        return t;
    }
}

// ---------- 画一帧 ----------
var titleFmt = new CanvasTextFormat { FontFamily = "Microsoft YaHei UI", FontSize = H * 0.075f, HorizontalAlignment = CanvasHorizontalAlignment.Center };
var detailFmt = new CanvasTextFormat { FontFamily = "Microsoft YaHei UI", FontSize = H * 0.03f, HorizontalAlignment = CanvasHorizontalAlignment.Center };
var creditFmt = new CanvasTextFormat { FontFamily = "Microsoft YaHei UI", FontSize = H * 0.022f, HorizontalAlignment = CanvasHorizontalAlignment.Center };

void DrawPhoto(CanvasDrawingSession ds, CanvasBitmap bmp, int index, double local, float opacity)
{
    var size = bmp.SizeInPixels;
    double fit = Math.Min(W / (double)size.Width, H / (double)size.Height);
    double p = Math.Clamp(local / (SlideSec + FadeIn), 0, 1);
    bool zoomIn = index % 2 == 0;
    double zoom = zoomIn ? 1 + (KbZoom - 1) * p : KbZoom - (KbZoom - 1) * p;
    double ang = index % 8 * Math.PI / 4;
    double spare = (zoom - 1) / 2;
    double dx = Math.Cos(ang) * spare * W * (p - 0.5), dy = Math.Sin(ang) * spare * H * (p - 0.5);
    double s = fit * zoom;
    double x = (W - size.Width * s) / 2 + dx, y = (H - size.Height * s) / 2 + dy;
    ds.Transform = Matrix3x2.CreateScale((float)s) * Matrix3x2.CreateTranslation((float)x, (float)y);
    ds.DrawImage(bmp, new Rect(0, 0, size.Width, size.Height), new Rect(0, 0, size.Width, size.Height), opacity, CanvasImageInterpolation.Linear);
    ds.Transform = Matrix3x2.Identity;
}

async Task RenderAsync(CanvasRenderTarget rt, int frame)
{
    double t = frame / (double)Fps;
    CanvasBitmap? a = null, b = null;
    int slide = t < TitleSec ? -1 : Math.Min(Photos - 1, (int)((t - TitleSec) / SlideSec));
    if (slide < 0) a = await Photo(0);
    else
    {
        b = await Photo(slide);
        if (slide > 0 && t - (TitleSec + slide * SlideSec) < FadeIn) a = await Photo(slide - 1);
    }
    using var ds = rt.CreateDrawingSession();
    ds.Clear(Black);
    if (slide < 0)
    {
        DrawPhoto(ds, a!, 0, 0, 1);
        ds.FillRectangle(0, 0, W, H, Color.FromArgb(150, 0, 0, 0));
        ds.DrawText("测试之旅", W / 2f, H * 0.42f, White, titleFmt);
        ds.DrawText("2026年12月7日", W / 2f, H * 0.55f, Color.FromArgb(220, 255, 255, 255), detailFmt);
        return;
    }
    double start = TitleSec + slide * SlideSec, local = t - start;
    if (a is not null) DrawPhoto(ds, a, slide - 1, local + SlideSec, 1);
    DrawPhoto(ds, b!, slide, local, (float)Math.Clamp(local / FadeIn, 0, 1));
    if (t > total - 3)
        ds.DrawText("音乐：Heroic Age · Kevin MacLeod (incompetech.com) · CC BY 4.0", W / 2f, H * 0.93f, Color.FromArgb(200, 255, 255, 255), creditFmt);
    if (t > total - EndHold)
        ds.FillRectangle(0, 0, W, H, Color.FromArgb((byte)(255 * Math.Clamp((t - (total - EndHold)) / EndHold, 0, 1)), 0, 0, 0));
}

// ---------- 声音：曲子先转成 PCM（48 kHz 立体声 16 位），结尾 2 秒淡出 ----------
byte[]? pcm = null;
const int Rate = 48000, Ch = 2;
if (music is not null)
{
    sw.Restart();
    var wavPath = Path.Combine(outDir, "music.wav");
    File.Delete(wavPath);
    var inFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(music));
    var folder = await StorageFolder.GetFolderFromPathAsync(outDir);
    var wavFile = await folder.CreateFileAsync("music.wav", CreationCollisionOption.ReplaceExisting);
    var wavProfile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.High);
    wavProfile.Audio = AudioEncodingProperties.CreatePcm(Rate, Ch, 16);
    var tr = new MediaTranscoder();
    var prepWav = await tr.PrepareFileTranscodeAsync(inFile, wavFile, wavProfile);
    if (!prepWav.CanTranscode) throw new Exception("转不了 WAV：" + prepWav.FailureReason);
    await prepWav.TranscodeAsync();
    var wav = await File.ReadAllBytesAsync(wavPath);
    // 找 data 块
    int pos = 12, dataAt = -1, dataLen = 0;
    while (pos + 8 <= wav.Length)
    {
        var id = System.Text.Encoding.ASCII.GetString(wav, pos, 4);
        int len = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(pos + 4));
        if (id == "data") { dataAt = pos + 8; dataLen = Math.Min(len, wav.Length - dataAt); break; }
        pos += 8 + len + (len & 1);
    }
    int need = (int)(total * Rate) * Ch * 2;
    pcm = new byte[need];
    for (int o = 0; o < need; o += dataLen) System.Buffer.BlockCopy(wav, dataAt, pcm, o, Math.Min(dataLen, need - o)); // 短了就循环
    var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
    int fadeFrom = (int)((total - 2) * Rate);
    for (int f = fadeFrom; f < samples.Length / Ch; f++)
    {
        double g = 1 - (f - fadeFrom) / (2.0 * Rate);
        for (int c = 0; c < Ch; c++) samples[f * Ch + c] = (short)(samples[f * Ch + c] * Math.Max(0, g));
    }
    Console.WriteLine($"曲子转 PCM：{sw.Elapsed.TotalSeconds:F1} 秒（{wav.Length / 1e6:F1} MB）");
}

// ---------- MediaStreamSource ----------
var videoDesc = new VideoStreamDescriptor(VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)W, (uint)H));
videoDesc.EncodingProperties.FrameRate.Numerator = Fps;
videoDesc.EncodingProperties.FrameRate.Denominator = 1;
AudioStreamDescriptor? audioDesc = pcm is null ? null : new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(Rate, Ch, 16));
var mss = audioDesc is null ? new MediaStreamSource(videoDesc) : new MediaStreamSource(videoDesc, audioDesc);
mss.Duration = TimeSpan.FromSeconds(total);
mss.BufferTime = TimeSpan.Zero;

int nextFrame = 0, audioChunk = 0, poolMax = 0;
const int ChunkFrames = 4800;  // 0.1 秒
var pool = new Stack<CanvasRenderTarget>();

mss.SampleRequested += async (s, e) =>
{
    var req = e.Request;
    if (req.StreamDescriptor is AudioStreamDescriptor)
    {
        long at = (long)audioChunk * ChunkFrames * Ch * 2;
        if (at >= pcm!.Length) return;
        int len = (int)Math.Min(ChunkFrames * Ch * 2, pcm.Length - at);
        var sample = MediaStreamSample.CreateFromBuffer(pcm.AsBuffer((int)at, len), TimeSpan.FromSeconds(audioChunk * (double)ChunkFrames / Rate));
        sample.Duration = TimeSpan.FromSeconds(len / (Ch * 2.0) / Rate);
        audioChunk++;
        req.Sample = sample;
        return;
    }
    if (nextFrame >= frameCount) return;
    var deferral = req.GetDeferral();
    try
    {
        int f = nextFrame++;
        CanvasRenderTarget rt;
        lock (pool) rt = pool.Count > 0 ? pool.Pop() : new CanvasRenderTarget(device, W, H, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
        var t0 = Stopwatch.GetTimestamp();
        await RenderAsync(rt, f);
        var ts = TimeSpan.FromTicks((long)(f * (TimeSpan.TicksPerSecond / (double)Fps)));
        MediaStreamSample sample;
        if (bytesMode)
        {
            sample = MediaStreamSample.CreateFromBuffer(rt.GetPixelBytes().AsBuffer(), ts);
            lock (pool) pool.Push(rt);
        }
        else
        {
            sample = MediaStreamSample.CreateFromDirect3D11Surface(rt, ts);
            var held = rt;
            sample.Processed += (_, _) => { lock (pool) pool.Push(held); };
            poolMax = Math.Max(poolMax, f + 1 - nextFrame + 1);
        }
        Interlocked.Add(ref renderTicks, Stopwatch.GetTimestamp() - t0);
        sample.Duration = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / Fps);
        req.Sample = sample;
        if (f % 300 == 0) Console.Write($"\r帧 {f}/{frameCount}  ");
    }
    catch (Exception ex) { Console.WriteLine("\n画帧出错：" + ex); }
    finally { deferral.Complete(); }
};

// ---------- 编码 ----------
var profile = MediaEncodingProfile.CreateMp4(hd720 ? VideoEncodingQuality.HD720p : VideoEncodingQuality.HD1080p);
profile.Video!.Width = (uint)W;
profile.Video.Height = (uint)H;
profile.Video.Bitrate = hd720 ? 4_000_000u : 8_000_000u;
profile.Video.FrameRate.Numerator = Fps;
profile.Video.FrameRate.Denominator = 1;
profile.Audio = pcm is null ? null : AudioEncodingProperties.CreateAac(Rate, Ch, 192_000);

var name = $"probe-{(hd720 ? 720 : 1080)}-{(bytesMode ? "bytes" : "surface")}-{(software ? "sw" : "hw")}.mp4";
var outPath = Path.Combine(outDir, name);
File.Delete(outPath);
var outFolder = await StorageFolder.GetFolderFromPathAsync(outDir);
var outFile = await outFolder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
sw.Restart();
using (var outStream = await outFile.OpenAsync(FileAccessMode.ReadWrite))
{
    var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = !software };
    var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, outStream, profile);
    if (!prep.CanTranscode) { Console.WriteLine("不能编码：" + prep.FailureReason); return; }
    await prep.TranscodeAsync();
}
var elapsed = sw.Elapsed.TotalSeconds;
Console.WriteLine($"\r编码 {name}：{elapsed:F1} 秒（视频 {total:F1} 秒，{total / elapsed:F2} 倍速）；画帧 {renderTicks / (double)Stopwatch.Frequency:F1} 秒，解码 {decodeTicks / (double)Stopwatch.Frequency:F1} 秒");

// ---------- 核对文件 ----------
var len2 = new FileInfo(outPath).Length;
Console.WriteLine($"文件 {len2 / 1e6:F1} MB");
using (var fs = File.OpenRead(outPath))
{
    var hdr = new byte[16];
    long p2 = 0;
    var order = new List<string>();
    while (p2 < fs.Length)
    {
        fs.Position = p2;
        fs.ReadExactly(hdr, 0, 8);
        long size = BinaryPrimitives.ReadUInt32BigEndian(hdr);
        var type = System.Text.Encoding.ASCII.GetString(hdr, 4, 4);
        if (size == 1) { fs.ReadExactly(hdr, 8, 8); size = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8)); }
        if (size == 0) size = fs.Length - p2;
        order.Add($"{type}({size / 1024} KB)");
        p2 += size;
    }
    Console.WriteLine("顶层盒子：" + string.Join(" ", order));
}
var vp = await (await StorageFile.GetFileFromPathAsync(outPath)).Properties.GetVideoPropertiesAsync();
Console.WriteLine($"读回：{vp.Width}×{vp.Height}，{vp.Duration.TotalSeconds:F2} 秒，{vp.Bitrate / 1000} kbps");
