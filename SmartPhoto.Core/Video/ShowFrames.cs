using SmartPhoto.Core.Music;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.Core.Video;

/// <summary>
/// 一帧里的一层照片。<see cref="Slide"/>：-1 = 标题卡的封面，0 起 = 第几张。
/// <see cref="Scale"/> 以画面中心为原点放大（照片先等比放进画面）；<see cref="OffsetX"/> / <see cref="OffsetY"/> 是相对画面宽高的平移。
/// 视频片段（docs/design/memory-clips.md）：<see cref="ClipSec"/> = 这一层放到片段里的第几秒（从这一张开始的时候算，
/// 加上片段的开始时间就是视频里的时间）；片段不推拉（Scale 1、不平移）。照片为 null。
/// </summary>
public readonly record struct ShowLayer(int Slide, double Opacity, double Scale, double OffsetX, double OffsetY, double? ClipSec = null)
{
    public bool IsClip => ClipSec is not null;
}

/// <summary>
/// 一帧画什么：照片层（从下往上画）、标题卡（压暗 + 标题和日期）的不透明度、署名的不透明度、最后变黑的程度（0 = 不黑，1 = 全黑）。
/// 年度回顾（docs/design/year-review.md 第 4 节）：<see cref="CaptionSlide"/> 是左下角字幕属于第几张（-1 = 没有字幕），
/// <see cref="CaptionOpacity"/> 它的不透明度；<see cref="EndCardOpacity"/> 结尾卡（压暗 + 一行字）的不透明度。
/// </summary>
public sealed record ShowFrame(IReadOnlyList<ShowLayer> Layers, double TitleOpacity, double CreditOpacity, double Black)
{
    public int CaptionSlide { get; init; } = -1;
    public double CaptionOpacity { get; init; }
    public double EndCardOpacity { get; init; }
}

/// <summary>
/// 回忆导出成视频时每一帧画什么（docs/design/memory-export.md 第 3 节）。和放映（SlideshowView 的回忆模式）用同一套数：
/// <list type="bullet">
/// <item>标题卡：封面从 0 秒开始 <see cref="SlideFade"/> 秒淡入，标题（压暗和文字）<see cref="TitleFade"/> 秒淡入；第一张开始时一起淡出。</item>
/// <item>第 i 张从 <see cref="ShowTimeline.SlideStarts"/>[i] 开始淡入，同时上一张淡出（交叉淡化，<see cref="SlideFade"/> 秒）。</item>
/// <item>推拉：<see cref="KenBurns.For"/>(n)，封面 n = 0、第 i 张 n = i + 1（放映里每放上一张加一）；
///   动画长度 = 这一张放多久 + 2 × 淡入（和放映一样），线性。</item>
/// <item>结尾：<see cref="ShowTimeline.EndSec"/> 起推拉停住，<see cref="EndFade"/> 秒慢慢变黑。视频总长 = EndSec + EndFade。</item>
/// <item>署名（自带曲子）：最后 <see cref="CreditSec"/> 秒，<see cref="CreditFade"/> 秒淡入。</item>
/// <item>视频片段（<c>clips</c>[i] 为 true）：和照片一样交叉淡化，不推拉；淡出时片段还在接着放；结尾停住时片段也停在那一帧。</item>
/// <item>章节字幕（<c>captions</c>[i] 为 true）：第 i 张开始时 <see cref="CaptionFade"/> 秒淡入，出现 <see cref="CaptionHold"/> 秒后淡出（<see cref="CaptionFade"/> 秒）。</item>
/// <item>结尾卡（<see cref="ShowTimeline.EndCardSec"/>）：从那时起 <see cref="TitleFade"/> 秒淡入（压暗和标题卡一样），最后一张还在下面推拉；到 EndSec 和画面一起变黑。</item>
/// </list>
/// 淡入淡出用缓出曲线（放映的合成动画默认也是缓出），推拉是线性的。
/// </summary>
public sealed class ShowFrames
{
    public const double SlideFade = 0.45;
    public const double TitleFade = 0.5;
    public const double EndFade = 1.0;
    public const double CreditSec = 3.0;
    public const double CreditFade = 0.5;
    public const double CaptionFade = 0.5;
    public const double CaptionHold = 2.0;

    private readonly ShowTimeline _t;
    private readonly IReadOnlyList<bool>? _clips;
    private readonly IReadOnlyList<bool>? _captions;

    /// <param name="clips">第 i 张是不是视频片段（null = 全是照片）。</param>
    /// <param name="captions">第 i 张有没有章节字幕（null = 都没有）。</param>
    public ShowFrames(ShowTimeline timeline, int fps = 30, bool credit = false, IReadOnlyList<bool>? clips = null, IReadOnlyList<bool>? captions = null)
    {
        if (fps <= 0) throw new ArgumentOutOfRangeException(nameof(fps));
        _t = timeline;
        _clips = clips;
        _captions = captions;
        Fps = fps;
        HasCredit = credit;
    }

    public int Fps { get; }
    public bool HasCredit { get; }
    public ShowTimeline Timeline => _t;

    /// <summary>第 i 张是不是视频片段（封面 -1 不是）。</summary>
    public bool IsClip(int slide) => _clips is not null && slide >= 0 && slide < _clips.Count && _clips[slide];

