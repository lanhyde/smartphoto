using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Composition;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Video;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace SmartPhoto.Controls.Slideshow;

/// <summary>
/// 回忆里的视频片段（docs/design/memory-clips.md 第 5 节）：两个视频图层（相邻两段都是片段时也能交叉淡化）和两层照片一起淡入淡出。
/// 片段原样放（不推拉）、静音；前一张显示时就把下一段打开、跳到开始的地方、停在第一帧，换片时只要放。
/// 时间还是以配乐为准：片段晚了一点也按配乐的时间换下一张；最后一段放完了就停在最后一帧。
/// 编辑过转、裁、调色、滤镜的视频：每一帧按配方画到同一层的交换链上（docs/design/video-edit.md 第 8 节）。
/// </summary>
public sealed partial class SlideshowView
{
    /// <summary>一段打开了的片段。<see cref="Ready"/>：打开了、跳到了开始的地方。</summary>
    private sealed class Clip(long photoId, MediaPlayer player, MediaPlayerElement element, double startSec)
    {
        public long PhotoId { get; } = photoId;
        public MediaPlayer Player { get; } = player;
        public MediaPlayerElement Element { get; } = element;
        public double StartSec { get; } = startSec;
        public bool Ready { get; set; }
        public bool Failed { get; set; }
        public bool Shown { get; set; }
        /// <summary>显示时还没准备好：准备好以后从这里（秒）开始放。</summary>
        public double? PlayFrom { get; set; }
        /// <summary>编辑过画面的：边放边画。</summary>
        public EditedVideoDrawer? Drawer { get; set; }
        public CanvasSwapChain? Chain { get; set; }
    }

    private Visual? _visVA, _visVB;
    private Clip? _clipA, _clipB;        // 两个视频图层各自的片段
    private Clip? _clipFront;            // 正在显示的片段（照片在前面时为 null）
    private MediaPlayerElement? _lastVideo;   // 最近用过的视频图层：准备下一段用另一个（它可能还在淡出）

    private void InitClipLayers()
    {
        _visVA = Motion.VisualOf(VideoHostA);
        _visVB = Motion.VisualOf(VideoHostB);
        _visVA.Opacity = _visVB.Opacity = 0;
    }

    /// <summary>放映顺序里第 <paramref name="position"/> 张是不是片段。</summary>
    private bool IsClipAt(int position) =>
        _list is { } l && position >= 0 && position < l.Count && _source.Photos[l.At(position)].IsVideo;

    private static double VideoSec(Core.Timeline.TimelinePhoto p) => p.DurationMs / 1000.0;

    /// <summary>视频看过的结果（docs/design/clip-quality.md）：没有时照旧按 1/3。</summary>
    private ClipQualityMap ClipQualities => _memory?.Clips ?? ClipQualityMap.Empty;

    /// <summary>排时间表时当作片段有多长：能用的部分（整段不能用的为 0，不放）。和后台挑片段一样算。</summary>
    private double UsableSec(Core.Timeline.TimelinePhoto p) => ClipQualities.UsableSec(p.Id, VideoSec(p), p.Trim);

    /// <summary>一个位置几秒（自带的曲子按拍子；自己的音乐、没有配乐 3 秒）。</summary>
    private double MemorySlotSec => MusicFitter.SlotSec(_memoryOwnMusic is null ? _memoryTrack : null, MemoryFitOptions);

    /// <summary>排时间表的规则：年度回顾放得长、有结尾卡（docs/design/year-review.md 第 4 节），别的默认。</summary>
    private MusicFitter.Options MemoryFitOptions => MusicFitter.For(_memory?.Kind ?? MemoryKind.Event);

    /// <summary>
    /// 时间表：照片占 1 个位置，片段按现在一个位置几秒算占 1 或 2 个（<see cref="MemoryClips.SlotsFor"/>）。
    /// 换了音乐、位置变短以后不够 1 个位置的片段这次不放（从放映单里拿掉，<see cref="_list"/> 会换成新的）。
    /// </summary>
    private ShowTimeline FitMemory()
    {
        if (_list is not { } list) return new ShowTimeline(0, [], 0, 0);
        double slot = MemorySlotSec;
        bool TooShort(Core.Timeline.TimelinePhoto p) => p.IsVideo && MemoryClips.SlotsFor(UsableSec(p), slot) == 0;
        bool drop = false;
        for (int i = 0; i < list.Count && !drop; i++) drop = TooShort(_source.Photos[list.At(i)]);
        if (drop)
        {
            int position = list.Position;
            _source = _source.Filter(p => !TooShort(p));
            _list = list = new Core.Timeline.SlideshowPlaylist(_source, videos: true);
            list.MoveTo(position);
            DiscardPrepared();
        }
        var slots = new int[list.Count];
        for (int i = 0; i < slots.Length; i++)
        {
            var p = _source.Photos[list.At(i)];
            slots[i] = p.IsVideo ? MemoryClips.SlotsFor(UsableSec(p), slot) : 1;
        }
        var timeline = MusicFitter.Fit(_memoryOwnMusic is null ? _memoryTrack : null, slots, MemoryFitOptions);
        UpdateCaptions(timeline.PhotoCount);
        return timeline;
    }

