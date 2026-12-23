using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Core.Video;
using SmartPhoto.Imaging;
using SmartPhoto.ViewModels;
using Windows.Graphics.Imaging;

namespace SmartPhoto;

/// <summary>
/// 回忆导出视频（docs/design/memory-export.md 第 2、7、13 节）：回忆卡片右键「导出视频…」、放映回忆时控制条「导出视频」→ 对话框（画面横竖、清晰度）
/// →「另存为」→ 后台导出（对话框里看进度，或者「在后台继续」在提示条里看）→ 打开 / 在文件夹中显示 / 分享（第 14 节）；
/// 导完时窗口不在最前面就弹系统通知。同一时间只导一个；导出时关应用先问。
/// </summary>
public sealed partial class MainWindow
{
    private const long VideoMaxPixels = 40_000_000;
    private MemoryVideoJob? _videoJob;

    /// <summary>
    /// 要导出的回忆：照片、标题卡的字、封面、曲子；<see cref="OwnMusic"/> 是放映里换成的自己的音乐（文件或 Spotify 链接）。
    /// <see cref="Kind"/>、<see cref="Year"/>：年度回顾放得长，有章节字幕和结尾卡（docs/design/year-review.md 第 4 节）。
    /// </summary>
    private sealed record MemoryVideoSource(string Title, string? Detail, TimelineIndex Photos, long? CoverId, MusicTrack? Track, MusicMood Mood, string? OwnMusic,
        Core.Memories.MemoryKind Kind, Core.Memories.YearDetails? Year);

    /// <summary>正在导的一个视频。<see cref="Changed"/> 在界面线程上触发（进度、导完、出错）。</summary>
    private sealed class MemoryVideoJob(string name, string path)
    {
        public string Name { get; } = name;
        public string Path { get; } = path;
        public CancellationTokenSource Cts { get; } = new();
        public Stopwatch Watch { get; } = Stopwatch.StartNew();
        public double Progress { get; set; }
        public bool Done { get; set; }
        public bool Background { get; set; }
        public MemoryVideoResult? Result { get; set; }
        public Exception? Error { get; set; }
        public Task? Running { get; set; }
        public event Action? Changed;
        public void Raise() => Changed?.Invoke();

        /// <summary>「还要大约 20 秒」（刚开始算不准时不写）。</summary>
        public string Remaining()
        {
            double sec = Watch.Elapsed.TotalSeconds;
            if (Progress < 0.08 || sec < 1.5) return "";
            double left = sec / Progress * (1 - Progress);
            return left < 5 ? L("即将完成") : L($"剩余约 {FormatDuration(left)}");
        }
    }

    private void InitializeMemoryVideo()
    {
        MemoriesPageView.ExportRequested += (_, m) =>
        {
            var (title, detail, index, track) = MemoryParts(m);
            _ = ExportMemoryVideoAsync(new MemoryVideoSource(title, detail, index, m.CoverId, track, m.Mood, null, m.Kind, YearDetailsOf(m)), fromSlideshow: false);
        };
        Slideshow.MemoryExportRequested += (_, s) =>
            _ = ExportMemoryVideoAsync(new MemoryVideoSource(s.Show.Title, s.Show.Detail, s.Photos, s.Show.CoverId, s.Track, s.Mood, s.OwnMusic,
                s.Show.Kind, s.Show.Year), fromSlideshow: true);
    }

