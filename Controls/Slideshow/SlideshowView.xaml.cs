using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Imaging;
using SmartPhoto.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using VirtualKey = Windows.System.VirtualKey;

namespace SmartPhoto.Controls.Slideshow;

/// <summary>
/// 幻灯片放映（docs/design/slideshow.md）：盖在主窗口上，全屏由主窗口切。
/// 两层图片交替：新的一张淡入、旧的淡出；推拉（Ken Burns）用合成层的 Scale / Translation 动画，暂停时一起停。
/// 当前这张显示时就准备下一张（按屏幕大小解码，编辑过的按配方渲染）。
/// </summary>
public sealed partial class SlideshowView : UserControl
{
    private static readonly TimeSpan s_fade = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan s_controlsVisible = TimeSpan.FromSeconds(3);
    private const long MaxPixels = 40_000_000;

    private readonly Visual _visA, _visB, _barVisual;
    private Image _front;
    private TimelineIndex _source = TimelineIndex.Empty;
    private SlideshowPlaylist? _list;
    private double _boxW, _boxH;
    private int _generation;
    private int _slideCount;   // 第几张（推拉方向用）
    private bool _paused, _syncing, _overControls;
    private DispatcherQueueTimer? _slideTimer, _hideTimer;
    private CancellationTokenSource? _cts;
    private (int Index, Task<Slide?> Task)? _prepared;
    private Slide? _slideA, _slideB;   // 两层各自正在用的图（位图要活到这一层换了新图为止）

    /// <summary>
    /// 一张解码好的图。SoftwareBitmapSource 显示时还要读 SoftwareBitmap 的内存，位图不能在 SetBitmapAsync 之后马上释放：
    /// 2026-11-29 实测，提前准备好、过了几秒才显示的那张会让进程以 0xC000027B 退出（crash.log 里没有东西）。
    /// 所以位图跟着这张图走，这一层换上新图（旧的早就淡出了）或者放映结束时才释放。
    /// </summary>
    private sealed partial record Slide(SoftwareBitmapSource Source, SoftwareBitmap Bitmap) : IDisposable
    {
        /// <summary>在界面线程调用。</summary>
        public void Dispose()
        {
            try { Source.Dispose(); }
            catch (System.Runtime.InteropServices.COMException ex) { App.LogCrash("释放放映的图", ex); }
            Bitmap.Dispose();
        }
    }
    private MediaPlayer? _music;
    private Platform.SpotifyMusic? _spotify;
    private bool _spotifyInstalled;

    /// <summary>把放映窗口拿回最前面（打开 Spotify 后它会跑到前面）。主窗口设置。</summary>
    public Action? BringToFront { get; set; }