    /// <summary>第 <paramref name="position"/> 张：照片先解码，片段先打开、跳好。</summary>
    private void PrepareMemoryItem(int position)
    {
        if (_list is not { } list || position < 0 || position >= list.Count) return;
        if (IsClipAt(position)) PrepareClip(position);
        else _prepared = (list.At(position), DecodeAsync(list.At(position)));
    }

    /// <summary>
    /// 在没在用的视频图层上打开第 <paramref name="position"/> 张（片段），跳到开始的地方停住（透明，看不见）。
    /// 开始的时间按这一张放多久算（第 4 节：1/3 处，放不下往前挪；避开看过的视频里误拍和太暗的几秒，docs/design/clip-quality.md）。
    /// </summary>
    private Clip? PrepareClip(int position)
    {
        if (_list is not { } list || _cts is null) return null;
        int index = list.At(position);
        var photo = _source.Photos[index];
        if (FindClip(photo.Id) is { } existing && !existing.Shown) return existing;

        var element = _lastVideo == VideoA ? VideoB : VideoA;
        if (_clipFront?.Element == element) element = element == VideoA ? VideoB : VideoA;
        ReleaseClip(element == VideoA ? _clipA : _clipB);

        double show = position < _showTimeline.PhotoCount ? _showTimeline.DurationOf(position) : MemorySlotSec * 2;
        double start = ClipQualities.StartSec(photo.Id, VideoSec(photo), show + ShowFrames.SlideFade, photo.Trim);
        MediaPlayer player;
        try
        {
            player = new MediaPlayer { IsMuted = true, AutoPlay = false, Volume = 0 };
            player.CommandManager.IsEnabled = false;
        }
        catch (Exception ex) { App.LogCrash("回忆片段的播放器", ex); return null; }
        var clip = new Clip(photo.Id, player, element, start);
        if (element == VideoA) _clipA = clip; else _clipB = clip;
        var dq = DispatcherQueue;
        player.MediaOpened += (p, _) =>
        {
            try { p.PlaybackSession.Position = TimeSpan.FromSeconds(clip.PlayFrom ?? start); } catch (Exception) { }
            dq.TryEnqueue(() =>
            {
                clip.Ready = true;
                if (clip.PlayFrom is not null && clip == _clipFront && !_paused) clip.Player.Play();
            });
        };
        player.MediaFailed += (_, e) => dq.TryEnqueue(() =>
        {
            clip.Failed = true;
            App.LogCrash($"回忆片段放不了：{e.Error} {e.ErrorMessage}", new InvalidOperationException(e.ExtendedErrorCode?.Message));
            if (clip == _clipFront) HideFailedClip(clip);
        });
        try
        {
            player.Source = MediaSource.CreateFromUri(new Uri(_source.GetFullPath(index)));
            element.SetMediaPlayer(player);
            if (photo.IsEdited) StartClipDrawing(clip, photo);
        }
        catch (Exception ex)
        {
            clip.Failed = true;
            App.LogCrash("回忆片段打不开", ex);
        }
        return clip;
    }

    /// <summary>编辑过画面的片段：播放器出帧时按配方画到这一层的交换链上（画面大小 = 整个放映区）。</summary>
    private void StartClipDrawing(Clip clip, Core.Timeline.TimelinePhoto photo)
    {
        if (RecipeGetter is not { } get) return;
        EditRecipe? recipe;
        try { recipe = get(photo.Id)?.ForVideo(); }
        catch (Exception ex) when (ex is NotSupportedException or FormatException) { return; }
        if (recipe is not { NeedsVideoDrawing: true }) return;
        var panel = CanvasFor(clip.Element);
        double w = Math.Max(1, Root.ActualWidth), h = Math.Max(1, Root.ActualHeight);
        float dpi = (float)(96 * (XamlRoot?.RasterizationScale ?? 1.0));
        bool swap = photo.Orientation is >= 5 and <= 8;
        var device = CanvasDevice.GetSharedDevice();
        clip.Chain = new CanvasSwapChain(device, (float)w, (float)h, dpi);
        clip.Drawer = new EditedVideoDrawer(clip.Player, device, recipe, swap ? photo.Height : photo.Width, swap ? photo.Width : photo.Height);
        clip.Drawer.SetSwapChain(clip.Chain);
        panel.SwapChain = clip.Chain;
    }

    private CanvasSwapChainPanel CanvasFor(MediaPlayerElement element) => element == VideoA ? VideoCanvasA : VideoCanvasB;

    private Clip? FindClip(long photoId) =>
        _clipA?.PhotoId == photoId ? _clipA : _clipB?.PhotoId == photoId ? _clipB : null;

