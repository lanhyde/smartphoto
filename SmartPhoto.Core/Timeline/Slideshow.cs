namespace SmartPhoto.Core.Timeline;

/// <summary>
/// 幻灯片放映的顺序（docs/design/slideshow.md 2）：去掉视频（回忆放映留着，放视频片段：docs/design/memory-clips.md）；按拍摄时间从早到晚，或者按种子打乱；
/// 上一张 / 下一张循环。只记照片在 <see cref="TimelineIndex"/> 里的下标。
/// </summary>
public sealed class SlideshowPlaylist
{
    private readonly int[] _order;

    public SlideshowPlaylist(TimelineIndex index, bool shuffle = false, int seed = 0, long? startPhotoId = null, bool videos = false)
    {
        Index = index;
        var photos = Enumerable.Range(0, index.Count).Where(i => videos || !index.Photos[i].IsVideo);
        // 时间线快照是新的在前：放映从早到晚
        var order = photos.OrderBy(i => index.Photos[i].TakenAtTicks).ThenBy(i => index.Photos[i].Id).ToArray();
        if (shuffle) new Random(seed).Shuffle(order);
        _order = order;
        if (startPhotoId is { } id && Array.FindIndex(_order, i => index.Photos[i].Id == id) is var at and >= 0)
            Position = at;
    }

    public TimelineIndex Index { get; }

    /// <summary>放映里有几张。</summary>
    public int Count => _order.Length;

    /// <summary>现在放到第几张（0 起）。</summary>
    public int Position { get; private set; }

    /// <summary>现在这张在时间线快照里的下标；没有照片时 -1。</summary>
    public int Current => Count == 0 ? -1 : _order[Position];

    /// <summary>放映顺序里第 <paramref name="position"/> 张在快照里的下标（不挪位置）。</summary>
    public int At(int position) => _order[position];

    /// <summary>往后 <paramref name="offset"/> 张（循环）在快照里的下标，预先解码用。</summary>
    public int Peek(int offset) => Count == 0 ? -1 : _order[Mod(Position + offset)];

    public int Next() => Count == 0 ? -1 : _order[Position = Mod(Position + 1)];

    public int Previous() => Count == 0 ? -1 : _order[Position = Mod(Position - 1)];

    /// <summary>跳到第 <paramref name="position"/> 张（放映顺序里的位置，回忆按音乐的时间跳）。</summary>
    public int MoveTo(int position) => Count == 0 ? -1 : _order[Position = Math.Clamp(position, 0, Count - 1)];

    private int Mod(int i) => ((i % Count) + Count) % Count;
}

/// <summary>放映的转场（docs/design/slideshow.md）。<see cref="Random"/> 每张从别的几种里挑。</summary>
public enum SlideTransition { Fade, KenBurns, Zoom, Slide, Random }

public static class SlideTransitions
{
    /// <summary>界面上的名字（按这个顺序列）。</summary>
    public static readonly (SlideTransition Kind, string Name)[] All =
    [
        (SlideTransition.Fade, L("淡入淡出")),
        (SlideTransition.KenBurns, L("推拉")),
        (SlideTransition.Zoom, L("缩放")),
        (SlideTransition.Slide, L("滑动")),
        (SlideTransition.Random, L("随机")),
    ];

    private static readonly SlideTransition[] s_concrete = [SlideTransition.Fade, SlideTransition.KenBurns, SlideTransition.Zoom, SlideTransition.Slide];

    /// <summary>
    /// 这一张用哪种转场：不是「随机」就用设定的；「随机」时从四种里挑，和上一张不一样。
    /// <paramref name="animations"/> = false（系统关了动画效果）时一律淡入淡出（时长由调用方缩短）。
    /// </summary>
    public static SlideTransition Pick(SlideTransition setting, SlideTransition? previous, Random random, bool animations = true)
    {
        if (!animations) return SlideTransition.Fade;
        if (setting != SlideTransition.Random) return setting;
        var choices = s_concrete.Where(t => t != previous).ToArray();
        return choices[random.Next(choices.Length)];
    }

    /// <summary>存设置用的名字（读不懂时 null）。</summary>
    public static SlideTransition? Parse(string? s) => Enum.TryParse<SlideTransition>(s, out var t) && Enum.IsDefined(t) ? t : null;
}

/// <summary>
/// 推拉（Ken Burns）：每张慢慢放大一点、往一个方向挪。方向在 8 个里轮换，相邻两张不一样。
/// 平移量不超过放大后多出来的那一圈，四边不会露出背景。
/// </summary>
public readonly record struct KenBurns(double StartScale, double EndScale, double StartX, double StartY, double EndX, double EndY)
{
    public const double Zoom = 1.08;

    /// <summary>
    /// 第 <paramref name="slide"/> 张的推拉。坐标是相对于画面宽高的比例（0.02 = 宽度的 2%），以画面中心为原点。
    /// 偶数张放大（1 → Zoom），奇数张缩小（Zoom → 1）。
    /// </summary>
    public static KenBurns For(int slide)
    {
        // 8 个方向：从中心往外，单位向量
        double angle = Math.PI / 4 * (((slide * 3) % 8 + 8) % 8);   // ×3 让相邻两张方向差得多
        double dx = Math.Cos(angle), dy = Math.Sin(angle);
        // 放大到 Zoom 后每边多出 (Zoom − 1) / 2；留一点余量
        double reach = (Zoom - 1) / 2 * 0.9;
        bool zoomIn = slide % 2 == 0;
        return zoomIn
            ? new KenBurns(1.0, Zoom, 0, 0, dx * reach, dy * reach)
            : new KenBurns(Zoom, 1.0, dx * reach, dy * reach, 0, 0);
    }

    /// <summary>在 <paramref name="scale"/> 倍下，平移 (x, y) 会不会露出背景。</summary>
    public static bool Covers(double scale, double x, double y) =>
        Math.Abs(x) <= (scale - 1) / 2 + 1e-9 && Math.Abs(y) <= (scale - 1) / 2 + 1e-9;
}
