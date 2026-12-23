using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Timeline;
using SmartPhoto.ViewModels;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace SmartPhoto.Controls.Slideshow;

/// <summary>
/// 要放的一个回忆：照片（精选的，按时间）、标题卡上的字、封面、配乐。
/// <paramref name="Tracks"/> 是全部曲子（换情绪时从里面挑）。<paramref name="Clips"/>：视频看过的结果（片段避开误拍和太暗的几秒）。
/// <paramref name="Kind"/>：哪类回忆（年度回顾放得长、挑够长的曲子）；<paramref name="Year"/>：年度回顾的章节字幕和结尾卡（别的为 null）。
/// </summary>
public sealed record MemoryShow(
    string Id,
    string Title,
    string? Detail,
    TimelineIndex Photos,
    long? CoverId,
    MusicTrack? Track,
    MusicMood Mood,
    IReadOnlyList<MusicTrack> Tracks,
    ClipQualityMap? Clips = null,
    MemoryKind Kind = MemoryKind.Event,
    YearDetails? Year = null);

/// <summary>
/// 放映的「回忆」模式（docs/design/memories.md 第 2、5 节）：标题卡 → 照片按 <see cref="MusicFitter"/> 的时间表换（落在拍子上）
/// → 音乐在乐句末尾淡出 → 最后一张停 1 秒 → 结束。
/// 时间以音乐的播放位置为准（不是自己数秒）：每次只排到下一个时间点，到了再看音乐放到哪儿，不会越走越偏。
/// 没有配乐（曲子文件不在）时用秒表代替。
/// </summary>
public sealed partial class SlideshowView
{
    private static readonly TimeSpan s_memoryFade = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan s_titleFade = TimeSpan.FromMilliseconds(500);

    private MemoryShow? _memory;
    private MusicTrack? _memoryTrack;
    private MusicMood _memoryMood;
    // 用户在回忆里换成了自己的音乐（文件路径或 Spotify 链接）；null = 用自带的曲子。自己的音乐不知道拍子：每张固定 3 秒，按秒表走
    private string? _memoryOwnMusic;
    private ShowTimeline _showTimeline = new(0, [], 0, 0);
    private int _memorySlot;                 // 正在显示第几张（-1 = 标题卡）
    private bool _memoryFadingOut, _memoryEnding;
    private DispatcherQueueTimer? _memoryTimer;
    private CancellationTokenSource? _memoryFadeCts;
    private readonly Stopwatch _clock = new();   // 没有音乐时的时钟
    private double _clockOffset;
    // 跳到某一张时音乐的位置要过一会儿才更新（MediaPlayer 的 seek 是异步的）：这段时间按跳的目标算，
    // 否则连按「下一张」时每次都从旧的位置往后跳一张（2026-12-02 实测按 25 下只到第 19 张）
    private double? _seekTo;
    private readonly Stopwatch _seekWatch = new();

    /// <summary>放映里换了情绪（回忆 id、新情绪）：记下来，下次按它挑曲子。</summary>
    public event EventHandler<(string MemoryId, MusicMood Mood)>? MemoryMoodChanged;

    /// <summary>放映里「不要这张」（回忆 id、照片 id）。</summary>
    public event EventHandler<(string MemoryId, long PhotoId)>? MemoryPhotoRemoved;

    /// <summary>控制条「导出视频」：放映先暂停，交给窗口打开导出对话框（docs/design/memory-export.md）。</summary>
    public event EventHandler<MemoryExportState>? MemoryExportRequested;

    private bool IsMemory => _memory is not null;

    /// <summary>
    /// 现在放的这段回忆：照片（「不要这张」去掉的不在里面）、自带的曲子、换成的自己的音乐（文件路径或 Spotify 链接，null = 自带曲子）。
    /// </summary>
    public sealed record MemoryExportState(MemoryShow Show, TimelineIndex Photos, MusicTrack? Track, MusicMood Mood, string? OwnMusic);

