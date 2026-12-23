using System.Text.Json;
using System.Text.Json.Serialization;
using SmartPhoto.Core.Memories;

namespace SmartPhoto.Core.Music;

/// <summary>回忆配乐的情绪（docs/design/memories.md 5.1）：温馨、欢快、舒缓、怀旧、激昂。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MusicMood>))]
public enum MusicMood { Warm, Cheerful, Calm, Nostalgic, Epic }

/// <summary>tracks.json 的格式：camelCase、缩进、情绪写成名字。</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(MusicTrack[]))]
internal sealed partial class MusicJsonContext : JsonSerializerContext;

/// <summary>
/// 曲库里的一首（Assets/music/tracks.json 的一项）。<see cref="Bpm"/>、<see cref="FirstBeatSec"/> 是事先算好的（tools/MusicBeats），
/// 4 拍一小节、4 小节一个乐句。<see cref="Credit"/> 是署名（CC BY 要在「设置 › 关于 › 致谢」里列出）。
/// </summary>
public sealed record MusicTrack
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Artist { get; init; }
    public required MusicMood Mood { get; init; }
    /// <summary>相对 Assets/music 的文件名。</summary>
    public required string File { get; init; }
    public required double Bpm { get; init; }
    public required double DurationSec { get; init; }
    public double FirstBeatSec { get; init; }
    /// <summary>节拍的可信度（最佳相位的分数 ÷ 平均，tools/music/build_music.cs）。低于 <see cref="MusicFitter.Options.MinBeatConfidence"/> 时不按拍子换片（自由速度的钢琴曲之类）。0 = 不知道，当作可信。</summary>
    public double BeatConfidence { get; init; }
    public int BeatsPerBar { get; init; } = 4;
    public required string Source { get; init; }
    public required string License { get; init; }
    public required string LicenseUrl { get; init; }
    public required string Credit { get; init; }
    public string? Downloaded { get; init; }

    [JsonIgnore] public double BeatSec => 60.0 / Bpm;
    [JsonIgnore] public double BarSec => BeatsPerBar * BeatSec;
}

/// <summary>读曲库清单、给回忆挑情绪和曲子（docs/design/memories.md 5.3）。</summary>
public static class MusicLibrary
{
    // 源生成的序列化（Release 是裁剪过的，不能靠反射）
    public static IReadOnlyList<MusicTrack> Parse(string json) =>
        JsonSerializer.Deserialize(json, MusicJsonContext.Default.MusicTrackArray) ?? [];

    public static string Serialize(IEnumerable<MusicTrack> tracks) =>
        JsonSerializer.Serialize(tracks.ToArray(), MusicJsonContext.Default.MusicTrackArray);

    /// <summary>界面上的名字。</summary>
    public static string MoodName(MusicMood mood) => mood switch
    {
        MusicMood.Warm => L("温馨"),
        MusicMood.Cheerful => L("欢快"),
        MusicMood.Calm => L("舒缓"),
        MusicMood.Nostalgic => L("怀旧"),
        _ => L("激昂"),
    };

    /// <summary>
    /// 回忆的默认情绪：那年今天 → 怀旧；月度回顾 → 温馨；旅行 → 欢快（精选前 ≥ 60 张的长途 → 激昂）；
    /// 事件 → 多数照片在 18 点以后的舒缓，否则欢快。
    /// </summary>
    public static MusicMood DefaultMood(Memory memory, IReadOnlyCollection<DateTime> photoTimes) => memory.Kind switch
    {
        MemoryKind.OnThisDay => MusicMood.Nostalgic,
        MemoryKind.Month => MusicMood.Warm,
        MemoryKind.Person => MusicMood.Warm,
        MemoryKind.Year => MusicMood.Warm,
        MemoryKind.Pet => MusicMood.Cheerful,
        MemoryKind.Trip => memory.CandidateIds.Count >= 60 ? MusicMood.Epic : MusicMood.Cheerful,
        _ => photoTimes.Count > 0 && photoTimes.Count(t => t.Hour >= 18) * 2 > photoTimes.Count ? MusicMood.Calm : MusicMood.Cheerful,
    };

    /// <summary>
    /// 同一情绪里按回忆 id 挑一首（同一个回忆每次都是这首）；<paramref name="avoid"/>（相邻卡片用的）尽量不选。
    /// 这个情绪没有曲子时返回 null。
    /// </summary>
    public static MusicTrack? Choose(IReadOnlyList<MusicTrack> tracks, MusicMood mood, string memoryId, string? avoid = null)
    {
        var pool = tracks.Where(t => t.Mood == mood).OrderBy(t => t.Id, StringComparer.Ordinal).ToList();
        if (pool.Count == 0) return null;
        if (avoid is not null && pool.Count > 1) pool.RemoveAll(t => t.Id == avoid);
        return pool[(int)(StableHash(memoryId) % (uint)pool.Count)];
    }

    /// <summary>
    /// 按回忆的类挑：年度回顾只从放完整首有 <see cref="Memories.YearReview.MinTrackSlots"/> 个位置以上的曲子里挑
    /// （docs/design/year-review.md 第 10 节第 6 条），这个情绪里一首都没有时照常挑；别的回忆同 <see cref="Choose"/>。
    /// </summary>
    public static MusicTrack? ChooseFor(MemoryKind kind, IReadOnlyList<MusicTrack> tracks, MusicMood mood, string memoryId, string? avoid = null)
    {
        if (kind != MemoryKind.Year) return Choose(tracks, mood, memoryId, avoid);
        var longEnough = tracks.Where(t => t.Mood == mood && MusicFitter.MaxSlots(t, MusicFitter.YearReview) >= Memories.YearReview.MinTrackSlots).ToList();
        return Choose(longEnough.Count > 0 ? longEnough : tracks, mood, memoryId, avoid);
    }

    /// <summary>FNV-1a：string.GetHashCode 每次运行都不一样，这里要固定。</summary>
    private static uint StableHash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) { h ^= c; h *= 16777619; }
        return h;
    }
}
