using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public const int LatestLimit = 500;

    private readonly LibraryService _library;
    private CancellationTokenSource? _scanCts;
    private Task? _scanLoop;
    private bool _rescanRequested;
    private (int Files, long Bytes) _cacheSize;
    private DateTime _lastCacheMeasure;
    private bool _measuring;
    private bool _refreshingTimeline;
    private int _lastRefreshWritten;
    private DateTime _lastTimelineRefresh;
    private bool _firstScanDone;
    /// <summary>清理旧缩略图缓存的状态（诊断里显示）；null 时显示上次的结果。</summary>
    private string? _cleanupState;

    public MainViewModel(LibraryService library)
    {
        _library = library;
        DatabasePath = library.Database.DatabasePath;
        DataDirectory = Path.GetDirectoryName(DatabasePath) ?? "";
        CrashLogPath = Path.Combine(DataDirectory, "crash.log");
    }

    public ObservableCollection<FolderItem> Folders { get; } = new();
    public ObservableCollection<PhotoRow> LatestPhotos { get; } = new();

    public string DatabasePath { get; }

    private Platform.LocalSendService? _localSend;

    /// <summary>LocalSend 接收（docs/design/localsend.md）：设置页开关，主窗口显示弹窗和进度。</summary>
    public Platform.LocalSendService LocalSend => _localSend ??= new(System.IO.Path.GetDirectoryName(DatabasePath)!);
    public string DataDirectory { get; }
    /// <summary>App 把未处理异常写在这里（见 App.LogCrash）。</summary>
    public string CrashLogPath { get; }

    // ---------------- 首页状态行 ----------------

    /// <summary>首页右上角唯一的扫描信息：「已是最新 · 10,870 项」/「正在扫描… 1,234 / 11,671」。</summary>
    [ObservableProperty]
    public partial string StatusLine { get; set; } = "";

    /// <summary>扫描进度 0–100；还不知道总数时为 null（进度条转圈）。</summary>
    [ObservableProperty]
    public partial double? ScanPercent { get; set; }

    private ScanProgress? _lastProgress;

    private void UpdateStatusLine()
    {
        if (!IsScanning)
        {
            StatusLine = Timeline.Count == 0 && Folders.Count == 0 ? L("尚未添加照片文件夹") : L($"已是最新 · {Timeline.Count:N0} 项");
            ScanPercent = null;
            return;
        }
        if (_lastProgress is { Found: > 0 } p && p.Phase is ScanPhase.Enumerating or ScanPhase.Finishing)
        {
            int done = Math.Min(p.Found, p.Unchanged + p.Written + p.Errors);
            StatusLine = L($"正在扫描… {done:N0} / {p.Found:N0}");
            ScanPercent = 100.0 * done / p.Found;
        }
        else
        {
            StatusLine = L("正在扫描…");
            ScanPercent = null;
        }
    }

    partial void OnIsScanningChanged(bool value)
    {
        if (value) _lastProgress = null;
        UpdateStatusLine();
    }

    public ThumbnailService Thumbnails => _library.Thumbnails;

    /// <summary>地图上的照片和视频的位置（后台线程调用）。</summary>
    public System.Collections.Generic.IReadOnlyList<(long Id, double Latitude, double Longitude, long TakenAtTicks)> GetPhotoLocations() =>
        _library.Database.GetPhotoLocations();

    /// <summary>照片的实况视频路径（不是实况照片时为 null）。查数据库，在后台线程调用。</summary>
    public string? FindLiveVideo(long photoId) => _library.Database.FindLiveVideo(photoId);

    /// <summary>读编辑配方（后台线程调用）。</summary>
    public Core.Editing.EditRecipe? GetEdit(long photoId) => _library.Database.GetEdit(photoId);

    /// <summary>
    /// 一张照片上脸（和猫狗）的中点（相对转正后的照片 0–1，按面积加权）；没有分析过、没有脸返回 null。
    /// 导出视频铺满画面时往那边挪（docs/design/memory-export.md 第 13 节）。
    /// </summary>
    /// <summary>一张照片上的人脸（和猫狗）框，0–1，转正后的原图坐标。贺卡的默认位置要用（后台线程调用）。</summary>
    public System.Collections.Generic.IReadOnlyList<(double X, double Y, double Width, double Height)> GetFaceBoxes(long photoId) =>
        _library.Database.GetFaces(photoId).Select(f => ((double)f.X, (double)f.Y, (double)f.W, (double)f.H)).ToList();

    /// <summary>一张照片上的人脸框（不含猫狗），0–1，转正后的原图坐标。编辑器的自动增强按人脸定明暗（后台线程调用）。</summary>
    public System.Collections.Generic.IReadOnlyList<(double X, double Y, double W, double H)> GetPersonFaceBoxes(long photoId) =>
        _library.Database.GetFaces(photoId).Where(f => f.Kind == Core.Faces.FaceKind.Person)
            .Select(f => ((double)f.X, (double)f.Y, (double)f.W, (double)f.H)).ToList();

    public (double X, double Y)? GetFaceFocus(long photoId) =>
        Core.Video.FrameFit.FocusOf(_library.Database.GetFaces(photoId).Select(f => ((double)f.X, (double)f.Y, (double)f.W, (double)f.H)));

    /// <summary>保存编辑（空配方 = 复原），然后刷新时间线（缩略图的缓存键里有配方哈希，会按新配方重新生成）。</summary>
    public async Task<string?> SaveEditAsync(long photoId, Core.Editing.EditRecipe recipe)
    {
        var hash = await Task.Run(() => _library.Database.SaveEdit(photoId, recipe));
        await RefreshPhotosAsync();
        RequestScene();   // 缩略图变了：按内容重新分析（docs/design/scene-search.md 第 6 节）
        return hash;
    }

    /// <summary>收藏 / 取消收藏，然后刷新时间线（侧边栏数量、格子上的心形、「收藏」相簿都跟着变）。</summary>
    public async Task SetFavoriteAsync(long photoId, bool favorite)
    {
        await Task.Run(() => _library.Database.SetFavorite(photoId, favorite));
        await RefreshPhotosAsync();
    }

    // ---------------- 智能相簿 ----------------

    [ObservableProperty]
    public partial string FavoriteCountText { get; set; } = "";

    [ObservableProperty]
    public partial string LiveCountText { get; set; } = "";

    [ObservableProperty]
    public partial string VideoCountText { get; set; } = "";

    [ObservableProperty]
    public partial string EditedCountText { get; set; } = "";

    [ObservableProperty]
    public partial string ScreenshotCountText { get; set; } = "";

    private void UpdateAlbumCounts(TimelineIndex t)
    {
        FavoriteCountText = Count(t, p => p.IsFavorite);
        LiveCountText = Count(t, p => p.IsLive && !p.IsVideo);
        VideoCountText = t.VideoCount > 0 ? t.VideoCount.ToString("N0", Loc.Culture) : "";
        EditedCountText = Count(t, p => p.IsEdited);
        ScreenshotCountText = Count(t, p => p.IsScreenshot);

        static string Count(TimelineIndex t, Func<TimelinePhoto, bool> f) => t.CountWhere(f) is > 0 and var n ? n.ToString("N0", Loc.Culture) : "";
    }

    [ObservableProperty]
    public partial string ThumbnailStatus { get; set; } = "";

    // ---------------- HEIC 支持 ----------------

    public Imaging.HeifStatus HeifStatus { get; private set; } = Imaging.HeifStatus.Ready;

    /// <summary>库里有 HEIC、但系统解不了时为 true，界面显示提示条。</summary>
    [ObservableProperty]
    public partial bool ShowHeifWarning { get; set; }

    [ObservableProperty]
    public partial string HeifWarningTitle { get; set; } = "";

    [ObservableProperty]
    public partial string HeifWarningMessage { get; set; } = "";

    public string HeifStoreUri => HeifStatus == Imaging.HeifStatus.MissingHeifExtension
        ? Imaging.HeifSupport.HeifStoreUri
        : Imaging.HeifSupport.HevcStoreUri;

    /// <summary>
    /// 检测 HEIC 解码能力并更新提示条。能解码时，把之前因缺解码器而失败的 HEIC 缩略图重新排队
    ///（用户装好扩展后点「重新检测」，或下次启动时自动生效）。
    /// </summary>
    public async Task RefreshHeifSupportAsync()
    {
        var dataDir = System.IO.Path.GetDirectoryName(DatabasePath);
        HeifStatus = await Imaging.HeifSupport.DetectAsync(dataDir);
        var heicCount = await Task.Run(() => _library.Database.CountPhotosByFormat("heic"));

        if (HeifStatus == Imaging.HeifStatus.Ready)
        {
            ShowHeifWarning = false;
            var requeued = await Task.Run(() => _library.Database.ResetFailedThumbnails("heic"));
            if (requeued > 0)
            {
                Thumbnails.StartBackgroundFill();
                TimelineThumbnailsInvalidated?.Invoke(this, EventArgs.Empty);
            }
            return;
        }

        ShowHeifWarning = heicCount > 0;
        if (HeifStatus == Imaging.HeifStatus.MissingHeifExtension)
        {
            HeifWarningTitle = L($"有 {heicCount:N0} 张 HEIC 照片无法显示");
            HeifWarningMessage = L("系统缺少「HEIF 图像扩展」（免费）。安装后请点击「重新检测」。");
        }
        else
        {
            HeifWarningTitle = L($"有 {heicCount:N0} 张 HEIC 照片无法显示");
            HeifWarningMessage = L("系统缺少「HEVC 视频扩展」，HEIC（iPhone 默认格式）需要它进行解码。安装后请点击「重新检测」。");
        }
        OnPropertyChanged(nameof(HeifStoreUri));
    }

    // ---------------- RAW 支持（docs/design/raw.md） ----------------

    /// <summary>库里有要「RAW 图像扩展」的 RAW、系统没装时为 true，界面显示提示条。</summary>
    [ObservableProperty]
    public partial bool ShowRawWarning { get; set; }

    [ObservableProperty]
    public partial string RawWarningTitle { get; set; } = "";

    /// <summary>检测 RAW 解码器并更新提示条；装好了就把失败的 RAW 缩略图重新排队。</summary>
    public async Task RefreshRawSupportAsync()
    {
        var dataDir = System.IO.Path.GetDirectoryName(DatabasePath);
        bool installed = Imaging.RawSupport.IsInstalled(dataDir);
        if (installed)
        {
            ShowRawWarning = false;
            var requeued = await Task.Run(() => _library.Database.ResetFailedRawThumbnails());
            if (requeued > 0)
            {
                Thumbnails.StartBackgroundFill();
                TimelineThumbnailsInvalidated?.Invoke(this, EventArgs.Empty);
            }
            return;
        }
        var count = await Task.Run(() => _library.Database.CountVisibleRawNeedingExtension());
        RawWarningTitle = L($"有 {count:N0} 张 RAW 照片无法显示");
        ShowRawWarning = count > 0;
    }

    /// <summary>需要时间线丢掉内存里的缩略图并重新请求（例如 HEIC 解码器刚装好）。</summary>
    public event EventHandler? TimelineThumbnailsInvalidated;

    /// <summary>当前的照片快照，时间线视图订阅它的变化。</summary>
    [ObservableProperty]
    public partial TimelineIndex Timeline { get; set; } = TimelineIndex.Empty;

    partial void OnTimelineChanged(TimelineIndex value)
    {
        UpdateAlbumCounts(value);
        UpdateStatusLine();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotScanning))]
    public partial bool IsScanning { get; set; }

    public bool IsNotScanning => !IsScanning;

    [ObservableProperty]
    public partial string ScanStatus { get; set; } = "";

    [ObservableProperty]
    public partial string LibrarySummary { get; set; } = "";

    /// <summary>启动时调用：载入已有数据，然后在后台做一次增量扫描。</summary>
    public async Task InitializeAsync()
    {
        await RefreshFoldersAsync();
        await ScrubIfPendingAsync();        // 私密相册：上次没清成的数据库空闲空间（docs/design/private-album.md）
        await RefreshPhotosAsync();
        await RefreshHeifSupportAsync();
        await RefreshRawSupportAsync();
        // 视频缩略图失败多半是缺解码器（装了扩展之后就好了）或文件当时被占用：每次启动重试一次
        await Task.Run(() =>
        {
            _library.Database.ResetFailedThumbnails("mov");
            _library.Database.ResetFailedThumbnails("mp4");
        });
        Thumbnails.StartBackgroundFill();   // 上次没做完的先补
        _ = ThumbnailStatusLoopAsync();
        await PurgeExpiredTrashAsync();     // 最近删除里满 30 天的移到 Windows 回收站
        StartDuplicateAnalysis();           // 扫描时会暂停，扫描完再来一轮
        StartOcr();                         // 扫描、补缩略图、重复分析时暂停
        StartFaces();                       // 文字识别也做完了才开始（docs/design/people-pets.md 8.3 节）
        StartScene();                       // 人物识别也做完了才开始（docs/design/scene-search.md 第 6 节）
        StartLookup();                      // 跟在场景分析后面（docs/design/visual-lookup.md 第 6 节）
        RefreshRetouchModelState();
        Imaging.RetouchService.CleanupSoon();   // 90 天没用过的修补缓存（docs/design/retouch.md 4.2）
        RefreshColorizeModelState();
        Imaging.ColorizeService.CleanupSoon();  // 90 天没用过的颜色图（docs/design/colorize.md 第 6 节）
        if (Imaging.CartoonService.IsAvailable) CartoonModelInstaller.Instance.Refresh();
        Imaging.CartoonService.CleanupSoon();   // 上次留下的临时文件（docs/design/cartoon-generative.md 第 5 节）
        RefreshCutoutModelState();
        Imaging.CutoutService.TrimSoon();       // 抠图缓存超过 500 MB 删最久没用的（docs/design/subject-cutout.md 第 7 节）
        StartMemoryAnalysis();              // 先出上次算好的；别的后台活都做完再算
        StartWatching();                    // 文件夹里有变化就自动扫（docs/design/folder-watch.md）
        RequestScan();
        _ = CleanThumbnailCacheAsync();     // 等扫描、补缩略图、重复分析都结束后清一次旧缓存
    }

    /// <summary>
    /// 每次启动清理一次旧缩略图缓存（键变了留下的文件，见 ThumbnailCacheCleaner）。
    /// 第一次扫描结束、后台补缩略图和重复分析都停了才开始；清理中又开始扫描、导入时停下来等。
    /// </summary>
    private async Task CleanThumbnailCacheAsync()
    {
        bool Busy() => !_firstScanDone || IsScanning || ImportBusy() || Thumbnails.GetStats().IsBackgroundRunning ||
                       Duplicates?.Status.Phase is { } ph && ph != Core.Duplicates.DuplicateAnalysisPhase.Idle;
        try
        {
            _cleanupState = L("等待扫描和缩略图补全完成");
            // 扫描结束后补缩略图、重复分析才排上：连续 10 秒都空闲才开始
            for (int idle = 0; idle < 2; idle = Busy() ? 0 : idle + 1)
                await Task.Delay(TimeSpan.FromSeconds(5));
            _cleanupState = L("正在清理…");
            var r = await Thumbnails.CleanCacheAsync(Busy);
            AppSettings.LastThumbnailCleanup = (r.FinishedUtc.Ticks, r.FilesDeleted + r.TempFilesDeleted, r.BytesDeleted);
            _cleanupState = null;
            _lastCacheMeasure = default;
        }
        catch (OperationCanceledException) { _cleanupState = null; }
        catch (Exception ex) { _cleanupState = L("失败：") + ex.Message; }
    }

    private string DescribeCleanup()
    {
        if (_cleanupState is not null) return L("清理旧缓存：") + _cleanupState;
        var (at, files, bytes) = AppSettings.LastThumbnailCleanup;
        if (at == 0) return L("清理旧缓存：尚未清理");
        var when = new DateTime(at, DateTimeKind.Utc).ToLocalTime();
        return L($"上次清理旧缓存：{when:yyyy-MM-dd HH:mm} · 已删除 {files:N0} 个文件 / {bytes / 1024.0 / 1024.0:F1} MB");
    }

    /// <summary>删掉全部缩略图缓存，重新生成（测速用）。</summary>
    public async Task ClearThumbnailCacheAsync()
    {
        await Thumbnails.ClearCacheAsync();
        await Task.Run(Imaging.LiveEffectCache.Clear);   // 实况效果的缓存一起清（用到时再做）
        await Task.Run(Imaging.CutoutService.Cache.Clear);   // 找到的主体也清（docs/design/subject-cutout.md 第 7 节）
        Imaging.WicThumbnailEncoder.ResetTimings();
        _lastCacheMeasure = default;
        // 让界面上的格子重新请求
        await RefreshPhotosAsync();
        TimelineThumbnailsInvalidated?.Invoke(this, EventArgs.Empty);
        Thumbnails.StartBackgroundFill();
    }

    /// <summary>在 UI 线程上定时刷新缩略图统计。</summary>
    private async Task ThumbnailStatusLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        while (await timer.WaitForNextTickAsync())
        {
            var s = Thumbnails.GetStats();

            // 遍历缓存目录有成本：生成中每 5 秒量一次，空闲时 30 秒一次
            var interval = s.IsBackgroundRunning ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(30);
            if (!_measuring && DateTime.UtcNow - _lastCacheMeasure > interval)
            {
                _measuring = true;
                _lastCacheMeasure = DateTime.UtcNow;
                _cacheSize = await Task.Run(Thumbnails.MeasureCache);
                _measuring = false;
            }

            var head = s.IsBackgroundRunning
                ? L($"缩略图：正在后台生成，剩余约 {s.BackgroundRemaining:N0} 张")
                : L("缩略图：空闲");
            var line = L($"{head} · 本次已生成 {s.GeneratedThisSession:N0}（平均 {s.AverageMilliseconds:F0} ms/张）") +
                       L($" · 失败 {s.FailedThisSession:N0} · 界面排队 {s.InteractiveQueued:N0}") +
                       L($" · 缓存 {_cacheSize.Files:N0} 个文件 / {_cacheSize.Bytes / 1024.0 / 1024.0:F1} MB") +
                       $"\n{DescribeCleanup()}";
            if (Imaging.WicThumbnailEncoder.DescribeTimings() is { } phases) line += L($"\n分阶段：{phases}");
            if (s.LastError is not null) line += L($"\n最近一次失败：{s.LastError}");
            // 网盘「仅在线」的照片不做缩略图（docs/design/folder-watch.md）
            if (await Task.Run(_library.Database.CountOnlineOnly) is var online and > 0)
                line += L($"\n网盘中「仅在线」的 {online:N0} 张：不生成缩略图、不读取内容，打开或下载到本地后再处理");
            line += L($"\n监听：{(_library.Watcher.Folders.Count == 0 ? L("无") : string.Join(L("、"), _library.Watcher.Folders))}");
            ThumbnailStatus = line;
            await UpdateDuplicateStatusAsync();
            await UpdateOcrStatusAsync();
            await UpdateFaceStatusAsync();
            await UpdateSceneStatusAsync();
            UpdateMemoryStatus();
        }
    }

    /// <summary>返回 null 表示成功，否则是要显示给用户的错误。</summary>
    public async Task<string?> AddFolderAsync(string path)
    {
        var (_, error) = await Task.Run(() => _library.TryAddFolder(path));
        if (error is not null) return error;

        await RefreshFoldersAsync();
        RequestScan();
        return null;
    }

    /// <summary>
    /// 看图模式的「加入图库」：文件夹已经在某个图库文件夹里面就只重新扫描，否则把它加进来。
    /// 返回要提示给用户的话。
    /// </summary>
    public async Task<string> AddToLibraryAsync(string folder)
    {
        if (await Task.Run(() => _library.FindFolderCovering(folder)) is not null)
        {
            RequestScan();
            return L("此文件夹已在图库中，正在扫描…");
        }
        return await AddFolderAsync(folder) ?? L("已添加到图库，正在扫描…");
    }

    public async Task RemoveFolderAsync(FolderItem folder)
    {
        // 扫描可能正在写这个文件夹的数据，先停下来再删
        var wasScanning = IsScanning;
        await StopScanAsync();

        await Task.Run(() => _library.RemoveFolder(folder.Id));
        await RefreshFoldersAsync();
        await RefreshPhotosAsync();

        if (wasScanning) RequestScan();
    }

    /// <param name="quiet">文件夹监听引起的（docs/design/folder-watch.md）：扫完什么都没变就不刷新界面。</param>
    public void RequestScan(bool quiet = false)
    {
        if (!quiet) _nextScanQuiet = false;
        if (_scanLoop is { IsCompleted: false })
        {
            // 正在扫描：结束后再来一轮（新加的文件夹会在那一轮里扫）
            _rescanRequested = true;
            return;
        }
        _scanLoop = ScanLoopAsync();
    }

    /// <summary>下一轮扫描是不是只由文件夹监听引起的（有一次手动 / 别的请求就不是）。</summary>
    private bool _nextScanQuiet = true;

    /// <summary>开始监听图库文件夹：有变化就安静地扫一遍。启动时调一次。</summary>
    private void StartWatching()
    {
        var ui = SynchronizationContext.Current;
        // 投递到 UI 线程的回调里抛异常会直接结束进程（0xC000027B），兜住
        _library.Watcher.Changed += () => ui?.Post(_ =>
        {
            try
            {
                _nextScanQuiet = _nextScanQuiet || _scanLoop is not { IsCompleted: false };
                RequestScan(quiet: true);
            }
            catch (Exception ex) { App.LogCrash("文件夹监听", ex); }
        }, null);
    }

    public void CancelScan() => _scanCts?.Cancel();

    private async Task StopScanAsync()
    {
        _rescanRequested = false;
        _scanCts?.Cancel();
        if (_scanLoop is not null)
        {
            try { await _scanLoop; } catch { }
        }
    }

    private async Task ScanLoopAsync()
    {
        IsScanning = true;
        try
        {
            do
            {
                _rescanRequested = false;
                bool quiet = _nextScanQuiet && _firstScanDone;
                _nextScanQuiet = true;
                using var cts = new CancellationTokenSource();
                _scanCts = cts;

                // Progress<T> 在 UI 线程上创建，回调会自动回到 UI 线程
                _lastRefreshWritten = 0;
                var progress = new Progress<ScanProgress>(p =>
                {
                    ScanStatus = FormatProgress(p);
                    _lastProgress = p;
                    UpdateStatusLine();
                    MaybeRefreshDuringScan(p);
                });
                var result = await Task.Run(() => _library.Scanner.ScanAsync(null, progress, cts.Token));
                _scanCts = null;

                ScanStatus = FormatProgress(result);
                await RefreshFoldersAsync();
                // 监听引起的、扫完什么都没变（只是别的程序碰了一下文件）：不刷新界面、不重新开后台任务
                if (quiet && result.Phase == ScanPhase.Completed && result.Written == 0 && result.Removed == 0 && result.SidecarsRead == 0)
                    continue;
                await RefreshPhotosAsync();
                await RefreshHeifSupportAsync();    // 新扫到的 HEIC 可能需要提示
                await RefreshRawSupportAsync();     // 新扫到的 RAW 也一样
                Thumbnails.StartBackgroundFill();
                RequestDuplicateAnalysis();
                RequestOcr();
                RequestFaces();
                RequestScene();
                _library.Sidecars.RetryFailedNow();   // U 盘插回来了、网盘上线了：写不进去的马上再试
                _firstScanDone = true;

                if (result.Phase == ScanPhase.Cancelled) break;
            }
            while (_rescanRequested);
        }
        finally
        {
            IsScanning = false;
        }
    }

    private async Task RefreshFoldersAsync()
    {
        var folders = await Task.Run(_library.GetFolders);
        Folders.Clear();
        foreach (var f in folders) Folders.Add(new FolderItem(f));
        UpdateStatusLine();
        // 文件夹加了、删了、U 盘插回来了：重新监听（不存在的文件夹跳过）
        _library.Watcher.Watch(folders.Select(f => f.Path));
    }

    private async Task RefreshPhotosAsync()
    {
        var (timeline, latest, trash) = await Task.Run(() =>
        {
            FixPersonCovers();   // 头像那张进了最近删除、被删了：人物页马上换一张（不等下次分组）
            return (_library.LoadTimeline(), _library.Database.GetLatestPhotos(LatestLimit), _library.LoadTrash());
        });

        Trash = trash;
        Timeline = timeline;
        LibrarySummary = Summarize(timeline);
        LatestPhotos.Clear();
        foreach (var p in latest) LatestPhotos.Add(new PhotoRow(p));
        await RefreshAlbumsAsync();
        RequestMemoriesSoon();   // 收藏、日期、位置、删除都会走到这里
    }

    /// <summary>扫描进行中时，最多每 3 秒刷新一次时间线，让新照片陆续出现。</summary>
    private async void MaybeRefreshDuringScan(ScanProgress p)
    {
        if (_refreshingTimeline || p.Written == _lastRefreshWritten) return;
        if (DateTime.UtcNow - _lastTimelineRefresh < TimeSpan.FromSeconds(3)) return;

        _refreshingTimeline = true;
        _lastRefreshWritten = p.Written;
        try
        {
            var timeline = await Task.Run(_library.LoadTimeline);
            Timeline = timeline;
            LibrarySummary = Summarize(timeline);
        }
        catch { }
        finally
        {
            _lastTimelineRefresh = DateTime.UtcNow;
            _refreshingTimeline = false;
        }
    }

    private static string Summarize(TimelineIndex t) => t.VideoCount == 0
        ? L($"共 {t.Count:N0} 张照片")
        : L($"共 {t.Count - t.VideoCount:N0} 张照片、{t.VideoCount:N0} 个视频");

    private static string FormatProgress(ScanProgress p)
    {
        var head = p.Phase switch
        {
            ScanPhase.Completed => L("扫描完成"),
            ScanPhase.Cancelled => L("扫描已取消"),
            ScanPhase.Failed => L("扫描失败"),
            _ => L($"正在扫描 ({p.FoldersDone + 1}/{p.FoldersTotal})：{p.CurrentFolder}"),
        };
        var line = L($"{head}\n已发现 {p.Found:N0} · 未变化 {p.Unchanged:N0} · 需处理 {p.Queued:N0} · ") +
                   L($"已写入 {p.Written:N0} · 已移除 {p.Removed:N0} · 读取失败 {p.Errors:N0} · ") +
                   L($"用时 {p.Elapsed.TotalSeconds:F1} 秒");
        return string.IsNullOrEmpty(p.Message) ? line : line + "\n" + p.Message;
    }
}

