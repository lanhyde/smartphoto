using System.Security.Cryptography;
using System.Text;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Geo;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Memories;

public enum MemoryAnalysisPhase
{
    /// <summary>没在做。</summary>
    Idle,
    /// <summary>有活要做，在等扫描、导入、补缩略图、重复分析、文字识别。</summary>
    Waiting,
    /// <summary>找回忆、精选。</summary>
    Finding,
    /// <summary>给回忆的候选照片补算清晰度。</summary>
    Sharpness,
    /// <summary>看回忆里的视频（挑掉误拍和太暗的，docs/design/clip-quality.md）。</summary>
    Clips,
}

public sealed record MemoryAnalysisStatus(MemoryAnalysisPhase Phase, int Done, int Total, int Count, string? LastError);

/// <summary>
/// 后台算回忆（docs/design/memories.md 第 6 节）。一个工作线程，每一轮：
///   1. 找回忆（MemoryFinder），每个回忆定情绪、挑曲子，按曲子有几个位置先挑视频片段（MemoryClips，人物回忆不挑），
///      剩下的位置精选照片（MemoryCurator），不够数的不要；照片和片段按时间合起来存进数据库、通知界面；
///   2. 给回忆的候选照片补算清晰度（MemorySharpness，最新的回忆先算）；算了就把第 1 步再做一遍（糊的照片这时才去得掉）；
///   3. 看回忆时间里的视频（ClipScanner，最新的回忆先看），记下每秒能不能用；看了就把第 1 步再做一遍（整段不能用的这时才去得掉）。
/// 输入没变的回忆（<see cref="StoredMemory.InputHash"/> 相同）不重新精选，照用上次的结果。
/// <see cref="IsPaused"/> 为 true 时在两张照片之间停下来等。<see cref="Request"/> 可以随时调；正在做时，做完这一轮再来一轮。
/// </summary>
public sealed class MemoryAnalyzer : IAsyncDisposable
{
    private static readonly TimeSpan s_pausePoll = TimeSpan.FromSeconds(1);

    private readonly LibraryDatabase _db;
    private readonly IImageHasher? _hasher;
    private readonly Func<PlaceGeocoder?> _geocoder;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lock = new();
    // 这次运行里算不了清晰度的（读不了、仅在线）：不反复重试，下次启动再试
    private readonly HashSet<long> _sharpnessFailed = [];
    // 这次运行里看不了的视频（读不了、仅在线、模型出错）
    private readonly HashSet<long> _clipsFailed = [];
    // 认误拍的模型这次运行里加载不了：当作没有模型（不然每一轮都把只按亮度看过的重看一遍）
    private volatile bool _clipModelBroken;

    private Task? _loop;
    private bool _rerun;
    private DateTime? _lastRunDay;
    private MemoryAnalysisStatus _status = new(MemoryAnalysisPhase.Idle, 0, 0, 0, null);
    private IReadOnlyList<StoredMemory> _memories = [];
    private bool _loaded;

    /// <param name="hasher">算清晰度用；null 时不补算（只用已有的）。</param>
    /// <param name="geocoder">地名（标题用）；拿不到时标题不带地名。</param>
    public MemoryAnalyzer(LibraryDatabase db, IImageHasher? hasher, Func<PlaceGeocoder?> geocoder)
    {
        _db = db;
        _hasher = hasher;
        _geocoder = geocoder;
    }

    /// <summary>为 true 时暂停（在两张照片之间检查）。</summary>
    public Func<bool> IsPaused { get; set; } = () => false;

    /// <summary>配乐清单（Assets/music/tracks.json）。空的时候按固定 3 秒一张精选。</summary>
    public Func<IReadOnlyList<MusicTrack>> Tracks { get; set; } = () => [];

    /// <summary>今天（墙上时间）：「那年今天」按它找。</summary>
    public Func<DateTime> Today { get; set; } = () => DateTime.Today;

    /// <summary>看视频时取帧用；null 时不看（片段照旧按 1/3）。</summary>
    public IClipFrameReader? ClipFrames { get; set; }

    /// <summary>认误拍的模型有没有（场景搜索的模型下载了、没关）。没有时只认太暗的。</summary>
    public Func<bool> ClipModelAvailable { get; set; } = () => false;

