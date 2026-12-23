using System.Text;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Editing;

/// <summary>
/// 视频的剪头尾和去掉声音（docs/design/video-edit.md 第 3 节），编辑配方的一部分（<see cref="EditRecipe.Video"/>）。
/// 剪的时间是原视频上的毫秒；null = 那一头没剪。时长不存在这里（看的时候按视频的时长夹，见 <see cref="VideoTrim"/>）。
/// </summary>
public sealed record VideoSettings
{
    public static VideoSettings None { get; } = new();

    /// <summary>从原视频的这里开始（毫秒）；null = 从头。</summary>
    public int? TrimStartMs { get; init; }

    /// <summary>到原视频的这里结束（毫秒，不含）；null = 到最后。</summary>
    public int? TrimEndMs { get; init; }

    /// <summary>去掉声音：播放没声音，导出的文件没有音轨。</summary>
    public bool Muted { get; init; }

    [JsonIgnore]
    public bool IsTrimmed => TrimStartMs is not null || TrimEndMs is not null;

    [JsonIgnore]
    public bool IsIdentity => !IsTrimmed && !Muted;

    /// <summary>规范化：负数、0 开头当作没剪；结尾不早于开头 + <see cref="VideoTrim.MinMs"/>。（不知道时长，到最后的那一头由 <see cref="VideoTrim.Set"/> 去掉。）</summary>
    public VideoSettings Normalized()
    {
        int? start = TrimStartMs is > 0 and var s ? s : null;
        int? end = TrimEndMs is { } e ? Math.Max(e, (start ?? 0) + VideoTrim.MinMs) : null;
        return new VideoSettings { TrimStartMs = start, TrimEndMs = end, Muted = Muted };
    }
}

/// <summary>
/// 剪头尾的时间计算（docs/design/video-edit.md 第 5 节）：剪后留哪一段、剪后的时长、播放位置和原视频位置互换、按帧对齐。
/// 所有时间都是毫秒（double，帧的时间常常不是整毫秒）。
/// </summary>
public static class VideoTrim
{
    /// <summary>最短留 0.5 秒。</summary>
    public const int MinMs = 500;

    /// <summary>
    /// 剪后留的那一段 [Start, End)（原视频上的毫秒），按视频时长 <paramref name="durationMs"/> 夹好：
    /// 开头在 [0, 时长 − 0.5 秒]，结尾在 [开头 + 0.5 秒, 时长]。视频本来就不到 0.5 秒时就是整段。
    /// </summary>
    public static (double Start, double End) Range(VideoSettings v, double durationMs)
    {
        double dur = Math.Max(0, durationMs);
        if (dur <= MinMs) return (0, dur);
        double start = Math.Clamp(v.TrimStartMs ?? 0, 0, dur - MinMs);
        double end = Math.Clamp(v.TrimEndMs ?? dur, start + MinMs, dur);
        return (start, end);
    }

    /// <summary>剪后的时长（毫秒）：网格角上、大图顶上显示的就是它。</summary>
    public static double DurationMs(VideoSettings v, double durationMs)
    {
        var (s, e) = Range(v, durationMs);
        return e - s;
    }

    /// <summary>
    /// 拖把手：开头 / 结尾设到 <paramref name="startMs"/> / <paramref name="endMs"/>（原视频上的毫秒），返回新的设置。
    /// 夹到合法范围；拖回到头（≤ 1 毫秒）/ 到尾（离结尾 ≤ 1 毫秒）的那一头当作没剪（存 null，配方就回到「没改」）。去掉声音不变。
    /// </summary>
    public static VideoSettings Set(VideoSettings v, double startMs, double endMs, double durationMs)
    {
        double dur = Math.Max(0, durationMs);
        if (dur <= MinMs) return v with { TrimStartMs = null, TrimEndMs = null };
        double start = Math.Clamp(startMs, 0, dur - MinMs);
        double end = Math.Clamp(endMs, start + MinMs, dur);
        return v with
        {
            TrimStartMs = start <= 1 ? null : (int)Math.Round(start),
            TrimEndMs = end >= dur - 1 ? null : (int)Math.Round(end),
        };
    }

    /// <summary>剪后的播放位置（从剪的开头算）→ 原视频上的位置。</summary>
    public static double ToSource(VideoSettings v, double durationMs, double trimmedMs)
    {
        var (s, e) = Range(v, durationMs);
        return Math.Clamp(s + trimmedMs, s, e);
    }

    /// <summary>原视频上的位置 → 剪后的播放位置（夹到剪后那一段里）。</summary>
    public static double ToTrimmed(VideoSettings v, double durationMs, double sourceMs)
    {
        var (s, e) = Range(v, durationMs);
        return Math.Clamp(sourceMs, s, e) - s;
    }

    /// <summary>
    /// 按帧对齐：<paramref name="ms"/> 落到最近的一帧的开始（每秒 <paramref name="fps"/> 帧，第一帧在 0）。
    /// 帧率不知道（≤ 0）时原样返回。
    /// </summary>
    public static double SnapToFrame(double ms, double fps)
    {
        if (fps <= 0 || double.IsNaN(fps)) return ms;
        double frame = 1000.0 / fps;
        return Math.Max(0, Math.Round(ms / frame) * frame);
    }

    /// <summary>胶片条上均匀取多少张小图：每 3 秒一张，最少 10 张、最多 20 张（视频太短时少于 10 也行，但至少 1 张）。</summary>
    public static int FilmstripCount(double durationMs) =>
        durationMs <= 0 ? 1 : Math.Clamp((int)Math.Ceiling(durationMs / 3000), 10, 20);

    /// <summary>胶片条第 <paramref name="i"/> 张（共 <paramref name="count"/> 张）取原视频的哪个时间：每一格的中间。</summary>
    public static double FilmstripTime(int i, int count, double durationMs) =>
        count <= 0 ? 0 : (i + 0.5) * Math.Max(0, durationMs) / count;
}

/// <summary>「存这一帧为照片」（docs/design/video-edit.md 第 9 节）：文件名和拍摄时间。</summary>
public static class VideoFramePhoto
{
    /// <summary>
    /// 新照片的文件名：「原名_帧_0m12s.jpg」（一小时以上「1h02m03s」）。同一秒存了好几张时后面加「_2」「_3」……
    /// <paramref name="exists"/> 判断同一个文件夹里有没有这个名字（不分大小写由调用方决定）。
    /// </summary>
    public static string FileName(string videoFileName, double ms, Func<string, bool> exists)
    {
        string stem = Path.GetFileNameWithoutExtension(videoFileName);
        string baseName = L($"{stem}_帧_{Stamp(ms)}");
        string name = baseName + ".jpg";
        for (int n = 2; exists(name); n++) name = $"{baseName}_{n}.jpg";
        return name;
    }

    /// <summary>「0m12s」「1h02m03s」：按整秒往下取。</summary>
    public static string Stamp(double ms)
    {
        long sec = (long)Math.Floor(Math.Max(0, ms) / 1000);
        long h = sec / 3600, m = sec / 60 % 60, s = sec % 60;
        var sb = new StringBuilder();
        if (h > 0) sb.Append(h).Append('h').Append(m.ToString("00")).Append('m');
        else sb.Append(m).Append('m');
        sb.Append(s.ToString("00")).Append('s');
        return sb.ToString();
    }

    /// <summary>新照片的拍摄时间：视频的拍摄时间 + 这一帧在视频里的位置。</summary>
    public static DateTime TakenAt(DateTime videoTakenAt, double ms) => videoTakenAt.AddMilliseconds(Math.Max(0, ms));
}