    private void ExportVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_memory is not { } show || _list is not { Count: > 0 }) return;
        if (!_paused) TogglePause();
        MemoryExportRequested?.Invoke(this, new MemoryExportState(show, _source, _memoryTrack, _memoryMood, _memoryOwnMusic));
    }

    /// <summary>放一个回忆。</summary>
    public void OpenMemory(MemoryShow show, double screenWidth, double screenHeight)
    {
        _memory = show;
        _memoryTrack = show.Track;
        _memoryMood = show.Mood;
        _memoryOwnMusic = null;
        _source = show.Photos;
        _boxW = Math.Max(640, screenWidth) * KenBurns.Zoom;
        _boxH = Math.Max(480, screenHeight) * KenBurns.Zoom;
        _paused = false;
        _slideCount = 0;
        _lastTransition = null;
        _cts = new CancellationTokenSource();
        SyncControls();
        SetMemoryControls(true);
        _list = new SlideshowPlaylist(_source, videos: true);
        DiscardPrepared();

        LayerA.Source = LayerB.Source = null;
        _visA.Opacity = _visB.Opacity = 0;
        MessageText.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        Focus(FocusState.Programmatic);
        Started?.Invoke(this, EventArgs.Empty);

        if (_list.Count == 0)
        {
            MessageText.Text = L("此回忆中的照片已不在图库中。按 Esc 退出。");
            MessageText.Visibility = Visibility.Visible;
            ShowControls(stay: true);
            return;
        }
        StartMemoryShow();
        ShowControls();
        _ = CheckSpotifyAsync();
    }

    /// <summary>从标题卡开始放（开始时、换了情绪以后）。</summary>
    private void StartMemoryShow()
    {
        if (_memory is not { } show || _list is null) return;
        _memoryTimer?.Stop();
        _showTimeline = FitMemory();
        if (_list.Count == 0) return;
        _memorySlot = -1;
        _memoryFadingOut = _memoryEnding = false;
        _generation++;
        DiscardPrepared();
        UpdateMoodText();
        CounterText.Text = "";
        HideYearOverlays();

        // 标题卡：封面（不在了就用第一张）压暗，写上标题
        TitleMain.Text = show.Title;
        TitleDetail.Text = show.Detail ?? "";
        TitleDetail.Visibility = string.IsNullOrEmpty(show.Detail) ? Visibility.Collapsed : Visibility.Visible;
        TitleOverlay.Visibility = Visibility.Visible;
        FadeElement(TitleOverlay, 1, s_titleFade, from: 0);
        int cover = show.CoverId is { } c && _source.IndexOf(c) is var ci and >= 0 ? ci : FirstPhotoIndex();
        _ = ShowTitleImageAsync(cover);
        _list.MoveTo(0);
        PrepareMemoryItem(0);

        StartMemoryMusic();
        MemoryTick();
    }

    /// <summary>放映单里第一张照片（不是片段）在快照里的下标；没有照片时 -1。</summary>
    private int FirstPhotoIndex()
    {
        for (int i = 0; _list is { } l && i < l.Count; i++)
            if (!_source.Photos[l.At(i)].IsVideo) return l.At(i);
        return -1;
    }

    private async Task ShowTitleImageAsync(int index)
    {
        int gen = ++_generation;
        var image = await DecodeAsync(index);
        if (image is null || gen != _generation || !IsOpen || _memorySlot >= 0) { image?.Dispose(); return; }
        PutOnBackLayer(image, _showTimeline.TitleSec);
    }

    /// <summary>
    /// 看音乐放到哪儿了：该换哪一张就换，该淡出就淡出，到头了就停 1 秒结束；然后排到下一个时间点。
    /// </summary>
    private void MemoryTick()
    {
        if (!IsMemory || !IsOpen || _paused || _list is null) return;
        double sec = MemoryPosition;
        int slot = _showTimeline.SlotAt(sec);
        if (slot >= 0 && slot != _memorySlot)
        {
            bool first = _memorySlot < 0;
            _memorySlot = slot;
            _list.MoveTo(slot);
            if (first) FadeElement(TitleOverlay, 0, s_titleFade, collapse: true);
            _ = ShowCurrentAsync();
            ShowCaption(slot);
        }
        UpdateEndCard(sec);
        if (sec >= _showTimeline.FadeStartSec - 1e-3 && !_memoryFadingOut && _showTimeline.PhotoCount > 0)
        {
            _memoryFadingOut = true;
            FadeMemoryMusic(0, TimeSpan.FromSeconds(Math.Max(0.2, _showTimeline.EndSec - sec)));
        }
        if (sec >= _showTimeline.EndSec - 1e-3)
        {
            EndMemoryShow();
            return;
        }
        double next = _showTimeline.NextEventAfter(sec) ?? _showTimeline.EndSec;
        _memoryTimer ??= CreateMemoryTimer();
        _memoryTimer.Stop();
        _memoryTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.01, next - sec));
        _memoryTimer.Start();
    }

    /// <summary>最后一张停 1 秒、慢慢变黑，然后结束（回到回忆页）。</summary>
    private void EndMemoryShow()
    {
        if (_memoryEnding) return;
        _memoryEnding = true;
        _memoryTimer?.Stop();
        PauseKenBurns(true);
        var front = _front == LayerA ? _visA : _visB;
        front.StartAnimation("Opacity", FromCurrent(front.Compositor, 0f, TimeSpan.FromSeconds(1)));
        if (_endCardShown) FadeElement(EndCardOverlay, 0, TimeSpan.FromSeconds(1));
        FadeOutClipAtEnd(TimeSpan.FromSeconds(1));
        int gen = _generation;
        _ = Task.Delay(TimeSpan.FromSeconds(1.2)).ContinueWith(_ =>
            DispatcherQueue.TryEnqueue(() => { if (gen == _generation && _memoryEnding && IsMemory) Close(); }),
            TaskScheduler.Default);
    }

    private DispatcherQueueTimer CreateMemoryTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.IsRepeating = false;
        // 回调里抛出的异常会让进程直接退出（0xC000027B），兜住
        t.Tick += (_, _) =>
        {
            try { MemoryTick(); }
            catch (Exception ex) { App.LogCrash("回忆放映换片", ex); }
        };
        return t;
    }

    /// <summary>这一张放多久（推拉动画的长度）。</summary>
    private double MemorySlideSeconds =>
        _memorySlot >= 0 && _memorySlot < _showTimeline.PhotoCount ? _showTimeline.DurationOf(_memorySlot) : 3;

    // ---------------- 时钟和音乐 ----------------

    /// <summary>自带的曲子：时钟就是它的播放位置。</summary>
    private bool MusicIsClock => _memoryOwnMusic is null && _music is not null;

    /// <summary>放到第几秒：自带的曲子看曲子放到哪儿，别的看秒表。</summary>
    private double MemoryPosition
    {
        get
        {
            if (!MusicIsClock || _music is not { } m) return _clockOffset + _clock.Elapsed.TotalSeconds;
            double actual = m.PlaybackSession.Position.TotalSeconds;
            if (_seekTo is not { } target) return actual;
            double expected = target + _seekWatch.Elapsed.TotalSeconds;
            // 刚打开的曲子要等它加载完才跳得过去，多等一会儿
            if (Math.Abs(actual - expected) < 0.25 || _seekWatch.Elapsed > TimeSpan.FromSeconds(5)) { _seekTo = null; return actual; }
            return expected;
        }
    }

    private void SeekMemory(double sec)
    {
        if (MusicIsClock && _music is { } m)
        {
            m.PlaybackSession.Position = TimeSpan.FromSeconds(sec);
            _seekTo = sec;
            if (_paused) _seekWatch.Reset(); else _seekWatch.Restart();
        }
        _clockOffset = sec;
        if (_clock.IsRunning) _clock.Restart(); else _clock.Reset();
    }

    /// <summary>开始放这个回忆的音乐，从第 <paramref name="startAt"/> 秒开始（换情绪、换音乐时接着放）。</summary>
    private void StartMemoryMusic(double startAt = 0)
    {
        StopMusic();
        _memoryFadeCts?.Cancel();
        _seekTo = null;
        _clockOffset = startAt;
        _clock.Restart();

        if (_memoryOwnMusic is { } own)
        {
            if (SpotifyLink.IsSpotify(own))
            {
                _spotify = new Platform.SpotifyMusic();
                _ = StartSpotifyAsync(_spotify, own);
                return;
            }
            if (System.IO.File.Exists(own) && OpenPlayer(own, loop: true)) return;
            _memoryOwnMusic = null;   // 文件不在了：回到自带的曲子
            _showTimeline = FitMemory();
        }
        if (_memoryTrack is not { } track) { UpdateMoodText(); return; }
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "music", track.File);
        if (!System.IO.File.Exists(path) || !OpenPlayer(path, loop: false))
        {
            _memoryTrack = null;
            _showTimeline = FitMemory();
            UpdateMoodText();
            return;
        }
        if (startAt > 0 && _music is { } m)
        {
            // 曲子打开以后才能跳：打开时补上这段时间
            _seekTo = startAt;
            _seekWatch.Restart();
            var opened = Stopwatch.StartNew();
            m.MediaOpened += (player, _) =>
            {
                try { player.PlaybackSession.Position = TimeSpan.FromSeconds(startAt + opened.Elapsed.TotalSeconds); }
                catch (Exception) { }
            };
        }
    }

    private bool OpenPlayer(string path, bool loop)
    {
        try
        {
            _music = new MediaPlayer { IsLoopingEnabled = loop, Volume = 1 };
            // 不接系统的媒体控制：不然每次开始放，Windows 都在屏幕顶上弹出媒体和音量的小窗
            _music.CommandManager.IsEnabled = false;
            _music.Source = MediaSource.CreateFromUri(new Uri(path));
            _music.Play();
            return true;
        }
        catch (Exception ex)
        {
            App.LogCrash("回忆的配乐", ex);
            _music = null;
            return false;
        }
    }

    /// <summary>音乐音量慢慢变到 <paramref name="to"/>（往回跳、换情绪时取消上一次）。</summary>
    private void FadeMemoryMusic(double to, TimeSpan duration)
    {
        _memoryFadeCts?.Cancel();
        if (_music is not { } m) return;
        var cts = new CancellationTokenSource();
        _memoryFadeCts = cts;
        _ = FadeAsync();

        async Task FadeAsync()
        {
            const int steps = 30;
            double from = m.Volume;
            for (int i = 1; i <= steps; i++)
            {
                try { await Task.Delay(duration / steps, cts.Token); } catch (OperationCanceledException) { return; }
                try { m.Volume = from + (to - from) * i / steps; } catch (Exception) { return; }
            }
        }
    }

    // ---------------- 控制 ----------------

    private void PauseMemory(bool pause)
    {
        if (pause)
        {
            _memoryTimer?.Stop();
            _music?.Pause();
            if (_spotify is { } sp) _ = sp.PauseAsync();
            _clock.Stop();
            _seekWatch.Stop();
            PauseClip(true);
        }
        else
        {
            PauseClip(false);
            _music?.Play();
            if (_spotify is { } sp) _ = sp.ResumeAsync();
            _clock.Start();
            if (_seekTo is not null) _seekWatch.Start();
            MemoryTick();
        }
    }

    /// <summary>上一张 / 下一张：音乐跟着跳到那一张开始的地方。</summary>
    private void GoMemory(int delta)
    {
        if (_showTimeline.PhotoCount == 0 || _memoryEnding) return;
        int target = Math.Clamp(_memorySlot + delta, 0, _showTimeline.PhotoCount - 1);
        if (target == _memorySlot) return;
        if (_memoryFadingOut && _showTimeline.SlideStarts[target] < _showTimeline.FadeStartSec)
        {
            _memoryFadingOut = false;
            _memoryFadeCts?.Cancel();
            if (_music is { } m) m.Volume = 1;
        }
        SeekMemory(_showTimeline.SlideStarts[target] + 0.02);
        _memorySlot = -2;   // MemoryTick 看到不一样就换
        MemoryTick();
        if (_paused)
        {
            // 暂停时也换过去（MemoryTick 暂停时不动）
            _memorySlot = target;
            _list?.MoveTo(target);
            FadeElement(TitleOverlay, 0, s_titleFade, collapse: true);
            _ = ShowCurrentAsync();
            UpdateEndCard(_showTimeline.SlideStarts[target]);
            ShowCaption(target);
        }
    }

    private void MoodMenu_Opening(object sender, object e)
    {
        MoodMenu.Items.Clear();
        if (_memory is not { } show) return;
        foreach (var mood in Enum.GetValues<MusicMood>())
        {
            var track = MusicLibrary.ChooseFor(show.Kind, show.Tracks, mood, show.Id);
            var item = new RadioMenuFlyoutItem
            {
                Text = MusicLibrary.MoodName(mood),
                GroupName = "mood",
                IsChecked = mood == _memoryMood && _memoryOwnMusic is null,
                IsEnabled = track is not null,
            };
            ToolTipService.SetToolTip(item, track?.Title);
            item.Click += (_, _) => ChangeMood(mood);
            MoodMenu.Items.Add(item);
        }
        MoodMenu.Items.Add(new MenuFlyoutSeparator());
        // 自己的音乐（和普通放映用的同一个设置）
        if (AppSettings.SlideshowMusic is { Length: > 0 } mine && (SpotifyLink.IsSpotify(mine) || System.IO.File.Exists(mine)))
        {
            var item = new RadioMenuFlyoutItem { Text = L($"我的音乐：{MusicName(mine)}"), GroupName = "mood", IsChecked = _memoryOwnMusic == mine };
            item.Click += (_, _) => UseOwnMusic(mine);
            MoodMenu.Items.Add(item);
        }
        var pick = new MenuFlyoutItem { Text = L("选择音乐…"), Icon = new FontIcon { Glyph = "\uE8D6" } };
        pick.Click += async (_, _) => await PickMusicAsync();
        MoodMenu.Items.Add(pick);
        if (_spotifyInstalled)
        {
            var spotify = new MenuFlyoutItem { Text = L("使用 Spotify 歌单…"), Icon = new FontIcon { Glyph = "\uE93C" } };
            spotify.Click += async (_, _) => await PickSpotifyAsync();
            MoodMenu.Items.Add(spotify);
        }
        MoodMenu.Items.Add(new MenuFlyoutSeparator());
        var mute = new MenuFlyoutItem { Text = _music is { IsMuted: true } ? L("取消静音 (M)") : L("静音 (M)") };
        mute.Click += (_, _) => { ToggleMute(); UpdateMoodText(); };
        MoodMenu.Items.Add(mute);
    }

    /// <summary>换情绪：马上换成这个情绪的曲子，接着放现在这张；记下来，下次按它挑曲子。</summary>
    private void ChangeMood(MusicMood mood)
    {
        if (_memory is not { } show || (mood == _memoryMood && _memoryOwnMusic is null)) return;
        bool moodChanged = mood != _memoryMood;
        _memoryMood = mood;
        _memoryOwnMusic = null;
        _memoryTrack = MusicLibrary.ChooseFor(show.Kind, show.Tracks, mood, show.Id);
        if (moodChanged) MemoryMoodChanged?.Invoke(this, (show.Id, mood));
        SwitchMusic();
    }

    /// <summary>换成自己的音乐（只是这一次放映）：每张固定 3 秒，接着放现在这张。</summary>
    private void UseOwnMusic(string uri)
    {
        if (!IsMemory) return;
        _memoryOwnMusic = uri;
        SwitchMusic();
    }

    /// <summary>
    /// 换了音乐：按新音乐重新排时间表，从现在这张接着放（新曲子从这张在新时间表里开始的地方放起，换片仍然落在拍子上）。
    /// 还在标题卡时从头放。
    /// </summary>
    private void SwitchMusic()
    {
        if (_list is not { Count: > 0 }) return;
        if (_paused) { _paused = false; PlayIcon.Glyph = "\uE769"; ToolTipService.SetToolTip(PlayButton, L("暂停 (空格)")); PauseKenBurns(false); }
        if (_memorySlot < 0) { StartMemoryShow(); RestoreFocus(); return; }
        _memoryTimer?.Stop();
        DiscardPrepared();   // 每张的长短变了：提前打开的片段开始的地方要重算
        _showTimeline = FitMemory();
        if (_showTimeline.PhotoCount == 0) { Close(); return; }
        int slot = Math.Min(_memorySlot, _showTimeline.PhotoCount - 1);
        _memoryFadingOut = _memoryEnding = false;
        StartMemoryMusic(_showTimeline.SlideStarts[slot] + 0.02);
        if (slot != _memorySlot) _memorySlot = -2;   // 新时间表放不下这么多张：跳到最后一张
        else _list!.MoveTo(slot);
        UpdateMoodText();
        MemoryTick();
        RestoreFocus();
    }

    /// <summary>挑音乐以后（选了文件、粘贴了 Spotify 链接）：回忆里换成它，普通放映重新开始放。</summary>
    private void ApplyPickedMusic()
    {
        if (IsMemory && AppSettings.SlideshowMusic is { Length: > 0 } uri) { UseOwnMusic(uri); return; }
        StopMusic();
        StartMusic();
        UpdateMusicText();
    }

    private static string MusicName(string uri) =>
        SpotifyLink.IsSpotify(uri) ? SpotifyLink.Describe(uri) : System.IO.Path.GetFileNameWithoutExtension(uri);

    /// <summary>「不要这张」：从这次放映里拿掉（接着放下一张），以后这个回忆也不再用它。</summary>
    private void RemovePhoto_Click(object sender, RoutedEventArgs e)
    {
        RestoreFocus();
        if (_memory is not { } show || _list is not { Count: > 0 } list || _memorySlot < 0 || _memoryEnding) return;
        long id = _source.Photos[list.Current].Id;
        MemoryPhotoRemoved?.Invoke(this, (show.Id, id));
        _source = _source.Filter(p => p.Id != id);
        _list = new SlideshowPlaylist(_source, videos: true);
        DiscardPrepared();
        // 拍子的格子不变（每张开始的时间一样），只是少一张（片段少 1 或 2 个位置）；现在这个位置换成下一张
        _showTimeline = FitMemory();
        if (_list.Count == 0) { Close(); return; }
        int slot = Math.Min(_memorySlot, _list.Count - 1);
        if (MemoryPosition >= _showTimeline.EndSec) SeekMemory(_showTimeline.SlideStarts[slot] + 0.02);
        _memorySlot = -2;
        if (_paused)
        {
            _memorySlot = slot;
            _list.MoveTo(slot);
            _ = ShowCurrentAsync();
        }
        else MemoryTick();
        ShowNotice(L("此回忆今后不再使用此照片"));
    }

    private void UpdateMoodText()
    {
        bool muted = _music is { IsMuted: true };
        if (_memoryOwnMusic is { } own) { MoodText.Text = L($"我的音乐 · {MusicName(own)}{(muted ? L("（静音）") : "")}"); return; }
        MoodText.Text = _memoryTrack is { } t
            ? $"{MusicLibrary.MoodName(_memoryMood)} · {t.Title}{(_music is { IsMuted: true } ? L("（静音）") : "")}"
            : L("无配乐");
    }

    /// <summary>回忆模式用自己的控制（情绪、不要这张），普通放映的每张多久、转场、随机、音乐藏起来。</summary>
    private void SetMemoryControls(bool memory)
    {
        var normal = memory ? Visibility.Collapsed : Visibility.Visible;
        var mem = memory ? Visibility.Visible : Visibility.Collapsed;
        IntervalBox.Visibility = TransitionBox.Visibility = ShuffleToggle.Visibility = MusicButton.Visibility = normal;
        MoodButton.Visibility = RemovePhotoButton.Visibility = ExportVideoButton.Visibility = mem;
    }

    /// <summary>回忆结束、退出时清理。</summary>
    private void CloseMemory()
    {
        if (!IsMemory) return;
        _memory = null;
        _memoryOwnMusic = null;
        _memoryTimer?.Stop();
        _memoryFadeCts?.Cancel();
        _clock.Reset();
        _memoryEnding = false;
        TitleOverlay.Visibility = Visibility.Collapsed;
        HideYearOverlays();
        _captions = null;
        SetMemoryControls(false);
    }

    /// <summary>用合成层的透明度做淡入淡出（XAML 的 Opacity 保持 1）；<paramref name="collapse"/>：淡出完收起来。</summary>
    private static void FadeElement(UIElement e, float to, TimeSpan duration, bool collapse = false, float? from = null)
    {
        var v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(e);
        e.Opacity = 1;
        if (from is { } f) v.Opacity = f;
        if (!Motion.Enabled) duration = TimeSpan.FromMilliseconds(1);
        var c = v.Compositor;
        var batch = c.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        v.StartAnimation("Opacity", Motion.Scalar(c, v.Opacity, to, duration));
        batch.End();
        if (collapse) batch.Completed += (_, _) => { if (v.Opacity <= 0.01f) e.Visibility = Visibility.Collapsed; };
    }
}