    /// <summary>
    /// 每张照片「拍文件」的概率（<see cref="DocumentPhotos"/>，场景模型装了时才有；没有返回空的）。每一轮算一次。
    /// </summary>
    public Func<IReadOnlyDictionary<long, double>> DocumentScores { get; set; } = () => new Dictionary<long, double>();

    /// <summary>加载认误拍的模型（<see cref="ClipModelAvailable"/> 为 true 时，每一轮第一段要看的视频之前调一次，看完释放）。</summary>
    public Func<IClipMisshotModel>? CreateClipModel { get; set; }

    public MemoryAnalysisStatus Status { get { lock (_lock) return _status; } }

    /// <summary>算好的回忆（包括「不再推荐」的），按开始时间倒序。还没读过数据库时为空。</summary>
    public IReadOnlyList<StoredMemory> Memories { get { lock (_lock) return _memories; } }

    /// <summary>回忆变了（在后台线程上触发）。</summary>
    public event EventHandler? MemoriesChanged;

    public void Request()
    {
        lock (_lock)
        {
            if (_shutdown.IsCancellationRequested) return;
            if (_loop is { IsCompleted: false }) { _rerun = true; return; }
            _rerun = false;
            _loop = Task.Run(() => LoopAsync(_shutdown.Token));
        }
    }

    /// <summary>过了零点（「那年今天」要换）就再算一轮。界面的定时器调。</summary>
    public void RequestIfDayChanged()
    {
        bool stale;
        lock (_lock) stale = _lastRunDay is { } d && d != Today().Date && _loop is not { IsCompleted: false };
        if (stale) Request();
    }

    /// <summary>等当前这一轮做完（测试用）。</summary>
    public Task WhenIdleAsync()
    {
        lock (_lock) return _loop ?? Task.CompletedTask;
    }

    /// <summary>
    /// 这些照片已经不在图库里了（移进了私密相册）：马上从回忆里拿掉（不等下一轮），再要求算一遍。
    /// </summary>
    public void Forget(IReadOnlyCollection<long> photoIds)
    {
        if (photoIds.Count == 0) return;
        var gone = photoIds.ToHashSet();
        bool changed = false;
        lock (_lock)
        {
            var list = new List<StoredMemory>(_memories.Count);
            foreach (var m in _memories)
            {
                if (!m.PhotoIds.Any(gone.Contains) && !(m.CoverId is { } cover && gone.Contains(cover))) { list.Add(m); continue; }
                changed = true;
                var ids = m.PhotoIds.Where(id => !gone.Contains(id)).ToList();
                if (ids.Count == 0) continue;
                list.Add(m with { PhotoIds = ids, CoverId = m.CoverId is { } c && !gone.Contains(c) ? c : ids[0] });
            }
            if (changed) _memories = list;
        }
        if (changed) MemoriesChanged?.Invoke(this, EventArgs.Empty);
        Request();
    }

    /// <summary>「不再推荐」/ 恢复。</summary>
    public void SetHidden(string id, bool hidden)
    {
        _db.SetMemoryHidden(id, hidden);
        Update(id, m => m with { Hidden = hidden });
    }

    /// <summary>放映里换了情绪：记下来，重新挑曲子、按新曲子的长度再精选。</summary>
    public void SetUserMood(string id, MusicMood? mood)
    {
        _db.SetMemoryUserMood(id, mood);
        Update(id, m => m with { UserMood = mood });
        Request();
    }

    /// <summary>放映里「不要这张」：马上拿掉，再算一遍（可能补上一张别的）。</summary>
    public void RemovePhoto(string id, long photoId)
    {
        _db.AddMemoryRemovedPhoto(id, photoId);
        Update(id, m =>
        {
            var ids = m.PhotoIds.Where(p => p != photoId).ToList();
            return m with { PhotoIds = ids, CoverId = m.CoverId == photoId ? ids.FirstOrDefault() : m.CoverId };
        });
        Request();
    }

