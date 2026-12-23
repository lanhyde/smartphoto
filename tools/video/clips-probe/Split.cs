using System.Diagnostics;
using Microsoft.Graphics.Canvas;
using Windows.Graphics.DirectX;

namespace ClipsProbe;

/// <summary>
/// 时间花在哪儿：同一段（3 秒起 6 秒）先走显卡（解码 + 转颜色 + 画，不经过内存），再分别只解码（NV12 不转颜色）、解码 + 转 BGRX（简单 / 高级视频处理）、再加复制、再加传到 GPU。
/// dotnet run -c Release -- --split &lt;视频&gt;...
/// </summary>
public static class Split
{
    public static Task RunAsync(string[] videos)
    {
        var device = CanvasDevice.GetSharedDevice();
        foreach (var video in videos.Select(Path.GetFullPath))
        {
            Console.WriteLine($"== {Path.GetFileName(video)}");
            foreach (bool scale in new[] { false, true })
            {
                try
                {
                    using var r = scale ? new MfReader(video, 1920, 1920, gpu: device) : new MfReader(video, gpu: device);
                    using var target = new CanvasRenderTarget(device, r.Width, r.Height, 96);
                    var sw = Stopwatch.StartNew();
                    r.Seek(TimeSpan.FromSeconds(3));
                    int n = 0, skipped = 0;
                    while (r.ReadFrame((bmp, t) =>
                    {
                        if (t.TotalSeconds < 3 - 1e-3) return;
                        using var ds = target.CreateDrawingSession();
                        ds.DrawImage(bmp);
                    }) is { } t && t.TotalSeconds < 9)
                    {
                        if (t.TotalSeconds < 3 - 1e-3) { skipped++; continue; }
                        n++;
                    }
                    target.GetPixelColors(0, 0, 1, 1);
                    Console.WriteLine($"  GPU：解码 + 转颜色{(scale ? " + 缩小" : "")} + 画  {r.Width}×{r.Height}  {n} 帧（前面跳过 {skipped}）{sw.ElapsedMilliseconds} ms");
                }
                catch (Exception ex) { Console.WriteLine($"  GPU{(scale ? " 缩小" : "")}：{ex.GetType().Name} {ex.HResult:X8} {ex.Message}"); }
            }
            foreach (var (label, nv12, simple, copy, upload, scale) in new (string, bool, bool, bool, bool, bool)[]
            {
                ("只解码（NV12）", true, false, false, false, false),
                ("+ 转 BGRX（简单）", false, true, false, false, false),
                ("+ 转 BGRX（高级、缩到 1080p 以内）", false, false, false, false, true),
                ("+ 复制出来", false, false, true, false, true),
                ("+ 传到 GPU", false, false, true, true, true),
            })
            {
                MfReader.Nv12 = nv12; MfReader.SimpleProcessing = simple;
                try
                {
                    using var r = scale ? new MfReader(video, 1920, 1920) : new MfReader(video);
                    var bytes = new byte[Math.Max(1, r.Width * r.Height * 4)];
                    using var bmp = upload ? CanvasBitmap.CreateFromBytes(device, bytes, r.Width, r.Height, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Ignore) : null;
                    var sw = Stopwatch.StartNew();
                    r.Seek(TimeSpan.FromSeconds(3));
                    int n = 0;
                    while (r.ReadFrame(bytes, copy) is { } t && t.TotalSeconds < 9)
                    {
                        if (t.TotalSeconds < 3 - 1e-3) continue;
                        n++;
                        bmp?.SetPixelBytes(bytes);
                    }
                    Console.WriteLine($"  {label,-28} {r.Width}×{r.Height}  {n} 帧 {sw.ElapsedMilliseconds} ms");
                }
                catch (Exception ex) { Console.WriteLine($"  {label}：{ex.Message}"); }
            }
        }
        MfReader.Nv12 = MfReader.SimpleProcessing = false;
        return Task.CompletedTask;
    }
}
