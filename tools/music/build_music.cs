#:project ../../SmartPhoto.Core/SmartPhoto.Core.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// 回忆配乐的曲库（docs/design/memories.md 5.1、5.2）：把下载好的曲子重新编码成 AAC 112 kbps（.m4a），
// 算出节拍（BPM、第一拍），写 Assets/music/tracks.json（连同来源、许可证、署名）。开发时跑一次，应用运行时不分析音频。
//
//   dotnet run --file tools/music/build_music.cs -- tools/music/picks.json <下载的 mp3 文件夹> Assets/music
// （picks.json 里的 Url 就是下载地址；换曲子时改它、重新下载、再跑这个）
//
// picks.json：[{ "Mood": "温馨", "Title": "Carefree", "Bpm": "96", "Url": "https://incompetech.com/…/Carefree.mp3" }, …]
// 需要 ffmpeg（PATH 里）。节拍：解码成 11025 Hz 单声道 → 能量的正向变化（onset）曲线 → 在目录给的 BPM 附近做自相关定准 →
// 按拍子的相位找第一拍。算出来的值仍然要在应用里听一遍核对（第 3 步记录）。
using System.Diagnostics;
using System.Text.Json;
using SmartPhoto.Core.Music;

const int Rate = 11025;   // 分析节拍用的采样率
var (picksPath, srcDir, outDir) = (args[0], args[1], args[2]);
Directory.CreateDirectory(outDir);
var picks = JsonSerializer.Deserialize<Pick[]>(File.ReadAllText(picksPath))!;
var moods = new Dictionary<string, MusicMood>
{
    ["温馨"] = MusicMood.Warm, ["欢快"] = MusicMood.Cheerful, ["舒缓"] = MusicMood.Calm, ["怀旧"] = MusicMood.Nostalgic, ["激昂"] = MusicMood.Epic,
};
var tracks = new List<MusicTrack>();
foreach (var p in picks)
{
    var srcName = Uri.UnescapeDataString(p.Url.Split('/')[^1]);
    var src = Path.Combine(srcDir, srcName);
    var id = Slug(p.Title);
    var dst = Path.Combine(outDir, id + ".m4a");
    // AAC 112 kbps 立体声（Windows 自带解码，音质和 128 kbps MP3 相当、小一成多）；去掉内嵌的封面图和标签（署名在清单里）
    Run("ffmpeg", $"-y -loglevel error -i \"{src}\" -map 0:a -map_metadata -1 -ac 2 -ar 44100 -c:a aac -b:a 112k -movflags +faststart \"{dst}\"");
    var pcm = Decode(dst);
    double duration = pcm.Length / (double)Rate;
    var (bpm, firstBeat, confidence) = Beats(pcm, double.Parse(p.Bpm));
    tracks.Add(new MusicTrack
    {
        Id = id, Title = p.Title, Artist = "Kevin MacLeod", Mood = moods[p.Mood], File = id + ".m4a",
        Bpm = Math.Round(bpm, 2), DurationSec = Math.Round(duration, 2), FirstBeatSec = Math.Round(firstBeat, 3), BeatConfidence = Math.Round(confidence, 2),
        Source = p.Url, License = "CC BY 4.0", LicenseUrl = "https://creativecommons.org/licenses/by/4.0/",
        Credit = $"{p.Title} Kevin MacLeod (incompetech.com)\nLicensed under Creative Commons: By Attribution 4.0\nhttps://creativecommons.org/licenses/by/4.0/",
        Downloaded = DateTime.Today.ToString("yyyy-MM-dd"),
    });
    Console.WriteLine($"{p.Mood} {p.Title,-38} {new FileInfo(dst).Length / 1048576.0,5:F1} MB  {duration,6:F1} s  目录 {p.Bpm,4} → {bpm,7:F2} BPM  第一拍 {firstBeat,6:F3} s  可信度 {confidence:F2}");
}
File.WriteAllText(Path.Combine(outDir, "tracks.json"), MusicLibrary.Serialize(tracks));
Console.WriteLine($"{tracks.Count} 首，共 {tracks.Sum(t => new FileInfo(Path.Combine(outDir, t.File)).Length) / 1048576.0:F1} MB");

