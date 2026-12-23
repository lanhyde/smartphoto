using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Video;

namespace SmartPhoto.Controls.Slideshow;

/// <summary>
/// 年度回顾放映（docs/design/year-review.md 第 4 节）：每章第一张出现时左下角的字幕（淡入，2 秒后淡出），
/// 最后一张后面的结尾卡（「2019年 · 3,552 张照片 · 1 次旅行 · 10 个事件」）。时间和导出的视频一样（<see cref="ShowFrames"/>）。
/// </summary>
public sealed partial class SlideshowView
{
    private static readonly TimeSpan s_captionFade = TimeSpan.FromSeconds(ShowFrames.CaptionFade);
    private static readonly TimeSpan s_captionHold = TimeSpan.FromSeconds(ShowFrames.CaptionHold);

    private string?[]? _captions;          // 放映顺序里第 i 张要出的字幕（null = 不出）
    private bool _endCardShown;
    private DispatcherQueueTimer? _captionTimer;

    /// <summary>排完时间表以后：前 <paramref name="count"/> 张各自要不要出字幕（按拍摄时间对字幕表）。</summary>
    private void UpdateCaptions(int count)
    {
        _captions = null;
        if (_memory?.Year is not { Captions.Count: > 0 } year || _list is not { } list) return;
        var times = new DateTime[Math.Min(count, list.Count)];
        for (int i = 0; i < times.Length; i++) times[i] = _source.Photos[list.At(i)].TakenAt;
        _captions = YearReview.CaptionsFor(times, year.Captions);
    }

    /// <summary>换到第 <paramref name="slot"/> 张：这一张有字幕就淡入，2 秒后淡出（没有就让上一行自己淡完）。</summary>
    private void ShowCaption(int slot)
    {
        if (_captions is null || slot < 0 || slot >= _captions.Length || _captions[slot] is not { } text || _endCardShown) return;
        CaptionText.Text = CaptionShadow.Text = text;
        CaptionPanel.Visibility = Visibility.Visible;
        FadeElement(CaptionPanel, 1, s_captionFade);
        if (_captionTimer is null)
        {
            _captionTimer = DispatcherQueue.CreateTimer();
            _captionTimer.IsRepeating = false;
            _captionTimer.Tick += (_, _) =>
            {
                try { FadeElement(CaptionPanel, 0, s_captionFade, collapse: true); }
                catch (Exception ex) { App.LogCrash("年度回顾的字幕", ex); }
            };
        }
        _captionTimer.Stop();
        _captionTimer.Interval = s_captionHold;
        _captionTimer.Start();
    }

    /// <summary>放到 <paramref name="sec"/> 秒：过了结尾卡开始的时间就淡入结尾卡（字幕收起来），往回跳了就收起来。</summary>
    private void UpdateEndCard(double sec)
    {
        bool show = _memory?.Year is { } year && _showTimeline.EndCardSec is { } start && sec >= start - 1e-3;
        if (show == _endCardShown) return;
        _endCardShown = show;
        if (show)
        {
            EndCardText.Text = YearReview.EndCard(_memory!.Year!);
            EndCardOverlay.Visibility = Visibility.Visible;
            FadeElement(EndCardOverlay, 1, s_titleFade, from: 0);
            _captionTimer?.Stop();
            FadeElement(CaptionPanel, 0, s_captionFade, collapse: true);
        }
        else FadeElement(EndCardOverlay, 0, s_titleFade, collapse: true);
    }

    /// <summary>从头放、退出时：字幕和结尾卡都收起来。</summary>
    private void HideYearOverlays()
    {
        _captionTimer?.Stop();
        _endCardShown = false;
        CaptionPanel.Visibility = EndCardOverlay.Visibility = Visibility.Collapsed;
        Motion.VisualOf(CaptionPanel).Opacity = 0;
        Motion.VisualOf(EndCardOverlay).Opacity = 0;
    }
}