    /// <summary>视频多长（秒）：时间表结束以后再变黑 <see cref="EndFade"/> 秒。</summary>
    public double TotalSec => _t.PhotoCount == 0 ? 0 : _t.EndSec + EndFade;

    /// <summary>一共几帧。</summary>
    public int FrameCount => (int)Math.Round(TotalSec * Fps);

    /// <summary>第 <paramref name="frame"/> 帧的时间（秒）。</summary>
    public double TimeOf(int frame) => frame / (double)Fps;

    public ShowFrame At(int frame) => AtTime(TimeOf(frame));

    public ShowFrame AtTime(double t)
    {
        var layers = new List<ShowLayer>(2);
        if (_t.PhotoCount == 0) return new ShowFrame(layers, 0, 0, 1);
        double firstStart = _t.SlideStarts[0];

        // 封面：0 秒淡入，第一张开始时淡出
        if (t < firstStart + SlideFade)
            AddLayer(layers, -1, 0, firstStart, t);
        // 照片：前一张淡出时还要画
        int slot = _t.SlotAt(t);
        if (slot >= 0)
        {
            if (slot > 0 && t < _t.SlideStarts[slot] + SlideFade) AddLayer(layers, slot - 1, _t.SlideStarts[slot - 1], _t.SlideStarts[slot], t);
            AddLayer(layers, slot, _t.SlideStarts[slot], slot + 1 < _t.PhotoCount ? _t.SlideStarts[slot + 1] : null, t);
        }

        double title = Ease(Clamp01(t / TitleFade)) * (1 - Ease(Clamp01((t - firstStart) / TitleFade)));
        double credit = HasCredit ? Ease(Clamp01((t - (TotalSec - CreditSec)) / CreditFade)) : 0;
        double black = Ease(Clamp01((t - _t.EndSec) / EndFade));
        double card = _t.EndCardSec is { } cs ? Ease(Clamp01((t - cs) / TitleFade)) : 0;
        // 字幕：现在这张的，或者上一张的还没淡完（新的一出来旧的就不画了）
        int captionSlide = -1;
        double caption = 0;
        for (int i = slot; i >= 0 && i >= slot - 1; i--)
        {
            if (_captions is null || i >= _captions.Count || !_captions[i]) continue;
            double o = CaptionOpacityAt(t - _t.SlideStarts[i]) * (1 - card);
            if (o > 0) { captionSlide = i; caption = o; }
            break;
        }
        return new ShowFrame(layers, title, credit, black) { CaptionSlide = captionSlide, CaptionOpacity = caption, EndCardOpacity = card };
    }

    /// <summary>字幕出现 <paramref name="sinceStart"/> 秒时的不透明度：<see cref="CaptionFade"/> 秒淡入，出现 <see cref="CaptionHold"/> 秒后淡出。</summary>
    public static double CaptionOpacityAt(double sinceStart) =>
        sinceStart < 0 ? 0 : Ease(Clamp01(sinceStart / CaptionFade)) * (1 - Ease(Clamp01((sinceStart - CaptionHold) / CaptionFade)));

    /// <summary>
    /// 放到 <paramref name="t"/> 秒时要用到的照片（-1 = 封面），预先解码用：这一帧要画的，加上 <paramref name="lookAhead"/> 秒以内要出现的。
    /// </summary>
    public IReadOnlyList<int> SlidesNeeded(double t, double lookAhead = 0)
    {
        var set = new SortedSet<int>(AtTime(t).Layers.Select(l => l.Slide));
        for (int i = 0; i < _t.PhotoCount; i++)
            if (_t.SlideStarts[i] > t && _t.SlideStarts[i] <= t + lookAhead) set.Add(i);
        return set.ToList();
    }

    /// <summary>
    /// 一层：<paramref name="start"/> 秒开始淡入，<paramref name="next"/> 秒（下一张开始）开始淡出；推拉从 start 开始，
    /// 长度 = (next ?? EndSec) − start + 2 × 淡入，结束以后停住；时间表结束（EndSec）以后也停住。
    /// </summary>
    private void AddLayer(List<ShowLayer> layers, int slide, double start, double? next, double t)
    {
        double opacity = Ease(Clamp01((t - start) / SlideFade));
        if (next is { } n) opacity *= 1 - Ease(Clamp01((t - n) / SlideFade));
        if (opacity <= 0) return;
        if (IsClip(slide))
        {
            layers.Add(new ShowLayer(slide, opacity, 1, 0, 0, Math.Max(0, Math.Min(t, _t.EndSec) - start)));
            return;
        }
        double shown = (next ?? _t.EndCardSec ?? _t.EndSec) - start;
        double p = Clamp01((Math.Min(t, _t.EndSec) - start) / (shown + 2 * SlideFade));
        var k = KenBurns.For(slide + 1);
        layers.Add(new ShowLayer(slide, opacity,
            Lerp(k.StartScale, k.EndScale, p), Lerp(k.StartX, k.EndX, p), Lerp(k.StartY, k.EndY, p)));
    }

    private static double Clamp01(double v) => v <= 0 ? 0 : v >= 1 ? 1 : v;
    private static double Lerp(double a, double b, double p) => a + (b - a) * p;

    /// <summary>缓出（二次）：开头快、结尾慢。</summary>
    public static double Ease(double p) => 1 - (1 - p) * (1 - p);
}