public sealed class FolderItem
{
    public FolderItem(LibraryFolder f)
    {
        Id = f.Id;
        Path = f.Path;
        Name = System.IO.Path.GetFileName(f.Path) is { Length: > 0 } n ? n : f.Path;
        LastScanText = f.LastScanAtUtc is { } t
            ? L($"上次扫描：{t.ToLocalTime():yyyy-MM-dd HH:mm:ss}")
            : L("尚未扫描");
    }

    public long Id { get; }
    public string Name { get; }
    public string Path { get; }
    public string LastScanText { get; }
}

public sealed class PhotoRow
{
    public PhotoRow(PhotoSummary p)
    {
        ThumbnailKey = p.ThumbnailKey;
        FileName = Path.GetFileName(p.RelativePath);
        FullPath = Path.Combine(p.FolderPath, p.RelativePath);
        TakenText = p.TakenAt.ToString("yyyy-MM-dd HH:mm:ss");
        SourceText = p.TakenAtSource switch
        {
            TakenAtSource.ExifOriginal => L("EXIF 拍摄时间"),
            TakenAtSource.ExifDigitized => L("EXIF 数字化时间"),
            TakenAtSource.ExifModified => L("EXIF 修改时间"),
            TakenAtSource.VideoCreationDate => L("视频拍摄时间"),
            TakenAtSource.VideoMovieHeader => L("视频创建时间"),
            TakenAtSource.FileName => L("文件名中的日期"),
            TakenAtSource.UserSet => L("手动调整"),
            _ => L("文件修改时间"),
        };
        SizeText = p.Width is { } w && p.Height is { } h ? $"{w}×{h}" : "?";
        if (p.Orientation != 1) SizeText += L($"  方向 {p.Orientation}");
        Format = p.Format.ToUpperInvariant();
        Camera = p.CameraModel ?? "";
    }

    public ThumbnailKey ThumbnailKey { get; }
    public string FileName { get; }
    public string FullPath { get; }
    public string TakenText { get; }
    public string SourceText { get; }
    public string SizeText { get; }
    public string Format { get; }
    public string Camera { get; }
}