static string Slug(string title) =>
    string.Concat(title.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')).Replace("--", "-").Trim('-');

static void Run(string exe, string arguments)
{
    using var proc = Process.Start(new ProcessStartInfo(exe, arguments) { RedirectStandardError = true, UseShellExecute = false })!;
    var err = proc.StandardError.ReadToEnd();
    proc.WaitForExit();
    if (proc.ExitCode != 0) throw new Exception($"{exe} 失败：{err}");
}

static float[] Decode(string path)
{
    var psi = new ProcessStartInfo("ffmpeg", $"-loglevel error -i \"{path}\" -f f32le -ac 1 -ar {Rate} -")
    { RedirectStandardOutput = true, UseShellExecute = false };
    using var proc = Process.Start(psi)!;
    using var ms = new MemoryStream();
    proc.StandardOutput.BaseStream.CopyTo(ms);
    proc.WaitForExit();
    var bytes = ms.ToArray();
    var samples = new float[bytes.Length / 4];
    Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 4);
    return samples;
}

/// <summary>
/// 节拍：每 128 个采样（约 11.6 ms）一帧，算 1024 窗口的能量；onset = 对数能量的正向差分。
/// 在目录 BPM 的 ±4% 里每 0.01 BPM、每个相位，把整首歌拍点上的 onset 加起来，取最大的（BPM 和相位一起定）；
/// 第一拍 = 音乐开始（能量超过阈值）以后的第一个拍点。
/// 可信度 = 最佳相位的分数 ÷ 所有相位的平均分（越大越清楚，1 左右表示拍子不明显）。
/// </summary>
static (double Bpm, double FirstBeat, double Confidence) Beats(float[] pcm, double catalogBpm)
{
    const int hop = 128, win = 1024;   // 每帧约 11.6 ms
    double fps = Rate / (double)hop;
    int frames = Math.Max(0, (pcm.Length - win) / hop);
    var energy = new double[frames];
    for (int f = 0; f < frames; f++)
    {
        double e = 0;
        for (int i = 0; i < win; i++) { double s = pcm[f * hop + i]; e += s * s; }
        energy[f] = Math.Log(1e-9 + e);
    }
    var onset = new double[frames];
    for (int f = 1; f < frames; f++) onset[f] = Math.Max(0, energy[f] - energy[f - 1]);

    // 拍点上的 onset 之和（拍点在帧之间时线性插值）。整首歌一起算：速度差 1%，一百多拍以后就对不上了，分数会掉下来，
    // 所以比自相关准（自相关的峰落在整数帧上，BPM 被量化成 2584 / 帧数，第一版就是这样错的）
    double Comb(double period, double phase)
    {
        double s = 0;
        for (double t = phase; t < frames - 1; t += period)
        {
            int i = (int)t;
            double w = t - i;
            s += (1 - w) * onset[i] + w * onset[i + 1];
        }
        return s;
    }
    const int steps = 48;
    double best = catalogBpm, bestPhase = 0, bestScore = double.MinValue;
    for (double b = catalogBpm * 0.96; b <= catalogBpm * 1.04 + 1e-9; b += 0.01)
    {
        double period = fps * 60 / b;
        for (int k = 0; k < steps; k++)
        {
            double phase = period * k / steps;
            double sc = Comb(period, phase);
            if (sc > bestScore) { bestScore = sc; best = b; bestPhase = phase; }
        }
    }
    // 定好的 BPM 下所有相位的平均分：可信度 = 最佳 ÷ 平均（1 左右表示拍子不清楚）
    double bestPeriod = fps * 60 / best, sum = 0;
    for (int k = 0; k < steps; k++) sum += Comb(bestPeriod, bestPeriod * k / steps);
    double confidence = bestScore / (sum / steps);
    double catalogScore = Enumerable.Range(0, steps).Max(k => Comb(fps * 60 / catalogBpm, fps * 60 / catalogBpm * k / steps));
    Console.Error.WriteLine($"    目录 BPM 的最佳分 {catalogScore / bestScore:P0}（相对找到的）");
    double period0 = bestPeriod;

    // 音乐开始：能量第一次超过「最大能量 − 40 dB」
    double max = energy.Max(), threshold = max - Math.Log(1e4);
    int start = Array.FindIndex(energy, e => e > threshold);
    double first = bestPhase;
    while (first + period0 * 0.5 < start) first += period0;
    return (best, first / fps, confidence);
}


record Pick(string Mood, string Title, string Bpm, string Url);
