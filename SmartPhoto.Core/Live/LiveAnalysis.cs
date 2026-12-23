using SmartPhoto.Core.Editing;

namespace SmartPhoto.Core.Live;

/// <summary>
/// 一段实况视频分析的结果（docs/design/live-effects.md 第 4、5 节）：显示尺寸（已转正）、每帧的时间、对齐、循环点。
/// <see cref="Loop"/> 为 null = 太短，做不了循环。
/// </summary>
public sealed record LiveAnalysis(int Width, int Height, IReadOnlyList<TimeSpan> Times, LiveAlignment Alignment, LiveLoopChoice? Loop)
{
    public int FrameCount => Times.Count;

    public double DurationSec => Times.Count < 2 ? 0 : (Times[^1] - Times[0]).TotalSeconds * Times.Count / (Times.Count - 1);

    /// <summary>平均帧率（2026 年的 HEVC 是可变帧率；输出的小视频按这个固定帧率）。</summary>
    public double Fps => DurationSec > 0 ? Times.Count / DurationSec : 30;

    /// <summary>输出视频的帧率：取整（15 或 30），不超过 60。</summary>
    public int OutputFps => Math.Clamp((int)Math.Round(Fps), 1, 60);

    public bool IsAvailable(LiveEffect effect) => LiveEffectRules.IsAvailable(effect, DurationSec, FrameCount) && (effect != LiveEffect.Loop || Loop is not null);

    /// <summary>导出为视频时一遍重复几遍：重复到大约 <paramref name="seconds"/> 秒（至少一遍）。</summary>
    public int RepeatFor(LiveEffect effect, double seconds) =>
        Math.Max(1, (int)Math.Round(seconds * OutputFps / Math.Max(1, Sequence(effect).Count)));

    /// <summary>某个效果一遍要放的帧（循环带交叉淡化；来回首尾不重复）。</summary>
    public IReadOnlyList<BlendFrame> Sequence(LiveEffect effect) => effect switch
    {
        LiveEffect.Loop when Loop is { } l => LiveLoop.Frames(l.Start, l.End, Fps),
        LiveEffect.Bounce => [.. LiveBounce.Frames(FrameCount).Select(BlendFrame.Plain)],
        _ => [.. Enumerable.Range(0, FrameCount).Select(BlendFrame.Plain)],
    };
}