    private async Task ExportMemoryVideoAsync(MemoryVideoSource source, bool fromSlideshow)
    {
        try
        {
            if (_videoJob is { Done: false } running)
            {
                await MessageAsync(L("正在导出视频"), L($"「{running.Name}」尚未导出完成，请在完成后再导出下一个。"));
                return;
            }

            // 文件不在的照片、视频片段先去掉
            var (photos, missing) = await Task.Run(() =>
            {
                var keep = new HashSet<long>();
                for (int i = 0; i < source.Photos.Count; i++)
                    if (File.Exists(source.Photos.GetFullPath(i))) keep.Add(source.Photos.Photos[i].Id);
                return (source.Photos.Filter(p => keep.Contains(p.Id)), source.Photos.Count - keep.Count);
            });
            if (photos.CountWhere(p => !p.IsVideo) == 0)
            {
                await MessageAsync(L("导出视频"), L("此回忆中的照片已不在图库中，无可导出的内容。"));
                return;
            }

            // 配乐：放映里换成的自己的音乐（Spotify 不能录）→ 自带曲子 → 没有
            var notes = new List<string>();
            string? own = source.OwnMusic;
            if (own is not null && SpotifyLink.IsSpotify(own))
            {
                notes.Add(L("Spotify 歌曲无法录入视频，已改用此回忆的内置音乐。"));
                own = null;
            }
            else if (own is not null && !File.Exists(own)) own = null;
            var track = source.Track;
            string? trackPath = track is null ? null : Path.Combine(AppContext.BaseDirectory, "Assets", "music", track.File);
            if (trackPath is not null && !File.Exists(trackPath)) { track = null; trackPath = null; }
            string? music = own ?? trackPath;
            if (music is null) notes.Add(L("无配乐（音乐文件已不存在），导出的视频将无声音。"));
            if (missing > 0) notes.Add(L($"未找到 {missing:N0} 张照片或视频的文件，这些项目将不包含在视频中。"));
            string musicLine = own is not null ? L($"我的音乐 · {Path.GetFileNameWithoutExtension(own)}（短于视频时将循环播放）")
                : track is not null ? $"{MusicLibrary.MoodName(source.Mood)} · {track.Title}" : L("无配乐");

            // 和放映同一个顺序（从早到晚；时间线快照默认是新的在前）、同一个时间表：照片占 1 个位置，片段按一个位置几秒占 1 或 2 个，
            // 不够 1 个位置的片段不放（docs/design/memory-clips.md）
            var fitTrack = own is null ? track : null;
            var fitOptions = MusicFitter.For(source.Kind);
            double slotSec = MusicFitter.SlotSec(fitTrack, fitOptions);
            var all = new SlideshowPlaylist(photos, videos: true);
            // 视频看过的结果：能用的时长排时间表、开始时间避开误拍和太暗的几秒（和放映一样）
            var quality = Vm.LoadClipQuality();
            double UsableSec(Core.Timeline.TimelinePhoto p) => quality.UsableSec(p.Id, p.DurationMs / 1000.0, p.Trim);
            var order = new List<int>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                var p = photos.Photos[all.At(i)];
                if (!p.IsVideo || Core.Memories.MemoryClips.SlotsFor(UsableSec(p), slotSec) > 0) order.Add(all.At(i));
            }
            var slots = order.Select(i => photos.Photos[i] is { IsVideo: true } v ? Core.Memories.MemoryClips.SlotsFor(UsableSec(v), slotSec) : 1).ToList();
            var clips = order.Select(i => photos.Photos[i] is { IsVideo: true } v
                ? new MemoryClipSource(photos.GetFullPath(i), v.DurationMs / 1000.0, (duration, clipSec) => quality.StartSec(v.Id, duration, clipSec, v.Trim), ClipRecipe(v))
                : null).ToList();
            var timeline = MusicFitter.Fit(fitTrack, slots, fitOptions);
            // 年度回顾的章节字幕：按放进视频的每一张的拍摄时间对字幕表（和放映一样）
            IReadOnlyList<string?>? captions = source.Year is { Captions.Count: > 0 } year
                ? Core.Memories.YearReview.CaptionsFor([.. order.Take(timeline.PhotoCount).Select(i => photos.Photos[i].TakenAt)], year.Captions)
                : null;
            int cover = source.CoverId is { } c && order.FindIndex(i => photos.Photos[i].Id == c) is var ci and >= 0 && ci < timeline.PhotoCount && clips[ci] is null
                ? ci : Math.Max(0, clips.FindIndex(x => x is null));
            var request = new MemoryVideoRequest(source.Title, source.Detail, timeline, cover, (i, w, h, ct) => LoadVideoPhotoAsync(photos, order[i], w, h, ct),
                music, LoopMusic: own is not null, Credit: own is null && track is not null ? CreditLine(track) : null)
            {
                Clips = clips.Any(x => x is not null) ? clips : null,
                // 脸的中点（铺满时往那边挪）；编辑过的照片可能裁过，框对不上，居中
                Focus = i => photos.Photos[order[i]] is { IsVideo: false, IsEdited: false } p ? Vm.GetFaceFocus(p.Id) : null,
                Captions = captions,
                EndCard = source.Year is { } y && timeline.EndCardSec is not null ? Core.Memories.YearReview.EndCard(y) : null,
            };

            await ShowMemoryVideoDialogAsync(source.Title, request, musicLine, notes);
        }
        catch (Exception ex)
        {
            App.LogCrash("回忆导出视频", ex);
            ShowVideoBar(InfoBarSeverity.Error, L("导出视频失败"), ex.Message);
        }
        finally
        {
            if (fromSlideshow && Slideshow.IsOpen) Slideshow.RestoreFocus();
        }
    }

    /// <summary>
    /// 对话框：先选画面（横屏 / 竖屏）和清晰度 →「导出…」选位置 → 同一个对话框里看进度（「在后台继续」关掉，提示条里接着显示）→ 导完「打开」「在文件夹中显示」。
    /// </summary>
    private async Task ShowMemoryVideoDialogAsync(string name, MemoryVideoRequest request, string musicLine, IReadOnlyList<string> notes)
    {
        var secondary = (Brush)Application.Current.Resources["AppTextSecondaryBrush"];
        double total = new ShowFrames(request.Timeline).TotalSec;
        string Size(int h) => L($"约 {Math.Max(1, Math.Round(MemoryVideoExporter.EstimateBytes(total, h) / 1e6)):N0} MB");
        var r1080 = new RadioButton { Content = L($"1080p（{Size(1080)}）"), GroupName = "memory-video-quality" };
        var r720 = new RadioButton { Content = L($"720p（{Size(720)}，适合通过聊天软件发送）"), GroupName = "memory-video-quality" };
        (AppSettings.MemoryVideoHeight == 720 ? r720 : r1080).IsChecked = true;
        var rLandscape = new RadioButton { Content = L("横屏 16:9（适合在电脑、电视上观看）"), GroupName = "memory-video-shape" };
        var rPortrait = new RadioButton { Content = L("竖屏 9:16（适合在手机上竖屏全屏观看）"), GroupName = "memory-video-shape" };
        (AppSettings.MemoryVideoPortrait ? rPortrait : rLandscape).IsChecked = true;

        var options = new StackPanel { Spacing = 6 };
        options.Children.Add(new TextBlock { Text = name, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        options.Children.Add(new TextBlock { Text = L($"{request.Timeline.PhotoCount:N0} 张 · {FormatDuration(total)}"), Foreground = secondary });
        options.Children.Add(new TextBlock { Text = L($"配乐：{musicLine}"), Foreground = secondary, TextWrapping = TextWrapping.Wrap });
        foreach (var note in notes)
            options.Children.Add(new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"] });
        options.Children.Add(new TextBlock { Text = L("画面"), Margin = new Thickness(0, 10, 0, 0) });
        options.Children.Add(rLandscape);
        options.Children.Add(rPortrait);
        options.Children.Add(new TextBlock { Text = L("清晰度"), Margin = new Thickness(0, 10, 0, 0) });
        options.Children.Add(r1080);
        options.Children.Add(r720);

        var bar = new ProgressBar { Maximum = 1, Margin = new Thickness(0, 8, 0, 0) };
        var status = new TextBlock { Foreground = secondary, TextWrapping = TextWrapping.Wrap };
        var share = new HyperlinkButton { Content = L("分享…"), Padding = new Thickness(0), Visibility = Visibility.Collapsed };
        var progressPanel = new StackPanel { Spacing = 8 };
        progressPanel.Children.Add(new TextBlock { Text = name, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        progressPanel.Children.Add(bar);
        progressPanel.Children.Add(status);
        progressPanel.Children.Add(share);

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = CurrentTheme(Content.XamlRoot),
            Title = L("导出视频"),
            Content = options,
            PrimaryButtonText = L("导出…"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
        };

        MemoryVideoJob? job = null;
        void Update()
        {
            if (job is null) return;
            if (!job.Done)
            {
                bar.Value = job.Progress;
                var left = job.Remaining();
                status.Text = L($"{job.Progress:P0}{(left.Length > 0 ? " · " + left : "")}\n可选择「在后台继续」并继续使用应用；导出完成后将在窗口顶部显示通知。");
                return;
            }
            job.Changed -= Update;
            if (job.Error is not null)
            {
                dialog.Title = L("导出失败");
                status.Text = job.Error.Message;
                bar.Visibility = Visibility.Collapsed;
                dialog.PrimaryButtonText = dialog.SecondaryButtonText = "";
                dialog.CloseButtonText = L("关闭");
                return;
            }
            dialog.Title = L("导出完成");
            bar.Value = 1;
            status.Text = VideoDoneText(job);
            var path = job.Path;
            share.Click += (_, _) => ShareVideoFile(path, name);
            share.Visibility = Visibility.Visible;
            dialog.PrimaryButtonText = L("打开");
            dialog.SecondaryButtonText = L("在文件夹中显示");
            dialog.CloseButtonText = L("关闭");
            dialog.DefaultButton = ContentDialogButton.Primary;
        }

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (job is { Done: true, Error: null } done) { OpenVideoFile(done.Path); return; }
            if (job is not null) return;
            args.Cancel = true;
            var deferral = args.GetDeferral();
            try
            {
                int height = r720.IsChecked == true ? 720 : 1080;   // 画面短边
                bool portrait = rPortrait.IsChecked == true;
                var path = await PickVideoPathAsync(name);
                if (path is null) return;
                AppSettings.MemoryVideoHeight = height;
                AppSettings.MemoryVideoPortrait = portrait;
                if (Path.GetDirectoryName(path) is { Length: > 0 } folder) AppSettings.MemoryVideoFolder = folder;

                int longSide = height * 16 / 9;
                job = StartMemoryVideo(name, path, request with { Width = portrait ? height : longSide, Height = portrait ? longSide : height });
                job.Changed += Update;
                dialog.Content = progressPanel;
                dialog.PrimaryButtonText = "";
                dialog.SecondaryButtonText = L("取消导出");
                dialog.CloseButtonText = L("在后台继续");
                dialog.DefaultButton = ContentDialogButton.Close;
                Update();
            }
            catch (Exception ex)
            {
                App.LogCrash("回忆导出视频：选位置", ex);
                status.Text = ex.Message;
            }
            finally { deferral.Complete(); }
        };
        dialog.SecondaryButtonClick += (_, _) =>
        {
            if (job is { Done: true, Error: null } done) RevealVideoFile(done.Path);
            else if (job is { Done: false } j) j.Cts.Cancel();
        };

        await dialog.ShowAsync();
        if (job is not null)
        {
            job.Changed -= Update;
            if (!job.Done && !job.Cts.IsCancellationRequested)
            {
                // 在后台继续：提示条里显示进度，导完在那儿提示
                job.Background = true;
                ShowVideoProgress(job);
            }
        }
    }

    /// <summary>开始导出（后台线程）。进度、导完、出错都转回界面线程。</summary>
    private MemoryVideoJob StartMemoryVideo(string name, string path, MemoryVideoRequest request)
    {
        var job = new MemoryVideoJob(name, path);
        _videoJob = job;
        bool queued = false;
        var progress = new InlineProgress(p =>
        {
            job.Progress = p;
            if (queued) return;   // 界面还没处理上一次就不再排
            queued = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                queued = false;
                if (job.Done) return;
                job.Raise();
                if (job.Background) ShowVideoProgress(job);
            });
        });
        string temp = Platform.TempExports.NewFolder("video");
        job.Running = Task.Run(async () =>
        {
            try { job.Result = await MemoryVideoExporter.ExportAsync(request, path, temp, progress, job.Cts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.LogCrash("回忆导出视频", ex);
                job.Error = ex;
            }
            finally
            {
                try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
            }
            DispatcherQueue.TryEnqueue(() => FinishMemoryVideo(job));
        });
        return job;
    }

    private void FinishMemoryVideo(MemoryVideoJob job)
    {
        job.Done = true;
        job.Raise();
        if (!IsWindowInFront()) NotifyVideoDone(job);
        if (!job.Background) return;
        if (job.Error is not null) ShowVideoBar(InfoBarSeverity.Error, L("导出视频失败"), job.Error.Message);
        else if (job.Result is null) ShowVideoBar(InfoBarSeverity.Informational, L("已取消导出视频"), L($"「{job.Name}」未导出，也未留下任何文件。"), autoHide: true);
        else
        {
            var open = new Button { Content = L("打开") };
            open.Click += (_, _) => { VideoBar.IsOpen = false; OpenVideoFile(job.Path); };
            var reveal = new HyperlinkButton { Content = L("在文件夹中显示"), Padding = new Thickness(0) };
            reveal.Click += (_, _) => { VideoBar.IsOpen = false; RevealVideoFile(job.Path); };
            var share = new HyperlinkButton { Content = L("分享…"), Padding = new Thickness(0) };
            share.Click += (_, _) => ShareVideoFile(job.Path, job.Name);
            var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, Margin = new Thickness(0, 0, 0, 12) };
            links.Children.Add(reveal);
            links.Children.Add(share);
            ShowVideoBar(InfoBarSeverity.Success, L("视频导出完成"), VideoDoneText(job), open, links);
        }
    }

    /// <summary>导完（或出错）时窗口不在最前面：弹系统通知（第 14 节）。取消的不弹。</summary>
    private static void NotifyVideoDone(MemoryVideoJob job)
    {
        if (job.Error is not null) Platform.AppNotifications.ShowFailed(L("导出视频失败"), L($"「{job.Name}」：{job.Error.Message}"));
        else if (job.Result is { } r)
        {
            long size = 0;
            try { size = new FileInfo(r.Path).Length; } catch (Exception) { }
            Platform.AppNotifications.ShowVideoDone(L("视频导出完成"), L($"「{job.Name}」· {size / 1e6:F0} MB"), r.Path);
        }
    }

    /// <summary>应用窗口在最前面（用户正看着）。</summary>
    private bool IsWindowInFront() => GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(this);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>点了系统通知的按钮：打开视频 / 在文件夹中显示（文件不在了就提示）。点通知本身只把窗口提到前面（App 里做了）。</summary>
    internal void HandleNotification(IDictionary<string, string> args)
    {
        if (!args.TryGetValue(Platform.AppNotifications.ActionKey, out var action) || action == Platform.AppNotifications.Show) return;
        if (!args.TryGetValue(Platform.AppNotifications.PathKey, out var path) || string.IsNullOrEmpty(path)) return;
        if (!File.Exists(path))
        {
            ShowVideoBar(InfoBarSeverity.Warning, L("视频不存在"), L($"{path} 已被移动或删除。"), autoHide: true);
            return;
        }
        if (action == Platform.AppNotifications.Open) OpenVideoFile(path);
        else if (action == Platform.AppNotifications.Reveal) RevealVideoFile(path);
    }

    /// <summary>「在后台继续」以后：浮动的提示条里显示进度和「取消」。</summary>
    private void ShowVideoProgress(MemoryVideoJob job)
    {
        if (job.Done) return;
        var left = job.Remaining();
        var message = $"{job.Progress:P0}{(left.Length > 0 ? " · " + left : "")}";
        if (VideoBar.IsOpen && VideoBar.Tag == job && VideoBar.Content is ProgressBar bar)
        {
            bar.Value = job.Progress;
            VideoBar.Message = message;
            return;
        }
        var cancel = new Button { Content = L("取消") };
        cancel.Click += (_, _) => { job.Cts.Cancel(); VideoBar.Message = L("正在取消…"); };
        ShowVideoBar(InfoBarSeverity.Informational, L($"正在导出视频「{job.Name}」"), message, cancel,
            new ProgressBar { Maximum = 1, Value = job.Progress, Margin = new Thickness(0, 0, 0, 12) }, closable: false);
        VideoBar.Tag = job;
    }

    private void ShowVideoBar(InfoBarSeverity severity, string title, string message, Microsoft.UI.Xaml.Controls.Primitives.ButtonBase? action = null,
        object? content = null, bool closable = true, bool autoHide = false)
    {
        VideoBar.Tag = null;
        VideoBar.Severity = severity;
        VideoBar.Title = title;
        VideoBar.Message = message;
        VideoBar.ActionButton = action;
        VideoBar.Content = content;
        VideoBar.IsClosable = closable;
        VideoBar.IsOpen = true;
        if (!autoHide) return;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(6);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => { if (VideoBar.Title == title && VideoBar.Message == message) VideoBar.IsOpen = false; };
        timer.Start();
    }

    private static string VideoDoneText(MemoryVideoJob job)
    {
        var r = job.Result!;
        long size = 0;
        try { size = new FileInfo(r.Path).Length; } catch (Exception) { }
        var parts = new List<string> { L($"已导出「{job.Name}」（{size / 1e6:F0} MB，耗时 {FormatDuration(r.Elapsed.TotalSeconds)}）\n{r.Path}") };
        if (r.FailedPhotos > 0) parts.Add(L($"有 {r.FailedPhotos:N0} 张无法读取，已用前一张代替。"));
        if (r.AudioFailed) parts.Add(L("无法读取乐曲，视频将无声音。"));
        return string.Join("\n", parts);
    }

    /// <summary>「另存为」：默认上次的文件夹（第一次是「视频」），文件名是回忆的标题。</summary>
    private async Task<string?> PickVideoPathAsync(string name)
    {
        var picker = new FileSavePicker(AppWindow.Id)
        {
            SuggestedFileName = SafeFileName(name),
            DefaultFileExtension = ".mp4",
            SuggestedFolder = AppSettings.MemoryVideoFolder,
        };
        picker.FileTypeChoices.Add(L("MP4 视频"), new List<string> { ".mp4" });
        var result = await picker.PickSaveFileAsync();
        return string.IsNullOrEmpty(result?.Path) ? null : result.Path;
    }

    /// <summary>编辑过的视频的配方（回忆里的片段套上，docs/design/video-edit.md 第 8 节）；没编辑过、读不了是 null。</summary>
    private EditRecipe? ClipRecipe(Core.Timeline.TimelinePhoto video)
    {
        if (!video.IsEdited) return null;
        try { return Vm.GetEdit(video.Id); }
        catch (Exception ex) when (ex is NotSupportedException or FormatException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>和放映一样解码（编辑过的按配方渲染）。读不出来返回 null（导出器用前一张顶上）。</summary>
    private async Task<SoftwareBitmap?> LoadVideoPhotoAsync(TimelineIndex photos, int index, double maxW, double maxH, CancellationToken ct)
    {
        var photo = photos.Photos[index];
        var path = photos.GetFullPath(index);
        try
        {
            EditRecipe? recipe = null;
            if (photo.IsEdited)
            {
                try { recipe = Vm.GetEdit(photo.Id); }
                catch (Exception ex) when (ex is NotSupportedException or FormatException) { }
            }
            if (recipe is null) return (await WicDecoding.DecodeToFitAsync(path, maxW, maxH, VideoMaxPixels, ct)).Bitmap;
            var live = recipe.UsesLiveVideo ? Vm.FindLiveVideo(photo.Id) : null;
            return (await EditRenderer.RenderToFitAsync(path, live, recipe, maxW, maxH, VideoMaxPixels, ct)).Bitmap;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.LogCrash($"导出视频时读不出 {path}", ex);
            return null;
        }
    }

    /// <summary>导出时关窗口：先问；取消并等它删掉临时文件（最多 10 秒）。</summary>
    private async Task<bool> ConfirmCloseDuringVideoAsync()
    {
        if (_videoJob is not { Done: false } job) return true;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = CurrentTheme(Content.XamlRoot),
            Title = L("正在导出视频"),
            Content = L($"「{job.Name}」尚未导出完成。现在退出将取消导出，不会留下不完整的文件。"),
            PrimaryButtonText = L("取消并退出"),
            CloseButtonText = L("继续导出"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        job.Cts.Cancel();
        if (job.Running is { } t) await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(10)));
        return true;
    }

    private async Task MessageAsync(string title, string message)
    {
        await new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = CurrentTheme(Content.XamlRoot),
            Title = title,
            Content = message,
            CloseButtonText = L("确定"),
        }.ShowAsync();
    }

    /// <summary>署名：「音乐：Carefree · Kevin MacLeod (incompetech.com) · CC BY 4.0」。</summary>
    private static string CreditLine(MusicTrack track)
    {
        string host = Uri.TryCreate(track.Source, UriKind.Absolute, out var u) ? u.Host.Replace("www.", "") : "";
        return L($"音乐：{track.Title} · {track.Artist}{(host.Length > 0 ? $" ({host})" : "")} · {track.License}");
    }

    /// <summary>「1 分 24 秒」「45 秒」。</summary>
    private static string FormatDuration(double seconds)
    {
        int s = (int)Math.Round(seconds);
        return s >= 60 ? L($"{s / 60} 分 {s % 60} 秒") : L($"{s} 秒");
    }

    private static string SafeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(ch => bad.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
        return s.Length == 0 ? L("回忆") : s;
    }

    private static void OpenVideoFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { App.LogCrash("打开导出的视频", ex); }
    }

    /// <summary>Windows 的分享窗口，分享导出的视频文件本身（第 14 节）。</summary>
    private void ShareVideoFile(string path, string name)
    {
        try { Platform.ShareSheet.Share(WinRT.Interop.WindowNative.GetWindowHandle(this), [path], name); }
        catch (Exception ex)
        {
            App.LogCrash("分享导出的视频", ex);
            ShowVideoBar(InfoBarSeverity.Error, L("无法分享"), ex.Message, autoHide: true);
        }
    }

    private static void RevealVideoFile(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose(); }
        catch (Exception) { }
    }

    /// <summary>马上回调的进度（Progress&lt;T&gt; 会排到别的线程，频繁时堆积）。</summary>
    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
