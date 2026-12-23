using System.Diagnostics;
using Microsoft.Graphics.Canvas;

namespace ClipsProbe;

/// <summary>
/// 第 0 步 ③：每 1 秒取一帧小图（转正后长边 256，最多 60 帧），算清晰度（拉普拉斯方差，和重复项、精选同一种）和与上一帧的差别（动静）。
/// dotnet run -c Release -- --score &lt;输出 tsv&gt; &lt;视频&gt;...    每行：视频、时间、清晰度、动静；最后打印每段花的时间。
/// </summary>
public static class Score
{
    public const int LongSide = 256, MaxSamples = 60;

    public static void Run(string outFile, IEnumerable<string> videos)
    {
        var device = CanvasDevice.GetSharedDevice();
        using var tsv = new StreamWriter(outFile);
        tsv.WriteLine("video\tt\tsharp\tmotion\tduration");
        foreach (var video in videos)
        {
            var sw = Stopwatch.StartNew();
            using var r = new MfReader(video, LongSide, LongSide, gpu: device);
            double dur = r.Duration.TotalSeconds;
            int n = Math.Clamp((int)Math.Floor(dur), 1, MaxSamples);
            using var target = new CanvasRenderTarget(device, r.Width, r.Height, 96);
            byte[]? prev = null;
            for (int i = 0; i < n; i++)
            {
                double at = (i + 0.5) * dur / n;
                r.Seek(TimeSpan.FromSeconds(at));
                bool got = false;
                while (!got && r.ReadFrame((bmp, t) =>
                {
                    if (t.TotalSeconds < at - 0.02) return;
                    using (var ds = target.CreateDrawingSession()) ds.DrawImage(bmp);
                    got = true;
                }) is not null) { }
                if (!got) break;
                var px = target.GetPixelBytes();
                var gray = new byte[r.Width * r.Height];
                for (int k = 0; k < gray.Length; k++)
                    gray[k] = (byte)((px[k * 4 + 2] * 77 + px[k * 4 + 1] * 150 + px[k * 4] * 29) >> 8);
                double sharp = Laplacian(gray, r.Width, r.Height);
                double motion = prev is null ? double.NaN : MeanAbsDiff(prev, gray);
                prev = gray;
                tsv.WriteLine($"{Path.GetFileName(video)}\t{at:F2}\t{sharp:F1}\t{motion:F2}\t{dur:F2}");
            }
            Console.WriteLine($"  {Path.GetFileName(video)}：{dur:F0} 秒，{r.Width}×{r.Height}，取 {n} 帧 {sw.ElapsedMilliseconds} ms");
        }
    }

    // 和 SmartPhoto.Core.Duplicates.Sharpness.LaplacianVariance 一样
    private static double Laplacian(byte[] g, int w, int h)
    {
        double sum = 0, sum2 = 0; long n = 0;
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int k = y * w + x;
                double l = g[k - 1] + g[k + 1] + g[k - w] + g[k + w] - 4.0 * g[k];
                sum += l; sum2 += l * l; n++;
            }
        double mean = sum / n;
        return Math.Max(0, sum2 / n - mean * mean);
    }

    private static double MeanAbsDiff(byte[] a, byte[] b)
    {
        long s = 0;
        for (int i = 0; i < a.Length; i++) s += Math.Abs(a[i] - b[i]);
        return s / (double)a.Length;
    }
}
