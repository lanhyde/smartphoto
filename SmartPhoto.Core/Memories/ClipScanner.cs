using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Scene;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Memories;

/// <summary>
/// 从视频里按时间取帧（应用项目用 Media Foundation + 显卡实现）。帧已经转正、长边不超过 <see cref="ClipScanner.FrameLongSide"/>。
/// 文件读不了（被占用、没权限）抛 <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>：下次再试；
/// 别的异常（解码失败、格式不支持）当作这段视频看不了。
/// </summary>
public interface IClipFrameReader
{
    /// <param name="onFrame">每取到一帧调一次：第几个时间、画面。</param>
    Task ReadAsync(string path, IReadOnlyList<double> timesSec, Action<int, BgraImage> onFrame, CancellationToken ct);
}

/// <summary>认误拍的模型（<see cref="SceneClipModel"/>）：一帧是误拍的概率。</summary>
public interface IClipMisshotModel : IDisposable
{
    double MisshotProbability(BgraImage frame);
}

/// <summary>场景搜索的模型认误拍：图像特征和 <see cref="ClipQuality.AllPrompts"/> 的文本特征比（docs/design/clip-quality.md 第 2 节）。</summary>
public sealed class SceneClipModel : IClipMisshotModel
{
    private readonly SceneImageEncoder _image;
    private readonly IReadOnlyList<float[]> _prompts;

    private SceneClipModel(SceneImageEncoder image, IReadOnlyList<float[]> prompts) => (_image, _prompts) = (image, prompts);

    /// <summary>加载图像模型，词用文字模型算一次（算完就释放文字模型）。加载不了抛 <see cref="SceneModelsUnavailableException"/>。</summary>
    public static SceneClipModel Load(string directory, bool preferGpu = true)
    {
        float[][] prompts;
        using (var text = SceneTextEncoder.Load(directory))
            prompts = [.. ClipQuality.AllPrompts.Select(text.Encode)];
        return new SceneClipModel(SceneImageEncoder.Load(directory, preferGpu), prompts);
    }

    public double MisshotProbability(BgraImage frame) => ClipQuality.MisshotProbability(_image.Encode(frame), _prompts);

    public void Dispose() => _image.Dispose();
}

/// <summary>
/// 回忆的后台分析里看视频（docs/design/clip-quality.md 第 4 节）：回忆时间里、够长的视频，每秒取一帧判断能不能用，存进 clip_frames。
/// 已经按现在的规则看过的跳过；以前没用模型看的，模型有了以后重看。网盘「仅在线」的不看。
/// </summary>
public static class ClipScanner
{
    /// <summary>取的帧长边多少（第 0 步定的）。</summary>
    public const int FrameLongSide = 256;

    /// <summary>比这短的视频不看（一个位置也占不了）。</summary>
    public const double MinSec = 2;

    /// <summary>要看的视频：按给的顺序（新的回忆在前），去掉重复的、太短的、已经看过的、这次运行里看不了的。</summary>
    public static IReadOnlyList<DuplicateCandidate> Pending(IEnumerable<DuplicateCandidate> videos, IReadOnlyDictionary<long, double> durations,
        IReadOnlyDictionary<long, ClipFramesRow> done, bool modelAvailable, ISet<long> failed) =>
        [.. videos.Where(v => v.IsVideo && !failed.Contains(v.Id)
                && durations.TryGetValue(v.Id, out var d) && d >= MinSec
                && !(done.TryGetValue(v.Id, out var f) && f.Version == ClipQuality.Version && (f.WithModel || !modelAvailable)))
            .DistinctBy(v => v.Id)];

