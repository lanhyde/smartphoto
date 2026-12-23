using Microsoft.Graphics.Canvas;

namespace ClipsProbe;

/// <summary>dotnet run -c Release -- --raw &lt;输出文件夹&gt; &lt;视频&gt; [秒]：GPU 读一帧，不转正、不裁，原样存（缩小 / 不缩小各一张），并打印前后几帧的时间。</summary>
public static class Raw
{
    /// <summary>--dump &lt;输出文件&gt; &lt;视频&gt; &lt;开始秒&gt; &lt;秒数&gt; &lt;宽&gt; &lt;高&gt;：GPU 读、画成小灰度图，每帧 8 字节时间（100ns）+ 宽×高 字节，给 python 和 ffmpeg 对帧号。</summary>
    public static void Dump(string outFile, string video, double start, double len, int w, int h)
    {
        var device = CanvasDevice.GetSharedDevice();
        using var r = new MfReader(video, 1920, 1080, gpu: device);
        Console.WriteLine($"  {Path.GetFileName(video)}：原 {r.NativeWidth}×{r.NativeHeight} 显示 {r.DisplayWidth}×{r.DisplayHeight} 转 {r.Rotation}° 输出 {r.Width}×{r.Height}");
        using var target = new CanvasRenderTarget(device, w, h, 96);
        using var f = File.Create(outFile);
        r.Seek(TimeSpan.FromSeconds(start));
        int n = 0;
        while (r.ReadFrame((bmp, t) =>
        {
            if (t.TotalSeconds < start - 1e-3 || t.TotalSeconds >= start + len) return;
            using (var ds = target.CreateDrawingSession()) ds.DrawImage(bmp, new Windows.Foundation.Rect(0, 0, w, h), bmp.Bounds);
            var px = target.GetPixelBytes();
            f.Write(BitConverter.GetBytes(t.Ticks));
            var g = new byte[w * h];
            for (int i = 0; i < g.Length; i++) g[i] = px[i * 4 + 1];
            f.Write(g);
            n++;
        }) is { } t && t.TotalSeconds < start + len) { }
        Console.WriteLine($"  写了 {n} 帧");
    }

    public static async Task RunAsync(string outDir, string video, double at)
    {
        Directory.CreateDirectory(outDir);
        var device = CanvasDevice.GetSharedDevice();
        foreach (bool scale in new[] { false, true })
        {
            using var r = scale ? new MfReader(video, 1080, 1920, gpu: device) : new MfReader(video, gpu: device);
            using var target = new CanvasRenderTarget(device, r.Width, r.Height, 96);
            r.Seek(TimeSpan.FromSeconds(at));
            var times = new List<double>();
            bool done = false;
            while (!done && r.ReadFrame((bmp, t) =>
            {
                times.Add(t.TotalSeconds);
                if (t.TotalSeconds < at - 1e-3) return;
                using (var ds = target.CreateDrawingSession()) ds.DrawImage(bmp);
                done = true;
            }) is not null) { }
            Console.WriteLine($"  {(scale ? "缩小" : "原样")} {r.Width}×{r.Height}：读到的时间 {string.Join(" ", times.TakeLast(4).Select(x => x.ToString("F4")))}");
            await target.SaveAsync(Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(video)}-raw-{(scale ? "scaled" : "full")}.png"));
        }
    }
}
