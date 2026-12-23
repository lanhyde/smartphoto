// 回忆里放视频片段第 0 步的试做（docs/design/memory-clips.md 第 11 节）。只用生成的视频，不读图库。
//
// dotnet run -c Release -- <输出文件夹> <视频>...
//   ① Source Reader 从 3 秒处读 6 秒（导出一段片段要的帧），量时间，存几帧 PNG（转正）给 ffmpeg 对照；硬件解码 / 软件解码各一次
//   ② 对照：MediaComposition.GetThumbnailsAsync（查看器缩略图用的）取 30 帧要多久
//   ③ 放映：系统播放器打开 → 跳到 3 秒 → 出第一帧，各要多久（「提前 2 秒准备」够不够）
// dotnet run -c Release -- --score <tsv> <视频>...       ③ 每秒一帧的清晰度和动静（Score.cs），再用 pickstart.py 挑开始时间、和 1/3 处对照
// dotnet run -c Release -- --split <视频>...            时间花在哪儿（Split.cs）
// dotnet run -c Release -- --dump <文件> <视频> <开始秒> <秒数> <宽> <高>   每帧画成小灰度图，和 ffmpeg 对帧号（Raw.cs）
// dotnet run -c Release -- --raw <文件夹> <视频> [秒]    原样存一帧
using System.Diagnostics;
using ClipsProbe;
using Microsoft.Graphics.Canvas;
using Windows.Graphics.DirectX;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.UI;

if (args[0] == "--split") { await Split.RunAsync(args[1..]); return; }
if (args[0] == "--score") { Score.Run(args[1], args[2..].Select(Path.GetFullPath)); return; }
if (args[0] == "--dump") { Raw.Dump(args[1], Path.GetFullPath(args[2]), double.Parse(args[3]), double.Parse(args[4]), int.Parse(args[5]), int.Parse(args[6])); return; }
if (args[0] == "--raw") { await Raw.RunAsync(args[1], Path.GetFullPath(args[2]), args.Length > 3 ? double.Parse(args[3]) : 5.0); return; }
var outDir = Path.GetFullPath(args[0]);
Directory.CreateDirectory(outDir);
var device = CanvasDevice.GetSharedDevice();
const double ClipStart = 3.0, ClipLen = 6.0;
double[] saveAt = [0.0, 2.0, 5.9];

foreach (var video in args.Skip(1).Select(Path.GetFullPath))
{
    var name = Path.GetFileNameWithoutExtension(video);
    Console.WriteLine($"== {name}");
    // GPU：和 Win2D 共用设备，解出来直接画（转正、去掉填充），存几帧 PNG
    {
        var sw = Stopwatch.StartNew();
        using var reader = new MfReader(video, 1920, 1080, gpu: device);   // 输出已经转正、去掉填充
        double open = sw.Elapsed.TotalMilliseconds;
        int ow = reader.Width, oh = reader.Height;
        using var target = new CanvasRenderTarget(device, ow, oh, 96);
        sw.Restart();
        reader.Seek(TimeSpan.FromSeconds(ClipStart));
        int frames = 0, before = 0, saved = 0;
        var toSave = new List<(string, Color[])>();
        while (reader.ReadFrame((bmp, t) =>
        {
            double sec = t.TotalSeconds;
            if (sec < ClipStart - 1e-3 || sec >= ClipStart + ClipLen) return;
            using (var ds = target.CreateDrawingSession()) ds.DrawImage(bmp);
            if (saved < saveAt.Length && sec >= ClipStart + saveAt[saved] - 1e-3)
                toSave.Add(($"{name}-{saveAt[saved++]:0.0}.png", target.GetPixelColors()));
        }) is { } t)
        {
            if (t.TotalSeconds < ClipStart - 1e-3) { before++; continue; }
            if (t.TotalSeconds >= ClipStart + ClipLen) break;
            frames++;
        }
        target.GetPixelColors(0, 0, 1, 1);
        double read = sw.Elapsed.TotalMilliseconds;
        Console.WriteLine($"  GPU：原 {reader.NativeWidth}×{reader.NativeHeight}（显示 {reader.DisplayWidth}×{reader.DisplayHeight}）{reader.Fps:F0} 帧，转 {reader.Rotation}°，输出 {ow}×{oh}；" +
            $"打开 {open:F0} ms，读 {frames} 帧（跳过关键帧后的 {before} 帧）共 {read:F0} ms = 每帧 {read / Math.Max(1, frames):F1} ms");
        foreach (var (file, colors) in toSave)
        {
            using var png = CanvasBitmap.CreateFromColors(device, colors, ow, oh);
            await png.SaveAsync(Path.Combine(outDir, file));
        }
    }

    // ② MediaComposition 对照
    {
        var file = await StorageFile.GetFileFromPathAsync(video);
        var sw = Stopwatch.StartNew();
        var comp = new MediaComposition();
        comp.Clips.Add(await MediaClip.CreateFromFileAsync(file));
        var times = Enumerable.Range(0, 30).Select(i => TimeSpan.FromSeconds(ClipStart + i / 30.0)).ToList();
        var thumbs = await comp.GetThumbnailsAsync(times, 960, 540, VideoFramePrecision.NearestFrame);
        Console.WriteLine($"  MediaComposition 取 30 帧：{sw.Elapsed.TotalMilliseconds:F0} ms（{thumbs.Count} 帧）");
        foreach (var th in thumbs) th.Dispose();
    }

    // ③ 播放器准备
    {
        var sw = Stopwatch.StartNew();
        var opened = new TaskCompletionSource<double>();
        var seeked = new TaskCompletionSource<double>();
        var frame = new TaskCompletionSource<double>();
        var player = new MediaPlayer { IsMuted = true, IsVideoFrameServerEnabled = true, AutoPlay = false };
        player.CommandManager.IsEnabled = false;
        player.MediaOpened += (p, _) => { opened.TrySetResult(sw.Elapsed.TotalMilliseconds); p.PlaybackSession.Position = TimeSpan.FromSeconds(ClipStart); };
        player.MediaFailed += (_, e) => { opened.TrySetException(new Exception(e.ErrorMessage)); };
        player.PlaybackSession.SeekCompleted += (s, _) => { if (seeked.TrySetResult(sw.Elapsed.TotalMilliseconds)) player.Play(); };
        player.VideoFrameAvailable += (_, _) => frame.TrySetResult(sw.Elapsed.TotalMilliseconds);
        player.Source = MediaSource.CreateFromUri(new Uri(video));
        try
        {
            var o = await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var s = await seeked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var f = await frame.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Console.WriteLine($"  播放器：打开 {o:F0} ms，跳到 {ClipStart} 秒 {s:F0} ms，第一帧 {f:F0} ms；跳完的位置 {player.PlaybackSession.Position.TotalSeconds:F2} 秒");
        }
        catch (Exception ex) { Console.WriteLine($"  播放器：{ex.Message}"); }
        player.Dispose();
    }
}
