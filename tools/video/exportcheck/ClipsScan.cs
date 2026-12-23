// --clips-scan <输出文件夹> [--photos-only]：1080p、硬件编码，导出一段夹着好几段片段的回忆（ffmpeg 生成的视频：H.264 1080p30、
// HEVC 1080p60 竖拍、HEVC 4K30 等，片段接片段、片段接照片都有），再用 scan.py 逐帧找比前后暗很多的帧（编码器读到没画完的画面会是黑帧）。
// 2026-12-08：实况特效的渲染里发现硬件编码器不等显卡画完就读画面（一串黑帧）；回忆导出每帧画完已经读回一个像素等显卡（3f81ae6），这里核对片段也没问题。
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Video;
using SmartPhoto.Imaging;
using Windows.Graphics.Imaging;

static class ClipsScan
{
    public static async Task<int> RunAsync(string outDir, bool photosOnly, string ffmpeg)
    {
        Directory.CreateDirectory(outDir);
        var temp = Path.Combine(outDir, "temp");
        // 片段：都是亮的测试图（testsrc2 / mandelbrot），黑帧一眼就看得出来；关键帧 1 秒一个
        (string Name, string Args, double Sec)[] specs =
        [
            ("h264-1080p30", "-f lavfi -i testsrc2=s=1920x1080:r=30:d=8 -c:v libx264 -g 30 -pix_fmt yuv420p", 8),
            ("hevc-1080p60-portrait", "-f lavfi -i testsrc2=s=1920x1080:r=60:d=6 -c:v libx265 -x265-params log-level=error:keyint=60 -tag:v hvc1 -pix_fmt yuv420p", 6),
            ("hevc-4k30", "-f lavfi -i testsrc2=s=3840x2160:r=30:d=6 -c:v libx265 -x265-params log-level=error:keyint=30 -tag:v hvc1 -pix_fmt yuv420p", 6),
            ("h264-720p25", "-f lavfi -i mandelbrot=s=1280x720:r=25 -t 10 -c:v libx264 -g 25 -pix_fmt yuv420p", 10),
            ("h264-1080p60", "-f lavfi -i testsrc2=s=1920x1080:r=60:d=5 -c:v libx264 -g 60 -pix_fmt yuv420p", 5),
            ("hevc-1080p30", "-f lavfi -i mandelbrot=s=1920x1080:r=30 -t 7 -c:v libx265 -x265-params log-level=error:keyint=30 -tag:v hvc1 -pix_fmt yuv420p", 7),
        ];
        var clips = new List<MemoryClipSource>();
        foreach (var (name, a, sec) in specs)
        {
            string path = Path.Combine(outDir, $"clip-{name}.mp4");
            if (!File.Exists(path))
            {
                if (name.EndsWith("portrait"))
                {
                    string raw = Path.Combine(outDir, $"clip-{name}-raw.mp4");
                    Run(ffmpeg, $"-y -v error {a} \"{raw}\"");
                    Run(ffmpeg, $"-y -v error -display_rotation 90 -i \"{raw}\" -c copy \"{path}\"");
                }
                else Run(ffmpeg, $"-y -v error {a} \"{path}\"");
            }
            clips.Add(new MemoryClipSource(path, sec));
        }

        // 24 张：照片 P、片段 C；片段接片段（刚打开、刚跳过去就要画）、片段接照片都有。每张 2 秒（片段也占 2 秒）
        string pattern = photosOnly ? new string('P', 24) : "PCCPCPCCCPPCCPCPCCPCCCPP";
        var starts = Enumerable.Range(0, pattern.Length).Select(i => 2.0 + 2.0 * i).ToArray();
        var timeline = new ShowTimeline(2.0, starts, 2.0 + 2.0 * pattern.Length, 1.5);
        var clipSources = new MemoryClipSource?[pattern.Length];
        int k = 0;
        for (int i = 0; i < pattern.Length; i++) if (pattern[i] == 'C') clipSources[i] = clips[k++ % clips.Count];

        string mp4 = Path.Combine(outDir, photosOnly ? "scan-photos.mp4" : "scan-clips.mp4");
        var sw = Stopwatch.StartNew();
        var res = await MemoryVideoExporter.ExportAsync(
            new MemoryVideoRequest("逐帧核对", "片段", timeline, 0, (i, w, h, _) => Photo(i, w, h), null, false, null)
            { Clips = photosOnly ? null : clipSources },
            mp4, temp);
        Console.WriteLine($"{Path.GetFileName(mp4)}：{new ShowFrames(timeline).TotalSec:F1} 秒的视频，{sw.Elapsed.TotalSeconds:F1} 秒导完，读不出来的 {res.FailedPhotos}");
        return res.FailedPhotos == 0 ? 0 : 1;
    }

    // 4032×3024 的亮色渐变（按要的大小缩小）
    static Task<SoftwareBitmap?> Photo(int index, double maxW, double maxH)
    {
        int w = 4032, h = 3024;
        double s = Math.Min(1, Math.Min(maxW / w, maxH / h));
        w = Math.Max(2, (int)(w * s)); h = Math.Max(2, (int)(h * s));
        var px = new byte[w * h * 4];
        int hue = index * 47;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int at = (y * w + x) * 4;
                px[at] = (byte)(120 + (x * 120 / w + hue) % 120);
                px[at + 1] = (byte)(120 + (y * 120 / h + hue * 2) % 120);
                px[at + 2] = (byte)(120 + ((x + y) * 60 / (w + h) + hue * 3) % 120);
                px[at + 3] = 255;
            }
        var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
        sb.CopyFromBuffer(px.AsBuffer());
        return Task.FromResult<SoftwareBitmap?>(sb);
    }

    static void Run(string exe, string arguments)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false })!;
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"{exe} {arguments} 出错 {p.ExitCode}");
    }
}