    /// <summary>
    /// 看一段视频：取帧、每帧判断、摊到每秒。<paramref name="model"/> 为 null 时只认太暗的。
    /// 返回每秒的标记；看不了（解码失败）时返回 null。读不了文件时抛异常（调用方下次再试）。
    /// </summary>
    public static async Task<byte[]?> ScanAsync(IClipFrameReader reader, IClipMisshotModel? model, string path, double durationSec, CancellationToken ct)
    {
        var times = ClipQuality.SampleTimes(durationSec);
        var samples = new List<(double, ClipSecond)>(times.Count);
        try
        {
            await reader.ReadAsync(path, times, (i, frame) =>
            {
                var (mean, p95) = ClipQuality.Luma(frame.Pixels, frame.Width, frame.Height);
                // 太暗的不用跑模型
                double? misshot = null;
                if (model is not null && !ClipQuality.IsDark(mean, p95))
                {
                    try { misshot = model.MisshotProbability(frame); }
                    catch (Exception e) { throw new ClipModelException(e); }   // 模型出错不算视频看不了
                }
                samples.Add((times[i], ClipQuality.Classify(mean, p95, misshot)));
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ClipModelException) { throw; }
        catch (Exception) { return null; }
        // 一帧都没取到：看不了
        return samples.Count == 0 ? null : ClipQuality.ToSeconds(durationSec, samples);
    }

    /// <param name="videos">要看的视频（<see cref="Pending"/> 挑好的）。</param>
    /// <param name="createModel">要用模型时调一次（第一段要看的视频之前）；null 或者加载失败时只认太暗的。</param>
    /// <param name="failed">这次运行里看不了的（读不了、仅在线、模型出错）：调用方保管，下次启动再试。</param>
    /// <param name="beforeEach">每段之前调用（第几段、一共几段）：暂停、报进度用。</param>
    /// <returns>这次存了几段。</returns>
    public static async Task<int> FillAsync(LibraryDatabase db, IClipFrameReader reader, Func<IClipMisshotModel?>? createModel,
        IReadOnlyList<DuplicateCandidate> videos, IReadOnlyDictionary<long, double> durations, ISet<long> failed,
        Func<int, int, Task>? beforeEach, CancellationToken ct)
    {
        if (videos.Count == 0) return 0;
        IClipMisshotModel? model = null;
        bool modelTried = false;
        int saved = 0;
        try
        {
            for (int i = 0; i < videos.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (beforeEach is not null) await beforeEach(i, videos.Count).ConfigureAwait(false);
                var v = videos[i];
                if (!modelTried)
                {
                    modelTried = true;
                    try { model = createModel?.Invoke(); }
                    catch (Exception) { model = null; }   // 模型坏了：只认太暗的（以后模型好了会重看）
                }
                try
                {
                    if (DuplicateAnalyzer.IsOnlineOnly(v.FullPath)) { failed.Add(v.Id); continue; }
                    var seconds = await ScanAsync(reader, model, v.FullPath, durations[v.Id], ct).ConfigureAwait(false);
                    if (db.SaveClipFrames(v.Id, v.FileSize, v.MTimeTicks, ClipQuality.Version, model is not null, seconds, DateTime.UtcNow)) saved++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { failed.Add(v.Id); }
            }
        }
        finally { model?.Dispose(); }
        return saved;
    }
}

/// <summary>认误拍的模型算的时候出错（显卡出错之类）：这段视频这次不存，下次再看。</summary>
public sealed class ClipModelException(Exception inner) : Exception(L("误拍识别模型出错：") + inner.Message, inner);

/// <summary>
/// 放映、导出、挑片段共用：视频看过的结果（只用现在的规则版本的）→ 能用的时长、从第几秒开始剪（docs/design/clip-quality.md 第 3 节）。
/// </summary>
public sealed class ClipQualityMap
{
    public static readonly ClipQualityMap Empty = new(new Dictionary<long, ClipFramesRow>());

    private readonly IReadOnlyDictionary<long, ClipFramesRow> _rows;

    public ClipQualityMap(IReadOnlyDictionary<long, ClipFramesRow> rows) => _rows = rows;

    public static ClipQualityMap Load(LibraryDatabase db) => new(db.GetClipFrames());

    /// <summary>看过了没有（按现在的规则）。</summary>
    public bool IsAnalyzed(long id) => _rows.TryGetValue(id, out var r) && r.Version == ClipQuality.Version;

    /// <summary>每秒的标记；没看过、看不了时 null。</summary>
    public byte[]? SecondsOf(long id) => _rows.TryGetValue(id, out var r) && r.Version == ClipQuality.Version ? r.Seconds : null;

    /// <summary>
    /// 挑片段、排时间表时当作视频有多长：没看过的照旧；看不了的、整段不能用的为 0。
    /// 剪过头尾的（<paramref name="trim"/>，docs/design/video-edit.md 第 8 节）只算剪后那一段。
    /// </summary>
    public double UsableSec(long id, double durationSec, VideoSettings? trim = null)
    {
        var (_, length, seconds) = Window(id, durationSec, trim);
        return !IsAnalyzed(id) ? length : seconds is not null ? ClipQuality.UsableDuration(length, seconds) : 0;
    }

    /// <summary>
    /// 从第几秒开始剪（原视频上的秒）：避开不能用的几秒；放不下（不该发生：挑的时候按能用的时长算过）时退回 1/3 规则。
    /// 剪过头尾的只在剪后那一段里挑。
    /// </summary>
    public double StartSec(long id, double durationSec, double clipSec, VideoSettings? trim = null)
    {
        var (from, length, seconds) = Window(id, durationSec, trim);
        return from + (ClipQuality.StartSec(length, clipSec, seconds) ?? MemoryClips.StartSec(length, clipSec));
    }

    /// <summary>剪后那一段：从哪一秒开始、多长、那一段每秒的标记（按整秒切，开头不在整秒上时差不到 1 秒）。</summary>
    private (double From, double Length, byte[]? Seconds) Window(long id, double durationSec, VideoSettings? trim)
    {
        var s = SecondsOf(id);
        if (trim is null || !trim.IsTrimmed) return (0, durationSec, s);
        var (startMs, endMs) = VideoTrim.Range(trim, durationSec * 1000);
        double from = startMs / 1000, length = (endMs - startMs) / 1000;
        if (s is null) return (from, length, null);
        int first = Math.Clamp((int)Math.Floor(from), 0, s.Length);
        int count = Math.Clamp(ClipQuality.SecondCount(length), 0, s.Length - first);
        return (from, length, s.AsSpan(first, count).ToArray());
    }
}