    private void Update(string id, Func<StoredMemory, StoredMemory> change)
    {
        bool changed = false;
        lock (_lock)
        {
            var list = _memories.ToList();
            int i = list.FindIndex(m => m.Id == id);
            if (i >= 0) { list[i] = change(list[i]); _memories = list; changed = true; }
        }
        if (changed) MemoriesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            if (!_loaded)
            {
                // 先把上次算好的拿出来，界面不用等这一轮
                var cached = _db.GetMemories();
                _loaded = true;
                Publish(cached);
            }
            while (true)
            {
                await RunOnceAsync(ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (!_rerun) { _status = _status with { Phase = MemoryAnalysisPhase.Idle, Done = 0, Total = 0 }; return; }
                    _rerun = false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_lock) _status = _status with { Phase = MemoryAnalysisPhase.Idle, Done = 0, Total = 0, LastError = ex.Message };
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await WaitWhilePausedAsync(0, 0, ct).ConfigureAwait(false);
        var (found, candidates, videos) = Compute();
        var byId = candidates.ToDictionary(c => c.Id);

        // 补算清晰度：最新的回忆先算
        if (_hasher is not null)
        {
            var targets = found.SelectMany(m => m.CandidateIds).Select(id => byId.GetValueOrDefault(id)).OfType<DuplicateCandidate>();
            int measured = await MemorySharpness.FillAsync(_db, _hasher, targets, _sharpnessFailed, async (i, n) =>
            {
                await WaitWhilePausedAsync(i, n, ct).ConfigureAwait(false);
                SetStatus(MemoryAnalysisPhase.Sharpness, i, n);
            }, ct).ConfigureAwait(false);
            if (measured > 0)
            {
                await WaitWhilePausedAsync(0, 0, ct).ConfigureAwait(false);
                (_, _, videos) = Compute();
            }
        }

        // 看视频：最新的回忆先看
        if (ClipFrames is { } reader)
        {
            bool withModel = CreateClipModel is not null && !_clipModelBroken && SafeModelAvailable();
            var durations = _db.GetVideoDurations();
            var todo = ClipScanner.Pending(videos.Select(id => byId.GetValueOrDefault(id)).OfType<DuplicateCandidate>(),
                durations, _db.GetClipFrames(), withModel, _clipsFailed);
            Func<IClipMisshotModel?>? create = !withModel ? null : () =>
            {
                try { return CreateClipModel!(); }
                catch (Exception) { _clipModelBroken = true; throw; }
            };
            int saved = await ClipScanner.FillAsync(_db, reader, create, todo, durations, _clipsFailed, async (i, n) =>
            {
                await WaitWhilePausedAsync(i, n, ct).ConfigureAwait(false);
                SetStatus(MemoryAnalysisPhase.Clips, i, n);
            }, ct).ConfigureAwait(false);
            if (saved > 0)
            {
                await WaitWhilePausedAsync(0, 0, ct).ConfigureAwait(false);
                Compute();
            }
        }
    }

    private bool SafeModelAvailable()
    {
        try { return ClipModelAvailable(); }
        catch { return false; }
    }

    /// <summary>
    /// 找回忆、精选、存起来。返回找到的回忆（精选前）、全部候选（补算清晰度用）和回忆时间里的视频（看视频用，按回忆的顺序，没去重复）。
    /// </summary>
    private (IReadOnlyList<Memory> Found, IReadOnlyList<DuplicateCandidate> Candidates, IReadOnlyList<long> Videos) Compute()
    {
        SetStatus(MemoryAnalysisPhase.Finding, 0, 0);
        var today = Today().Date;
        var now = DateTime.UtcNow;
        var candidates = _db.GetDuplicateCandidates();
        var info = _db.GetMemoryPhotoInfo();
        var text = _db.GetOcrTextStats();
        var removed = _db.GetMemoryRemovedPhotos();
        // 视频按能用的部分算多长（docs/design/clip-quality.md）：看过的，整段不能用的为 0（不挑），
        // 有不能用的几秒的按最长的一段都能用的时间算；没看过的照旧按时长
        var clipMap = ClipQualityMap.Load(_db);
        // 剪过头尾的只算剪后那一段（docs/design/video-edit.md 第 8 节）
        var trims = _db.GetVideoTrims();
        var durations = _db.GetVideoDurations().ToDictionary(kv => kv.Key, kv => clipMap.UsableSec(kv.Key, kv.Value, trims.GetValueOrDefault(kv.Key)));
        var memoryVideos = new List<long>();
        var stored = _db.GetMemories().ToDictionary(m => m.Id, StringComparer.Ordinal);
        var geocoder = _geocoder();
        IReadOnlyDictionary<long, double> docScores;
        try { docScores = DocumentScores(); }
        catch (Exception) { docScores = new Dictionary<long, double>(); }
        bool IsDocument(long id) => docScores.TryGetValue(id, out var d) && d >= DocumentPhotos.Threshold;

        var photos = new List<MemoryPhoto>(candidates.Count);
        foreach (var c in candidates)
        {
            var (lat, lon, _, userPlace) = info.GetValueOrDefault(c.Id);
            string? place = userPlace;
            if (place is null && geocoder is not null && lat is { } la && lon is { } lo && geocoder.Lookup(la, lo) is >= 0 and var pi) place = geocoder.Names[pi];
            photos.Add(new MemoryPhoto(c.Id, c.TakenAt, c.TakenAtSource is not (TakenAtSource.FileModified or TakenAtSource.FileName),
                lat, lon, place, c.IsScreenshot, c.IsVideo));
        }
        Func<GeoPoint, double, string?>? nearby = geocoder is null ? null
            : (p, km) => geocoder.LookupNear(p.Lat, p.Lon, km) is >= 0 and var i ? geocoder.Names[i] : null;
        var found = MemoryFinder.Find(photos, today, home: null, nearbyPlace: nearby).ToList();
        // 人物回忆（docs/design/person-memories.md）：起了名字、没藏起来的人和宠物各一段
        var subjects = _db.GetPersonMemorySubjects();
        var faceShares = subjects.ToDictionary(s => $"person:{s.PersonId}", s => s.FaceShares, StringComparer.Ordinal);
        found.AddRange(PersonMemoryFinder.Find(subjects, photos.ToDictionary(p => p.Id)));
        // 视频片段（docs/design/memory-clips.md）：有时长的视频
        var videoPhotos = photos.Where(p => p.IsVideo && durations.ContainsKey(p.Id)).ToList();

        var byId = candidates.ToDictionary(c => c.Id);
        double? blur = MemoryCurator.BlurThreshold(candidates.Where(c => c.Sharpness is not null).Select(c => c.Sharpness!.Value));
        var tracks = Tracks();
        var result = new List<StoredMemory>(found.Count);
        string? previousTrack = null;
        for (int i = 0; i < found.Count; i++)
        {
            var m = found[i];
            SetStatus(MemoryAnalysisPhase.Finding, i, found.Count);
            var members = m.CandidateIds.Select(id => byId[id]).ToList();
            var gone = removed.GetValueOrDefault(m.Id);
            stored.TryGetValue(m.Id, out var old);
            var mood = old?.UserMood ?? MusicLibrary.DefaultMood(m, members.Select(c => c.TakenAt).ToList());
            var track = MusicLibrary.ChooseFor(m.Kind, tracks, mood, m.Id, previousTrack);
            bool forPerson = PersonMemoryFinder.IsPersonKind(m.Kind);
            var shares = forPerson ? faceShares.GetValueOrDefault(m.Id) : null;
            // 回忆时间里的视频：都算进候选（「看全部照片」里看得到），用户「不要这张」去掉的不挑
            var videos = MemoryClips.VideosIn(m, videoPhotos).Select(v => byId[v.Id]).ToList();
            memoryVideos.AddRange(videos.Select(v => v.Id));
            var clipInput = videos.Where(v => gone is null || !gone.Contains(v.Id))
                .Select(v => new ClipCandidate(v.Id, v.TakenAt, durations[v.Id], v.IsFavorite)).ToList();
            var candidateIds = videos.Count == 0 ? m.CandidateIds
                : members.Concat(videos).OrderBy(c => c.TakenAt).ThenBy(c => c.Id).Select(c => c.Id).ToList();
            var hash = InputHash(m, members, gone, info, text, mood, track, blur, shares, clipInput, IsDocument);

            StoredMemory? next;
            if (old is not null && old.InputHash == hash)
                next = old with { CandidateIds = candidateIds };   // 升级前存的没有候选
            else
            {
                // 先挑片段（占掉几个位置），剩下的位置精选照片
                int slots = track is null ? MusicFitter.Fit(null, int.MaxValue).PhotoCount : MusicFitter.MaxSlots(track);
                var clips = MemoryClips.Pick(clipInput, MusicFitter.SlotSec(track), slots);
                int target = slots - clips.Sum(c => c.Slots);
                var input = members.Where(c => gone is null || !gone.Contains(c.Id))
                    .Select(c => MemorySharpness.ToCuratePhoto(c, text.GetValueOrDefault(c.Id), info.GetValueOrDefault(c.Id).IsLive)
                        with { FaceShare = shares?.GetValueOrDefault(c.Id) ?? 0, DocumentScore = docScores.GetValueOrDefault(c.Id) })
                    .ToList();
                var curated = MemoryCurator.Curate(input, blur, new MemoryCurator.Options { TargetCount = target, ForPerson = forPerson });
                var show = clips.Count == 0 ? curated.PhotoIds : MemoryClips.Merge(
                        curated.PhotoIds.Select(id => (id, byId[id].TakenAt)).ToList(),
                        clips.Select(c => (c, byId[c.Id].TakenAt, durations[c.Id])).ToList())
                    .Select(x => x.Id).ToList();
                next = curated.PhotoIds.Count < MemoryCurator.MinPhotos(m.Kind) ? null : new StoredMemory(
                    m.Id, m.Kind, m.Start, m.End, m.Title, m.Place, curated.CoverId, show, m.CandidateIds.Count,
                    mood, track?.Id, hash, now, old?.UserMood, old?.Hidden ?? false) { CandidateIds = candidateIds };
            }
            if (next is null) continue;
            result.Add(next);
            previousTrack = next.Track;
        }

        // 年度回顾（docs/design/year-review.md）
        var tripsAndEvents = found.Where(m => m.Kind is MemoryKind.Trip or MemoryKind.Event).ToList();
        foreach (int year in YearReview.Years(photos, today, IsDocument))
        {
            var next = ComputeYear(year, photos, tripsAndEvents, byId, videoPhotos, durations, removed, stored, info, text, docScores,
                IsDocument, blur, tracks, previousTrack, now);
            if (next is null) continue;
            result.Add(next);
            previousTrack = next.Track;
        }

        var stored2 = PersonMemoryFinder.DistinctCovers(result, id => faceShares.GetValueOrDefault(id),
            id => byId.TryGetValue(id, out var c) && (c.Width ?? 0) > (c.Height ?? 0));
        _db.ReplaceMemories([.. stored2]);
        lock (_lock) _lastRunDay = today;
        Publish(_db.GetMemories());
        return (found, candidates, memoryVideos);
    }

    /// <summary>
    /// 一年的年度回顾：分章节、按章节分名额、每章精选，片段每章最多一段；章节字幕和结尾卡的数存在 <see cref="StoredMemory.Details"/>。
    /// 精选出来不到 <see cref="MemoryCurator.MinPhotos"/> 张时不出。
    /// </summary>
    private static StoredMemory? ComputeYear(int year, IReadOnlyList<MemoryPhoto> photos, IReadOnlyList<Memory> tripsAndEvents,
        Dictionary<long, DuplicateCandidate> byId, IReadOnlyList<MemoryPhoto> videoPhotos, Dictionary<long, double> durations,
        Dictionary<string, HashSet<long>> removed, Dictionary<string, StoredMemory> stored,
        Dictionary<long, (double? Lat, double? Lon, bool IsLive, string? UserPlace)> info, Dictionary<long, (int Chars, double Area)> text,
        IReadOnlyDictionary<long, double> docScores, Func<long, bool> isDocument, double? blur, IReadOnlyList<MusicTrack> tracks,
        string? previousTrack, DateTime now)
    {
        var chapters = YearReview.Chapters(year, photos, tripsAndEvents, isDocument);
        if (chapters.Count == 0) return null;
        var memberIds = chapters.SelectMany(c => c.PhotoIds).ToList();
        var members = memberIds.Select(id => byId[id]).OrderBy(c => c.TakenAt).ThenBy(c => c.Id).ToList();
        var start = members[0].TakenAt;
        var end = members[^1].TakenAt;
        string id = YearReview.Id(year);
        var m = new Memory(id, MemoryKind.Year, new DateTime(year, 1, 1), new DateTime(year, 12, 31, 23, 59, 59), MemoryTitles.Year(year), null,
            members.Select(c => c.Id).ToList());
        var gone = removed.GetValueOrDefault(id);
        stored.TryGetValue(id, out var old);
        var mood = old?.UserMood ?? MusicLibrary.DefaultMood(m, []);
        var track = MusicLibrary.ChooseFor(MemoryKind.Year, tracks, mood, id, previousTrack);
        var videos = MemoryClips.VideosIn(m, videoPhotos).Select(v => byId[v.Id]).ToList();
        var clipInput = videos.Where(v => gone is null || !gone.Contains(v.Id))
            .Select(v => new ClipCandidate(v.Id, v.TakenAt, durations[v.Id], v.IsFavorite)).ToList();
        var candidateIds = members.Concat(videos).OrderBy(c => c.TakenAt).ThenBy(c => c.Id).Select(c => c.Id).ToList();
        var inYear = photos.Where(p => p.TakenAt.Year == year).ToList();
        var details = new YearDetails(year, inYear.Count(p => YearReview.Counts(p, isDocument)),
            tripsAndEvents.Count(t => t.Kind == MemoryKind.Trip && t.Start.Year <= year && t.End.Year >= year),
            tripsAndEvents.Count(t => t.Kind == MemoryKind.Event && t.Start.Year == year),
            [.. chapters.Where(c => c.Caption is not null).Select(c => new YearCaption(c.Start, c.Caption!))]);
        // 章节也算进输入（同样的照片，回忆页的旅行、事件变了也要重挑）
        var chapterSig = string.Join(";", chapters.Select(c => FormattableString.Invariant($"{c.Kind}:{c.PhotoIds.Count}:{c.PhotoIds[0]}:{c.Caption}")));
        var hash = InputHash(m, members, gone, info, text, mood, track, blur, null, clipInput, isDocument,
            FormattableString.Invariant($"year1|{chapterSig}|{details.Photos}|{details.Trips}|{details.Events}"));
        if (old is not null && old.InputHash == hash) return old with { CandidateIds = candidateIds };

        var options = MusicFitter.YearReview;
        int slots = track is null ? MusicFitter.Fit(null, int.MaxValue, options).PhotoCount : MusicFitter.MaxSlots(track, options);
        double slotSec = MusicFitter.SlotSec(track, options);
        var clips = MemoryClips.Pick(YearReview.OneClipPerChapter(clipInput, chapters, slotSec), slotSec, slots, maxClips: chapters.Count);
        int target = slots - clips.Sum(c => c.Slots);
        var covers = new Dictionary<int, long?>();
        var picks = YearReview.Pick(chapters, target, (i, quota) =>
        {
            var input = chapters[i].PhotoIds.Where(pid => gone is null || !gone.Contains(pid))
                .Select(pid => byId[pid])
                .Select(c => MemorySharpness.ToCuratePhoto(c, text.GetValueOrDefault(c.Id), info.GetValueOrDefault(c.Id).IsLive)
                    with { DocumentScore = docScores.GetValueOrDefault(c.Id) })
                .ToList();
            var curated = MemoryCurator.Curate(input, blur, new MemoryCurator.Options { TargetCount = quota });
            covers[i] = curated.CoverId;
            return curated.PhotoIds;
        });
        var photoIds = picks.SelectMany(p => p).Select(pid => byId[pid]).OrderBy(c => c.TakenAt).ThenBy(c => c.Id).Select(c => c.Id).ToList();
        if (photoIds.Count < MemoryCurator.MinPhotos(MemoryKind.Year)) return null;
        // 封面：收藏的横图里最清楚的；没有就用最大那章的封面
        var cover = photoIds.Select(pid => byId[pid]).Where(c => c.IsFavorite && (c.Width ?? 0) > (c.Height ?? 0))
                        .OrderByDescending(c => c.Sharpness ?? 0).ThenBy(c => c.Id).Select(c => (long?)c.Id).FirstOrDefault()
                    ?? Enumerable.Range(0, chapters.Count).OrderByDescending(i => chapters[i].PhotoIds.Count).ThenBy(i => i)
                        .Select(i => covers.GetValueOrDefault(i)).FirstOrDefault(c => c is not null)
                    ?? photoIds[0];
        var show = clips.Count == 0 ? photoIds : MemoryClips.Merge(
                photoIds.Select(pid => (pid, byId[pid].TakenAt)).ToList(),
                clips.Select(c => (c, byId[c.Id].TakenAt, durations[c.Id])).ToList())
            .Select(x => x.Id).ToList();
        return new StoredMemory(id, MemoryKind.Year, start, end, m.Title, null, cover, show, members.Count,
            mood, track?.Id, hash, now, old?.UserMood, old?.Hidden ?? false) { CandidateIds = candidateIds, Details = details.ToJson() };
    }

    /// <summary>
    /// 精选的全部输入：回忆本身、候选的收藏 / 编辑 / 尺寸 / pHash / 清晰度 / 字数（人物回忆还有脸的大小）、用户去掉的、情绪、曲子、糊的门槛，
    /// 还有能挑的视频（时间、时长、收藏）。
    /// 一样就不用再精选（结果是确定的）。
    /// </summary>
    private static string InputHash(Memory m, IReadOnlyList<DuplicateCandidate> members, HashSet<long>? removed,
        Dictionary<long, (double? Lat, double? Lon, bool IsLive, string? UserPlace)> info, Dictionary<long, (int Chars, double Area)> text,
        MusicMood mood, MusicTrack? track, double? blur, IReadOnlyDictionary<long, double>? faceShares = null,
        IReadOnlyList<ClipCandidate>? clips = null, Func<long, bool>? isDocument = null, string? extra = null)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInvariant($"{m.Kind}|{m.Start.Ticks}|{m.End.Ticks}|{m.Title}|{m.Place}|{mood}|{track?.Id}|{track?.Bpm}|{track?.DurationSec}|{blur:F2}\n"));
        foreach (var c in members)
        {
            var (chars, area) = text.GetValueOrDefault(c.Id);
            sb.Append(CultureInvariant(
                $"{c.Id},{c.TakenAt.Ticks},{c.IsFavorite},{c.IsEdited},{info.GetValueOrDefault(c.Id).IsLive},{c.Width},{c.Height},{c.Sharpness:F3},{(int)c.PhashState},{c.Phash},{chars},{area:F3}"));
            if (faceShares is not null) sb.Append(CultureInvariant($",{faceShares.GetValueOrDefault(c.Id):F3}"));
            // 场景模型认出是拍文件的（没有这样的照片时和原来一样，不用全部重新精选）
            if (isDocument?.Invoke(c.Id) == true) sb.Append(",doc");
            sb.Append('\n');
        }
        if (removed is not null)
            foreach (var id in removed.Order()) sb.Append('-').Append(id).Append('\n');
        // 没有视频时和原来一样（升级后不用全部重新精选）；挑片段的规则改了就改这个版本号，有视频的回忆重新挑
        // （2：几分钟内拍的几段只挑一段）
        if (clips is { Count: > 0 }) sb.Append("clips2\n");
        foreach (var v in clips ?? [])
            sb.Append(CultureInvariant($"v{v.Id},{v.TakenAt.Ticks},{v.DurationSec:F2},{v.IsFavorite}\n"));
        if (extra is not null) sb.Append(extra).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())), 0, 12);
    }

    private static string CultureInvariant(FormattableString s) => FormattableString.Invariant(s);

    private void Publish(IReadOnlyList<StoredMemory> memories)
    {
        lock (_lock)
        {
            _memories = memories;
            _status = _status with { Count = memories.Count(m => !m.Hidden) };
        }
        MemoriesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task WaitWhilePausedAsync(int done, int total, CancellationToken ct)
    {
        while (IsPaused())
        {
            SetStatus(MemoryAnalysisPhase.Waiting, done, total);
            await Task.Delay(s_pausePoll, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
    }

    private void SetStatus(MemoryAnalysisPhase phase, int done, int total)
    {
        lock (_lock) _status = _status with { Phase = phase, Done = done, Total = total };
    }

    public async ValueTask DisposeAsync()
    {
        Task? loop;
        lock (_lock)
        {
            _shutdown.Cancel();
            loop = _loop;
        }
        if (loop is not null) { try { await loop.ConfigureAwait(false); } catch { } }
        _shutdown.Dispose();
    }
}