    public SlideshowView()
    {
        InitializeComponent();
        _visA = Motion.VisualOf(LayerA);
        _visB = Motion.VisualOf(LayerB);
        _barVisual = ElementCompositionPreview(ControlBar);
        _front = LayerB;
        InitClipLayers();
        Visibility = Visibility.Collapsed;
        foreach (var (_, name) in SlideTransitions.All) TransitionBox.Items.Add(name);
        // 点了画面、控制条上的按钮之后，键盘还要归放映（空格、方向键、Esc）：焦点不在这里就拿回来
        AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => RestoreFocus()), handledEventsToo: true);
    }

    /// <summary>
    /// 把键盘焦点拿回放映（下拉框、菜单开着时不动）。切全屏、点画面、关掉下拉框之后焦点可能掉到别处，
    /// 空格和方向键就没反应了（2026-11-29 用户反馈）。主窗口切完全屏后也调一次。
    /// </summary>
    public void RestoreFocus()
    {
        if (!IsOpen || XamlRoot is null) return;
        if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count > 0) return;
        DispatcherQueue.TryEnqueue(() => { if (IsOpen) Focus(FocusState.Programmatic); });
    }

    private void Dropdown_Closed(object? sender, object e) => RestoreFocus();

    private static Visual ElementCompositionPreview(UIElement e) => Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(e);

    /// <summary>读配方（后台线程调用；没编辑过 null；新版本的配方抛异常 → 当没编辑）。</summary>
    public Func<long, EditRecipe?>? RecipeGetter { get; set; }

    /// <summary>实况照片的视频（配方选了视频帧当主照片时用；后台线程调用）。</summary>
    public Func<long, string?>? LiveResolver { get; set; }

    /// <summary>开始放映（主窗口切全屏、不关屏）。</summary>
    public event EventHandler? Started;

    /// <summary>结束了（主窗口退出全屏）；参数是最后放的那张照片的 id（-1 = 没有）。</summary>
    public event EventHandler<long>? Closed;

    public bool IsOpen => Visibility == Visibility.Visible;

    private double Seconds => AppSettings.SlideshowSeconds;
    private readonly Random _rng = new();
    private SlideTransition? _lastTransition;

    // ---------------- 开始 / 结束 ----------------

    /// <param name="screenWidth">屏幕的像素宽高：照片按它解码（推拉要放大一点，所以再大一些）。</param>
    public void Open(TimelineIndex index, long? startPhotoId, double screenWidth, double screenHeight)
    {
        _source = index;
        _boxW = Math.Max(640, screenWidth) * KenBurns.Zoom;
        _boxH = Math.Max(480, screenHeight) * KenBurns.Zoom;
        _paused = false;
        _slideCount = 0;
        _lastTransition = null;
        _cts = new CancellationTokenSource();
        SyncControls();
        BuildPlaylist(startPhotoId);

        LayerA.Source = LayerB.Source = null;
        _visA.Opacity = _visB.Opacity = 0;
        MessageText.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        Focus(FocusState.Programmatic);
        Started?.Invoke(this, EventArgs.Empty);

        if (_list!.Count == 0)
        {
            MessageText.Text = L("没有可播放的照片（视频将被跳过）。按 Esc 退出。");
            MessageText.Visibility = Visibility.Visible;
            ShowControls(stay: true);
            return;
        }
        StartMusic();
        ShowControls();
        _ = ShowCurrentAsync();
        _ = CheckSpotifyAsync();
    }

    private async Task CheckSpotifyAsync() => _spotifyInstalled = await Platform.SpotifyMusic.IsInstalledAsync();

    public void Close()
    {
        if (!IsOpen) return;
        long last = _list is { Current: >= 0 } l ? _source.Photos[l.Current].Id : -1;
        _generation++;
        _slideTimer?.Stop();
        _hideTimer?.Stop();
        _cts?.Cancel();
        _cts = null;
        DiscardPrepared();
        StopMusic();
        CloseMemory();
        CloseClips();
        _noticeTimer?.Stop();
        NoticeBar.Visibility = Visibility.Collapsed;
        _visA.StopAnimation("Scale"); _visB.StopAnimation("Scale");
        _visA.StopAnimation("Translation"); _visB.StopAnimation("Translation");
        LayerA.Source = LayerB.Source = null;
        _slideA?.Dispose(); _slideB?.Dispose();
        _slideA = _slideB = null;
        Visibility = Visibility.Collapsed;
        Closed?.Invoke(this, last);
    }

    private void BuildPlaylist(long? startPhotoId)
    {
        _list = new SlideshowPlaylist(_source, AppSettings.SlideshowShuffle, Environment.TickCount, startPhotoId);
        DiscardPrepared();
    }

    /// <summary>提前准备的那张不要了：做完后释放。</summary>
    private void DiscardPrepared()
    {
        // SoftwareBitmapSource 是 XAML 对象，只能在界面线程释放（在后台线程释放会抛 COMException，2026-11-30 按 Esc 退出时崩过）
        var dq = DispatcherQueue;
        if (_prepared is { } p) _ = p.Task.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result is { } slide && !dq.TryEnqueue(slide.Dispose)) slide.Bitmap.Dispose();
        }, TaskScheduler.Default);
        _prepared = null;
        DiscardPreparedClips();
    }

    // ---------------- 一张一张放 ----------------

    private async Task ShowCurrentAsync()
    {
        if (_list is not { Count: > 0 } list) return;
        int gen = ++_generation;
        _slideTimer?.Stop();

        // 回忆里的视频片段：放起来，再准备下一张
        if (IsMemory && IsClipAt(list.Position))
        {
            ShowClip(list.Position);
            CounterText.Text = string.Create(Loc.Culture, $"{list.Position + 1:N0} / {list.Count:N0}");
            if (list.Position + 1 < list.Count) PrepareMemoryItem(list.Position + 1);
            return;
        }

        // 读不出来的（文件没了）跳过；全部都读不出来时停下。回忆按配乐的时间换，不跳：上一张留着
        Slide? image = null;
        for (int tries = 0; tries < (IsMemory ? 1 : Math.Min(list.Count, 20)) && image is null; tries++)
        {
            image = await GetImageAsync(list.Current);
            if (gen != _generation || !IsOpen) return;
            if (image is null && !IsMemory) list.Next();
        }
        if (image is null && IsMemory) return;
        if (image is null)
        {
            MessageText.Text = L("无法读取照片（文件可能已不存在）。按 Esc 退出。");
            MessageText.Visibility = Visibility.Visible;
            return;
        }

        if (IsMemory) HideClipForPhoto();
        PutOnBackLayer(image, IsMemory ? MemorySlideSeconds : null);
        CounterText.Text = string.Create(Loc.Culture, $"{list.Position + 1:N0} / {list.Count:N0}");

        if (!_paused && !IsMemory) StartSlideTimer();
        // 下一张先准备好（回忆放到最后一张就不绕回第一张了；下一张是片段就先打开、跳好）
        if (IsMemory) { if (list.Position + 1 < list.Count) PrepareMemoryItem(list.Position + 1); }
        else if (list.Peek(1) is var next && next != list.Current) _prepared = (next, DecodeAsync(next));
    }

    /// <summary>
    /// 把图放到后面那一层、转场换到前面。<paramref name="showSeconds"/>：回忆模式下这张放多久（推拉动画的长度）；null 用普通放映的设置。
    /// </summary>
    private void PutOnBackLayer(Slide image, double? showSeconds)
    {
        var back = _front == LayerA ? LayerB : LayerA;
        var backVisual = back == LayerA ? _visA : _visB;
        var frontVisual = _front == LayerA ? _visA : _visB;
        back.Source = image.Source;
        // 这一层原来的图早就淡出了：现在才释放它的位图
        if (back == LayerA) { _slideA?.Dispose(); _slideA = image; } else { _slideB?.Dispose(); _slideB = image; }

        StartTransition(backVisual, frontVisual, showSeconds);
        _front = back;
        _slideCount++;
    }

    /// <summary>
    /// 换片的动画（docs/design/slideshow.md）。旧的一张（front）从它现在的样子出发（推拉做到一半也不会跳），
    /// 新的一张（back）按选的转场进来。「随机」每张从四种里挑一种，和上一张不一样。
    /// </summary>
    private void StartTransition(Visual back, Visual front, double? showSeconds = null)
    {
        // 回忆：一律推拉，淡入短一点（换片要落在拍子上）
        var kind = showSeconds is not null
            ? (Motion.Enabled ? SlideTransition.KenBurns : SlideTransition.Fade)
            : SlideTransitions.Pick(AppSettings.SlideshowTransition, _lastTransition, _rng, Motion.Enabled);
        _lastTransition = kind;
        float w = (float)Root.ActualWidth, h = (float)Root.ActualHeight;
        var c = back.Compositor;
        var fade = !Motion.Enabled ? TimeSpan.FromMilliseconds(1) : showSeconds is not null ? s_memoryFade : s_fade;
        var ease = Motion.EaseOut(c);

        back.StopAnimation("Scale");
        back.StopAnimation("Translation");
        back.CenterPoint = front.CenterPoint = new Vector3(w / 2, h / 2, 0);
        back.Scale = Vector3.One;
        back.Properties.InsertVector3("Translation", Vector3.Zero);
        front.StartAnimation("Opacity", FromCurrent(c, 0f, fade));

        switch (kind)
        {
            case SlideTransition.Fade:
                back.StartAnimation("Opacity", Motion.Scalar(c, 0, 1, fade));
                break;

            case SlideTransition.KenBurns:
            {
                back.StartAnimation("Opacity", Motion.Scalar(c, 0, 1, fade));
                var k = KenBurns.For(_slideCount);
                var duration = TimeSpan.FromSeconds(showSeconds ?? Seconds) + fade + fade;
                back.StartAnimation("Scale", Motion.Vector(c,
                    new Vector3((float)k.StartScale, (float)k.StartScale, 1), new Vector3((float)k.EndScale, (float)k.EndScale, 1), duration,
                    c.CreateLinearEasingFunction()));
                back.StartAnimation("Translation", Motion.Vector(c,
                    new Vector3((float)(k.StartX * w), (float)(k.StartY * h), 0), new Vector3((float)(k.EndX * w), (float)(k.EndY * h), 0), duration,
                    c.CreateLinearEasingFunction()));
                break;
            }

            case SlideTransition.Zoom:
                // 新的一张从稍大缩到正好，旧的一张稍微缩小着淡出
                back.StartAnimation("Opacity", Motion.Scalar(c, 0, 1, fade));
                back.StartAnimation("Scale", Motion.Vector(c, new Vector3(1.15f, 1.15f, 1), Vector3.One, fade + TimeSpan.FromMilliseconds(300), ease));
                front.StartAnimation("Scale", FromCurrent(c, new Vector3(0.92f, 0.92f, 1), fade));
                break;

            case SlideTransition.Slide:
                // 新的一张从右边滑进来，旧的一张往左让开、淡出
                var slide = TimeSpan.FromMilliseconds(700);
                back.StartAnimation("Opacity", Motion.Scalar(c, 0, 1, TimeSpan.FromMilliseconds(200)));
                back.StartAnimation("Translation", Motion.Vector(c, new Vector3(w, 0, 0), Vector3.Zero, slide, ease));
                front.StartAnimation("Translation", FromCurrent(c, new Vector3(-w * 0.35f, 0, 0), slide, ease));
                front.StartAnimation("Opacity", FromCurrent(c, 0f, slide));
                break;
        }
        if (_paused) PauseKenBurns(true);
    }

    /// <summary>从属性现在的值（动画做到一半也算）出发的动画。</summary>
    private static ScalarKeyFrameAnimation FromCurrent(Compositor c, float to, TimeSpan duration)
    {
        var a = c.CreateScalarKeyFrameAnimation();
        a.InsertExpressionKeyFrame(0f, "this.StartingValue");
        a.InsertKeyFrame(1f, to);
        a.Duration = duration;
        return a;
    }

    private static Vector3KeyFrameAnimation FromCurrent(Compositor c, Vector3 to, TimeSpan duration, CompositionEasingFunction? ease = null)
    {
        var a = c.CreateVector3KeyFrameAnimation();
        a.InsertExpressionKeyFrame(0f, "this.StartingValue");
        if (ease is null) a.InsertKeyFrame(1f, to); else a.InsertKeyFrame(1f, to, ease);
        a.Duration = duration;
        return a;
    }

    private void PauseKenBurns(bool pause)
    {
        var visual = _front == LayerA ? _visA : _visB;
        foreach (var prop in new[] { "Scale", "Translation" })
        {
            if (visual.TryGetAnimationController(prop) is not { } controller) continue;
            if (pause) controller.Pause(); else controller.Resume();
        }
    }

    private void StartSlideTimer()
    {
        _slideTimer ??= CreateSlideTimer();
        _slideTimer.Stop();
        _slideTimer.Interval = TimeSpan.FromSeconds(Seconds) + s_fade;
        _slideTimer.Start();
    }

    private DispatcherQueueTimer CreateSlideTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.IsRepeating = false;
        t.Tick += (_, _) =>
        {
            // 回调里抛出的异常会让进程直接退出（0xC000027B），兜住
            try
            {
                if (!IsOpen || _paused || _list is null) return;
                _list.Next();
                _ = ShowCurrentAsync();
            }
            catch (Exception ex) { App.LogCrash("放映换下一张", ex); }
        };
        return t;
    }

    private async Task<Slide?> GetImageAsync(int index)
    {
        if (_prepared is { } p && p.Index == index)
        {
            _prepared = null;
            return await p.Task;
        }
        return await DecodeAsync(index);
    }

    /// <summary>按屏幕大小解码（编辑过的按配方渲染）；读不出来返回 null。</summary>
    private async Task<Slide?> DecodeAsync(int index)
    {
        if (index < 0 || index >= _source.Count || _cts is not { } cts) return null;
        var photo = _source.Photos[index];
        if (photo.IsVideo) return null;   // 回忆里的视频片段走视频图层（SlideshowView.Clips.cs）
        var path = _source.GetFullPath(index);
        var ct = cts.Token;
        try
        {
            var bitmap = await Task.Run(async () =>
            {
                EditRecipe? recipe = null;
                if (photo.IsEdited && RecipeGetter is { } get)
                {
                    try { recipe = get(photo.Id); }
                    catch (Exception ex) when (ex is NotSupportedException or FormatException) { }
                }
                if (recipe is null)
                    return (await WicDecoding.DecodeToFitAsync(path, _boxW, _boxH, MaxPixels, ct)).Bitmap;
                var live = recipe.UsesLiveVideo ? LiveResolver?.Invoke(photo.Id) : null;
                return (await EditRenderer.RenderToFitAsync(path, live, recipe, _boxW, _boxH, MaxPixels, ct)).Bitmap;
            }, ct);
            if (ct.IsCancellationRequested) { bitmap.Dispose(); return null; }
            var source = new SoftwareBitmapSource();
            try { await source.SetBitmapAsync(bitmap); }
            catch { source.Dispose(); bitmap.Dispose(); throw; }
            return new Slide(source, bitmap);   // 位图不在这里释放，见 Slide
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.LogCrash($"放映时读不出 {path}", ex);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    // ---------------- 控制 ----------------

    private void TogglePause()
    {
        _paused = !_paused;
        PlayIcon.Glyph = _paused ? "" : "";
        ToolTipService.SetToolTip(PlayButton, _paused ? L("继续 (空格)") : L("暂停 (空格)"));
        PauseKenBurns(_paused);
        if (IsMemory) { PauseMemory(_paused); ShowControls(stay: _paused); return; }
        if (_paused) _slideTimer?.Stop(); else StartSlideTimer();
        // 音乐跟着暂停 / 继续
        if (_music is { } m) { if (_paused) m.Pause(); else m.Play(); }
        if (_spotify is { } sp) _ = _paused ? sp.PauseAsync() : sp.ResumeAsync();
        ShowControls(stay: _paused);
    }

    private void Go(int delta)
    {
        if (_list is not { Count: > 0 } list) return;
        if (IsMemory) { GoMemory(delta); ShowControls(); return; }
        if (delta > 0) list.Next(); else list.Previous();
        _ = ShowCurrentAsync();
        ShowControls();
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape: Close(); e.Handled = true; break;
            case VirtualKey.Space: TogglePause(); e.Handled = true; break;
            case VirtualKey.Right: Go(1); e.Handled = true; break;
            case VirtualKey.Left: Go(-1); e.Handled = true; break;
            case VirtualKey.M: ToggleMute(); e.Handled = true; break;
        }
    }

    private void Prev_Click(object sender, RoutedEventArgs e) { Go(-1); Focus(FocusState.Programmatic); }
    private void Next_Click(object sender, RoutedEventArgs e) { Go(1); Focus(FocusState.Programmatic); }
    private void Play_Click(object sender, RoutedEventArgs e) { TogglePause(); Focus(FocusState.Programmatic); }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>点画面：暂停 / 继续（控制条上的点击不算）。</summary>
    private void Root_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_overControls) return;
        TogglePause();
        RestoreFocus();
    }

    private void Interval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || IntervalBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        AppSettings.SlideshowSeconds = int.Parse(tag);
        if (!_paused && IsOpen) StartSlideTimer();
        Focus(FocusState.Programmatic);
    }

    private void Transition_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || TransitionBox.SelectedIndex < 0) return;
        AppSettings.SlideshowTransition = SlideTransitions.All[TransitionBox.SelectedIndex].Kind;
        _lastTransition = null;   // 从下一张开始用新的
    }

    private void Shuffle_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.SlideshowShuffle = ShuffleToggle.IsChecked == true;
        // 从现在这张接着放：新的顺序里以它开头
        long? current = _list is { Current: >= 0 } l ? _source.Photos[l.Current].Id : null;
        BuildPlaylist(current);
        if (_list is { Count: > 0 } list)
        {
            CounterText.Text = string.Create(Loc.Culture, $"{list.Position + 1:N0} / {list.Count:N0}");
            DiscardPrepared();
            _prepared = (list.Peek(1), DecodeAsync(list.Peek(1)));
        }
        Focus(FocusState.Programmatic);
    }

    private void SyncControls()
    {
        _syncing = true;
        try
        {
            IntervalBox.SelectedIndex = AppSettings.SlideshowSeconds switch { <= 3 => 0, >= 8 => 2, _ => 1 };
            TransitionBox.SelectedIndex = Array.FindIndex(SlideTransitions.All, t => t.Kind == AppSettings.SlideshowTransition);
            TransitionBox.IsEnabled = Motion.Enabled;   // 系统关了动画效果：只用淡入淡出
            ShuffleToggle.IsChecked = AppSettings.SlideshowShuffle;
            PlayIcon.Glyph = "";
            UpdateMusicText();
        }
        finally
        {
            _syncing = false;
        }
    }

    // ---------------- 控制条显示 / 隐藏 ----------------

    private void Root_PointerMoved(object sender, PointerRoutedEventArgs e) => ShowControls(stay: _paused);

    private void ControlBar_PointerEntered(object sender, PointerRoutedEventArgs e) { _overControls = true; ShowControls(stay: true); }
    private void ControlBar_PointerExited(object sender, PointerRoutedEventArgs e) { _overControls = false; ShowControls(stay: _paused); }

    private void ShowControls(bool stay = false)
    {
        if (!IsOpen) return;
        if (ControlBar.Opacity < 1)
        {
            ControlBar.IsHitTestVisible = true;
            ControlBar.Opacity = 1;
        }
        _hideTimer ??= CreateHideTimer();
        _hideTimer.Stop();
        if (!stay) _hideTimer.Start();
    }

    private DispatcherQueueTimer CreateHideTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = s_controlsVisible;
        t.IsRepeating = false;
        t.Tick += (_, _) =>
        {
            if (_overControls || _paused || MusicMenu.IsOpen || MoodMenu.IsOpen || IntervalBox.IsDropDownOpen || TransitionBox.IsDropDownOpen) { t.Start(); return; }
            ControlBar.Opacity = 0;
            ControlBar.IsHitTestVisible = false;
        };
        return t;
    }

    // ---------------- 音乐 ----------------

    private void MusicMenu_Opening(object sender, object e)
    {
        MusicMenu.Items.Clear();
        var pick = new MenuFlyoutItem { Text = L("选择音乐…"), Icon = new FontIcon { Glyph = "" } };
        pick.Click += async (_, _) => await PickMusicAsync();
        MusicMenu.Items.Add(pick);
        if (_spotifyInstalled)
        {
            var spotify = new MenuFlyoutItem { Text = L("使用 Spotify 歌单…"), Icon = new FontIcon { Glyph = "" } };
            spotify.Click += async (_, _) => await PickSpotifyAsync();
            MusicMenu.Items.Add(spotify);
        }
        if (AppSettings.SlideshowMusic is { Length: > 0 } current)
        {
            if (!SpotifyLink.IsSpotify(current))
            {
                var mute = new MenuFlyoutItem { Text = _music is { IsMuted: true } ? L("取消静音 (M)") : L("静音 (M)") };
                mute.Click += (_, _) => ToggleMute();
                MusicMenu.Items.Add(mute);
            }
            var none = new MenuFlyoutItem { Text = L("无音乐") };
            none.Click += (_, _) =>
            {
                AppSettings.SlideshowMusic = null;
                StopMusic();
                UpdateMusicText();
            };
            MusicMenu.Items.Add(none);
        }
    }

    private async Task PickMusicAsync()
    {
        if (XamlRoot is null) return;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            foreach (var ext in new[] { ".mp3", ".m4a", ".aac", ".wav", ".flac", ".wma" }) picker.FileTypeFilter.Add(ext);
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            AppSettings.SlideshowMusic = file.Path;
            ApplyPickedMusic();
        }
        catch (Exception ex)
        {
            App.LogCrash("放映选择音乐", ex);
        }
        finally
        {
            Focus(FocusState.Programmatic);
        }
    }

    /// <summary>粘贴一个 Spotify 歌单 / 专辑 / 单曲链接（在 Spotify 里「分享 › 复制链接」）。</summary>
    private async Task PickSpotifyAsync()
    {
        if (XamlRoot is null) return;
        var box = new TextBox
        {
            PlaceholderText = "https://open.spotify.com/playlist/…",
            Text = SpotifyLink.IsSpotify(AppSettings.SlideshowMusic) ? AppSettings.SlideshowMusic! : "",
        };
        var error = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed), Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = L("在 Spotify 中对歌单、专辑或单曲选择「分享 › 复制链接」，然后粘贴到此处。开始播放时将打开 Spotify 进行播放，暂停或退出时同步暂停。"),
            TextWrapping = TextWrapping.Wrap, FontSize = 13,
        });
        panel.Children.Add(box);
        panel.Children.Add(error);
        panel.Children.Add(new TextBlock
        {
            Text = L("单曲无需登录。歌单和专辑需登录 Spotify，才能从第一首开始按顺序播放。"),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7,
        });
        using var signInCts = new CancellationTokenSource();
        panel.Children.Add(BuildSpotifySignIn(signInCts.Token));
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = L("Spotify 配乐"), Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
            PrimaryButtonText = L("使用"), CloseButtonText = L("取消"), DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Closed += (_, _) => signInCts.Cancel();
        string? uri = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            uri = SpotifyLink.Normalize(box.Text);
            if (uri is not null) return;
            args.Cancel = true;
            error.Text = L("无法识别此链接。请使用 open.spotify.com 的歌单、专辑、单曲或艺人链接。");
            error.Visibility = Visibility.Visible;
        };
        var result = await dialog.ShowAsync();
        RestoreFocus();
        if (result != ContentDialogResult.Primary || uri is null) return;
        AppSettings.SlideshowMusic = uri;
        ApplyPickedMusic();
    }

    /// <summary>
    /// 「登录 Spotify」一节。Spotify 不给第三方应用共用的 Client ID（开发模式每个应用最多 5 个用户、拥有者要 Premium），
    /// 所以每个人在 developer.spotify.com 注册一个自己的应用，把 Client ID 填进来（PKCE 登录，不需要密钥）。
    /// </summary>
    private UIElement BuildSpotifySignIn(CancellationToken dialogClosed)
    {
        var section = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        section.Children.Add(new TextBlock { Text = L("登录 Spotify"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        var button = new Button();
        var idBox = new TextBox { Header = "Client ID", PlaceholderText = L("32 位十六进制字符"), Text = AppSettings.SpotifyClientId ?? "" };
        var steps = new StackPanel { Spacing = 4 };
        steps.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8,
            Text = L("首次使用需注册您自己的 Spotify 应用（免费，仅需一次）：\n")
                 + L("1. 打开 Spotify 开发者后台，使用您的 Spotify 账号登录，点击「Create app」。\n")
                 + L("2. 名称可任意填写；Redirect URI 填写 ") + SpotifyApi.RedirectUri + L("；API 选择「Web API」。\n")
                 + L("3. 在应用的「User Management」中添加您自己的账号邮箱。\n")
                 + L("4. 将「Client ID」复制到下方。\n")
                 + L("根据 Spotify 的规定，注册应用的账号须为 Premium 账号，且仅能读取您自己创建或参与协作的歌单。"),
        });
        steps.Children.Add(new HyperlinkButton { Content = L("打开 Spotify 开发者后台"), NavigateUri = new Uri("https://developer.spotify.com/dashboard"), Padding = new Thickness(0) });
        section.Children.Add(status);
        section.Children.Add(steps);
        section.Children.Add(idBox);
        section.Children.Add(button);

        bool busy = false;
        async Task RefreshAsync()
        {
            var api = Platform.SpotifyMusic.Api;
            bool signedIn = api is { IsSignedIn: true };
            steps.Visibility = idBox.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
            button.Content = signedIn ? L("退出登录") : L("登录");
            status.Text = signedIn ? L("已登录。") : L("未登录。");
            if (!signedIn) return;
            try { var who = await api!.GetDisplayNameAsync(dialogClosed); status.Text = L($"已登录：{who}"); }
            catch (Exception ex) when (ex is Core.Music.SpotifyException or System.Net.Http.HttpRequestException)
            {
                status.Text = L($"已登录（当前无法连接 Spotify：{ex.Message}）");
            }
            catch (OperationCanceledException) { }
        }

        button.Click += async (_, _) =>
        {
            if (busy) return;
            if (Platform.SpotifyMusic.Api is { IsSignedIn: true } current)
            {
                current.SignOut();
                await RefreshAsync();
                return;
            }
            var id = idBox.Text.Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9a-fA-F]{32}$"))
            {
                status.Text = L("Client ID 应为 32 位十六进制字符（位于开发者后台中应用的「Settings」页）。");
                return;
            }
            AppSettings.SpotifyClientId = id;
            busy = true;
            button.IsEnabled = false;
            status.Text = L("请在浏览器中登录 Spotify 并同意授权，然后返回此处…");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(dialogClosed);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                await Platform.SpotifyMusic.Api!.SignInAsync(u => _ = Windows.System.Launcher.LaunchUriAsync(u), timeout.Token);
                BringToFront?.Invoke();
                await RefreshAsync();
            }
            catch (OperationCanceledException) { if (!dialogClosed.IsCancellationRequested) status.Text = L("3 分钟内未完成登录，可再次点击「登录」。"); }
            catch (Core.Music.SpotifyException ex) { status.Text = ex.Message; }
            catch (System.Net.Sockets.SocketException) { status.Text = L($"本机端口 {SpotifyApi.RedirectPort} 已被占用，请关闭占用该端口的程序后重试。"); }
            catch (System.Net.Http.HttpRequestException ex) { status.Text = L($"无法连接 Spotify：{ex.Message}"); }
            finally
            {
                busy = false;
                button.IsEnabled = true;
            }
        };
        _ = RefreshAsync();
        return section;
    }

    private DispatcherQueueTimer? _noticeTimer;

    /// <summary>放映顶上显示一句提示，8 秒后消失。</summary>
    private void ShowNotice(string text)
    {
        if (!IsOpen) return;
        NoticeText.Text = text;
        NoticeBar.Visibility = Visibility.Visible;
        if (_noticeTimer is null)
        {
            _noticeTimer = DispatcherQueue.CreateTimer();
            _noticeTimer.Interval = TimeSpan.FromSeconds(8);
            _noticeTimer.IsRepeating = false;
            _noticeTimer.Tick += (_, _) => NoticeBar.Visibility = Visibility.Collapsed;
        }
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private void UpdateMusicText()
    {
        var path = AppSettings.SlideshowMusic;
        MusicText.Text = path is not { Length: > 0 } ? L("音乐")
            : SpotifyLink.IsSpotify(path) ? SpotifyLink.Describe(path)
            : System.IO.Path.GetFileNameWithoutExtension(path);
        MusicIcon.Glyph = _music is { IsMuted: true } ? "" : "";
    }

    private void StartMusic()
    {
        if (AppSettings.SlideshowMusic is { } uri && SpotifyLink.IsSpotify(uri))
        {
            _spotify = new Platform.SpotifyMusic();
            _ = StartSpotifyAsync(_spotify, uri);
            return;
        }
        if (AppSettings.SlideshowMusic is not { Length: > 0 } path || !System.IO.File.Exists(path)) return;
        try
        {
            _music = new MediaPlayer { IsLoopingEnabled = true, Volume = 0 };
            _music.Source = MediaSource.CreateFromUri(new Uri(path));
            _music.Play();
            _ = FadeMusicAsync(_music, 0, 1, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            App.LogCrash("放映的音乐", ex);
            _music = null;
        }
    }

    private async Task StartSpotifyAsync(Platform.SpotifyMusic spotify, string uri)
    {
        try
        {
            await spotify.StartAsync(uri,
                bringBack: () => { if (!IsOpen) return; BringToFront?.Invoke(); RestoreFocus(); },
                notify: text => { if (_spotify == spotify) ShowNotice(L($"Spotify：{text}")); });
            if (_paused) await spotify.PauseAsync();
        }
        catch (Exception ex) { App.LogCrash("放映的 Spotify 配乐", ex); }
        RestoreFocus();
    }

    private void StopMusic()
    {
        if (_spotify is { } sp)
        {
            _spotify = null;
            _ = sp.StopAsync();
        }
        if (_music is not { } m) return;
        _music = null;
        _ = FadeOutAndDisposeAsync(m);
    }

    private static async Task FadeOutAndDisposeAsync(MediaPlayer m)
    {
        await FadeMusicAsync(m, m.Volume, 0, TimeSpan.FromMilliseconds(500));
        try { m.Pause(); } catch (Exception) { }
        m.Dispose();
    }

    private static async Task FadeMusicAsync(MediaPlayer m, double from, double to, TimeSpan duration)
    {
        const int steps = 20;
        for (int i = 1; i <= steps; i++)
        {
            await Task.Delay(duration / steps);
            try { m.Volume = from + (to - from) * i / steps; } catch (Exception) { return; }
        }
    }

    private void ToggleMute()
    {
        if (_music is not { } m) return;
        m.IsMuted = !m.IsMuted;
        UpdateMusicText();
        if (IsMemory) UpdateMoodText();
    }
}