    /// <summary>
    /// 显示第 <paramref name="position"/> 张（片段）：放起来、淡入；前面的照片 / 片段淡出。
    /// 不是从这一张开头进来的（暂停时跳过来、去掉一张之后）按配乐的位置往后放。
    /// </summary>
    private void ShowClip(int position)
    {
        if (_list is not { } list) return;
        var photo = _source.Photos[list.At(position)];
        var clip = FindClip(photo.Id) is { Shown: false } c ? c : PrepareClip(position);
        if (clip is null || clip.Failed) return;   // 放不了：上一张留着
        double into = position < _showTimeline.PhotoCount ? Math.Max(0, MemoryPosition - _showTimeline.SlideStarts[position]) : 0;
        if (into > 0.3) clip.PlayFrom = clip.StartSec + into;
        clip.Shown = true;
        if (clip.Ready)
        {
            if (clip.PlayFrom is { } from) try { clip.Player.PlaybackSession.Position = TimeSpan.FromSeconds(from); } catch (Exception) { }
            if (!_paused) clip.Player.Play();
        }
        else clip.PlayFrom ??= clip.StartSec;

        var c2 = (clip.Element == VideoA ? _visVA : _visVB)!;
        var fade = Motion.Enabled ? s_memoryFade : TimeSpan.FromMilliseconds(1);
        c2.StartAnimation("Opacity", Motion.Scalar(c2.Compositor, 0, 1, fade));
        var image = _front == LayerA ? _visA : _visB;
        image.StartAnimation("Opacity", FromCurrent(image.Compositor, 0f, fade));
        if (_clipFront is { } old && old != clip) FadeOutClip(old, fade);
        _clipFront = clip;
        _lastVideo = clip.Element;
        _slideCount++;
    }

    /// <summary>照片换上来时：前面的片段淡出，淡完停下。</summary>
    private void HideClipForPhoto()
    {
        if (_clipFront is not { } clip) return;
        _clipFront = null;
        FadeOutClip(clip, Motion.Enabled ? s_memoryFade : TimeSpan.FromMilliseconds(1));
    }

    private void FadeOutClip(Clip clip, TimeSpan fade)
    {
        var v = (clip.Element == VideoA ? _visVA : _visVB)!;
        v.StartAnimation("Opacity", FromCurrent(v.Compositor, 0f, fade));
        _ = Task.Delay(fade + TimeSpan.FromMilliseconds(100)).ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
        {
            if (clip != _clipFront) try { clip.Player.Pause(); } catch (Exception) { }
        }), TaskScheduler.Default);
    }

    /// <summary>显示着的片段放不了（解码失败）：淡出，前面那张照片回来。</summary>
    private void HideFailedClip(Clip clip)
    {
        _clipFront = null;
        var fade = Motion.Enabled ? s_memoryFade : TimeSpan.FromMilliseconds(1);
        FadeOutClip(clip, fade);
        var image = _front == LayerA ? _visA : _visB;
        image.StartAnimation("Opacity", FromCurrent(image.Compositor, 1f, fade));
    }

    /// <summary>暂停 / 继续：正在显示的片段一起停。</summary>
    private void PauseClip(bool pause)
    {
        if (_clipFront is not { Ready: true } clip) return;
        try
        {
            if (pause) clip.Player.Pause();
            // 放完了（最后一段比视频还长）停在最后一帧，不从头放
            else if (clip.Player.PlaybackSession.Position < clip.Player.PlaybackSession.NaturalDuration - TimeSpan.FromMilliseconds(100)) clip.Player.Play();
        }
        catch (Exception) { }
    }

    /// <summary>回忆结束：片段跟着照片一起变黑。</summary>
    private void FadeOutClipAtEnd(TimeSpan duration)
    {
        if (_clipFront is not { } clip) return;
        var v = (clip.Element == VideoA ? _visVA : _visVB)!;
        v.StartAnimation("Opacity", FromCurrent(v.Compositor, 0f, duration));
    }

    /// <summary>提前准备的片段不要了（放映单变了）：没在显示的都放掉。</summary>
    private void DiscardPreparedClips()
    {
        foreach (var clip in new[] { _clipA, _clipB })
            if (clip is not null && clip != _clipFront && !clip.Shown) ReleaseClip(clip);
    }

    private void ReleaseClip(Clip? clip)
    {
        if (clip is null) return;
        if (_clipA == clip) _clipA = null;
        if (_clipB == clip) _clipB = null;
        if (_clipFront == clip) _clipFront = null;
        try
        {
            if (clip.Drawer is { } drawer)
            {
                clip.Drawer = null;
                drawer.Dispose();
                var panel = CanvasFor(clip.Element);
                if (panel.SwapChain == clip.Chain) panel.SwapChain = null;
                clip.Chain?.Dispose();
                clip.Chain = null;
            }
            clip.Element.SetMediaPlayer(null);
            clip.Player.Pause();
            clip.Player.Dispose();
        }
        catch (Exception ex) { App.LogCrash("释放回忆片段", ex); }
    }

    /// <summary>放映结束：两个视频图层都清掉。</summary>
    private void CloseClips()
    {
        ReleaseClip(_clipA);
        ReleaseClip(_clipB);
        _clipFront = null;
        _lastVideo = null;
        if (_visVA is not null) { _visVA.StopAnimation("Opacity"); _visVA.Opacity = 0; }
        if (_visVB is not null) { _visVB.StopAnimation("Opacity"); _visVB.Opacity = 0; }
    }
}
