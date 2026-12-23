using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SmartPhoto.Core.Timeline;
using Windows.Foundation;

namespace SmartPhoto.Controls.Timeline;

/// <summary>年视图里的一年：照片下标范围 + 封面。</summary>
internal sealed class YearCard
{
    public required TimelineIndex Index { get; init; }
    public required int Year { get; init; }
    /// <summary>这一年第一张照片的下标（通常是最新一张）。</summary>
    public required int FirstIndex { get; init; }
    public required int Count { get; init; }
    public required int Videos { get; init; }
    public required int CoverIndex { get; init; }

    /// <summary>「葛飾区 · 中央区 · 115 张照片、3 个视频」：这一年照片最多的两个地方 + 张数。</summary>
    public string Summary => GroupHeaderView.WithPlaces(Index.TopPlaces(FirstIndex, Count, 2),
                                                         GroupHeaderView.FormatCount(Count - Videos, Videos), " · ");

    /// <summary>按年切分（<see cref="TimelineIndex.DateAt"/> 的年份）。照片已按这个日期排好，同一年的连在一起。</summary>
    public static List<YearCard> Build(TimelineIndex index)
    {
        var list = new List<YearCard>();
        var photos = index.Photos;
        int start = 0;
        while (start < photos.Count)
        {
            int year = index.DateAt(start).Year;
            int end = start, videos = 0;
            while (end < photos.Count && index.DateAt(end).Year == year)
            {
                if (photos[end].IsVideo) videos++;
                end++;
            }
            list.Add(new YearCard
            {
                Index = index,
                Year = year,
                FirstIndex = start,
                Count = end - start,
                Videos = videos,
                CoverIndex = PickCover(index, start, end),
            });
            start = end;
        }
        return list;
    }

    /// <summary>
    /// 代表照片：优先收藏过的照片，其次这一年中间那张（比年底最后一张更能代表这一年）；
    /// 都尽量避开视频（视频的缩略图是第一帧，经常是黑的）。
    /// </summary>
    private static int PickCover(TimelineIndex index, int start, int end)
    {
        var photos = index.Photos;
        for (int i = start; i < end; i++)
            if (photos[i].IsFavorite && !photos[i].IsVideo) return i;
        int mid = start + (end - start) / 2;
        for (int d = 0; d < end - start; d++)
        {
            int a = mid + d, b = mid - d;
            if (a < end && !photos[a].IsVideo) return a;
            if (b >= start && !photos[b].IsVideo) return b;
        }
        return start;
    }
}

/// <summary>年卡片的元素工厂（卡片很少，简单复用即可）。</summary>
internal sealed partial class YearCardFactory(TimelineContext ctx, Action<YearCard> invoked) : IElementFactory
{
    private readonly Stack<YearCardView> _pool = new();

    public UIElement GetElement(ElementFactoryGetArgs args)
    {
        var v = _pool.Count > 0 ? _pool.Pop() : new YearCardView(invoked);
        v.Bind(ctx, (YearCard)args.Data);
        return v;
    }

    public void RecycleElement(ElementFactoryRecycleArgs args)
    {
        if (args.Element is YearCardView v)
        {
            v.Release();
            _pool.Push(v);
        }
    }
}

/// <summary>
/// 一张年卡片：圆角 16px，封面铺满，下方渐变上写「2026」32px 粗体 + 一行摘要。
/// 悬停亮 8%，点击进入这一年的「月」视图。
/// </summary>
internal sealed partial class YearCardView : Grid
{
    // Stretch 对齐：竖图封面也要铺满卡片（Center 对齐时图片按自身大小显示，填不满）
    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly TextBlock _year = new() { FontSize = 32, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
    private readonly TextBlock _summary = new() { FontSize = 13, Opacity = 0.9, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _hover = new() { Opacity = 0, IsHitTestVisible = false, Background = new SolidColorBrush(Microsoft.UI.Colors.White) };
    private CancellationTokenSource? _cts;
    private YearCard? _card;
    private long _coverId = -1;
    private int _generation = -1;

    public YearCardView(Action<YearCard> invoked)
    {
        CornerRadius = new CornerRadius(16);
        Background = (Brush)Application.Current.Resources["ControlAltFillColorSecondaryBrush"];
        Children.Add(_image);

        var fade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        fade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 0 });
        fade.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0x99, 0, 0, 0), Offset = 1 });
        var caption = new StackPanel { Padding = new Thickness(20, 28, 20, 18) };
        caption.Children.Add(_year);
        caption.Children.Add(_summary);
        Children.Add(new Border { VerticalAlignment = VerticalAlignment.Bottom, Background = fade, Child = caption, IsHitTestVisible = false });
        Children.Add(_hover);

        PointerEntered += (_, _) => _hover.Opacity = 0.08;
        PointerExited += (_, _) => _hover.Opacity = 0;
        PointerCanceled += (_, _) => _hover.Opacity = 0;
        Tapped += (_, e) =>
        {
            if (_card is null) return;
            e.Handled = true;
            invoked(_card);
        };
    }

    public void Bind(TimelineContext ctx, YearCard card)
    {
        _card = card;
        _year.Text = card.Year.ToString();
        _summary.Text = card.Summary;
        AutomationProperties.SetName(this, L($"{card.Year}年，{card.Summary}"));

        long coverId = card.Index.Photos[card.CoverIndex].Id;
        if (coverId == _coverId && _generation == ctx.Generation && (_image.Source is not null || _cts is not null)) return;

        CancelLoad();
        _image.Source = null;
        _coverId = coverId;
        _generation = ctx.Generation;
        var cts = new CancellationTokenSource();
        _cts = cts;
        // 卡片宽度随窗口拉伸（最小 320），按 480 解码，宽一点的窗口也不糊
        _ = LoadAsync(ctx, card, cts);
    }

    private async System.Threading.Tasks.Task LoadAsync(TimelineContext ctx, YearCard card, CancellationTokenSource cts)
    {
        await ctx.LoadAsync(_image, card.Index, card.CoverIndex, 480, cts.Token);
        if (_cts == cts)
        {
            _cts = null;
            cts.Dispose();
        }
    }

    public void Release()
    {
        CancelLoad();
        _card = null;
    }

    private void CancelLoad()
    {
        var cts = _cts;
        if (cts is null) return;
        _cts = null;
        cts.Cancel();
        cts.Dispose();
    }
}
