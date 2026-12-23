using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>
/// 精选回忆页（docs/design/memories.md 第 2 节）。回忆由后台算好（<see cref="MainViewModel.StoredMemories"/>），
/// 这里只负责排：为你推荐（MemoryShelf.Recommend）、分区（MemoryShelf.Sections）、最下面「不再推荐」的。
/// 回忆总共几十个，卡片直接建出来，不用虚拟化的模板。
/// </summary>
public sealed partial class MemoriesPage : UserControl
{
    private MainViewModel? _vm;
    private bool _dirty = true;
    private bool _showHidden;

    public MemoriesPage()
    {
        InitializeComponent();
    }

    /// <summary>点卡片、右键「放映」。</summary>
    public event EventHandler<StoredMemory>? PlayRequested;

    /// <summary>右键「看全部照片」。</summary>
    public event EventHandler<StoredMemory>? ShowAllRequested;

    /// <summary>右键「导出视频…」。</summary>
    public event EventHandler<StoredMemory>? ExportRequested;

    public void Initialize(MainViewModel vm)
    {
        _vm = vm;
        vm.MemoriesChanged += (_, _) => Invalidate();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Timeline)) Invalidate();             // 封面、照片还在不在
            else if (e.PropertyName == nameof(MainViewModel.MemoryStatus) && Visibility == Visibility.Visible) UpdateStatus();
        };
    }

    /// <summary>切到这一页时调。</summary>
    public void OnShown()
    {
        if (_dirty) Rebuild();
        else UpdateStatus();
    }

    private void Invalidate()
    {
        _dirty = true;
        if (Visibility == Visibility.Visible) Rebuild();
    }

    private IReadOnlyList<StoredMemory> Visible => _vm?.StoredMemories.Where(m => !m.Hidden).ToList() ?? [];

    private void Rebuild()
    {
        if (_vm is null) return;
        _dirty = false;
        var all = _vm.StoredMemories;
        SectionsHost.Children.Clear();
        HiddenHost.Children.Clear();

        var recommended = MemoryShelf.Recommend(all, DateTime.Today);
        if (recommended.Count > 0)
        {
            SectionsHost.Children.Add(Header(L("为您推荐"), top: true));
            SectionsHost.Children.Add(Grid(recommended, large: true));
        }
        bool eventsHeader = false;
        foreach (var section in MemoryShelf.Sections(all))
        {
            if (section.Year is { } year)
            {
                if (!eventsHeader) { SectionsHost.Children.Add(Header(L("事件"), top: SectionsHost.Children.Count == 0)); eventsHeader = true; }
                SectionsHost.Children.Add(SubHeader(L($"{year} 年")));
            }
            else SectionsHost.Children.Add(Header(section.Title, top: SectionsHost.Children.Count == 0));
            SectionsHost.Children.Add(Grid(section.Memories, large: false));
        }

        var hidden = all.Where(m => m.Hidden).OrderByDescending(m => m.Start).ToList();
        HiddenToggle.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HiddenToggle.Content = _showHidden ? L($"收起不再推荐的回忆（{hidden.Count}）") : L($"显示不再推荐的回忆（{hidden.Count}）");
        HiddenHost.Visibility = _showHidden && hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_showHidden && hidden.Count > 0) HiddenHost.Children.Add(Grid(hidden, large: false));
        UpdateStatus();
    }

    /// <summary>副标题和空页面：正在整理（带进度）、找不出回忆。</summary>
    private void UpdateStatus()
    {
        if (_vm is null) return;
        var status = _vm.MemoryAnalysis;
        int count = Visible.Count;
        string? progress = status.Phase switch
        {
            MemoryAnalysisPhase.Sharpness when status.Total > 0 => L($"正在挑选拍摄效果好的照片（{status.Done:N0} / {status.Total:N0}）"),
            MemoryAnalysisPhase.Clips when status.Total > 0 => L($"正在分析视频片段（{status.Done:N0} / {status.Total:N0}）"),
            MemoryAnalysisPhase.Finding => L("正在整理回忆…"),
            MemoryAnalysisPhase.Waiting => L("将在图库扫描、缩略图生成等完成后整理"),
            _ => null,
        };
        SubtitleText.Text = count > 0
            ? L($"{count:N0} 个回忆 · 在本机整理，不上传") + (progress is null ? "" : $" · {progress}")
            : "";
        EmptyPanel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count > 0) { EmptyRing.IsActive = false; return; }
        bool busy = progress is not null;
        EmptyRing.IsActive = busy;
        EmptyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = busy ? L("正在整理回忆…") : L("暂无回忆");
        EmptyDetail.Text = busy
            ? progress == L("正在整理回忆…") ? L("首次整理需要几分钟。") : progress
            : L("外出、旅行、往年今日、照片较多的月份将自动整理成回忆，并配乐播放。仅使用有拍摄时间的照片（相机、手机拍摄）。");
    }

    private void HiddenToggle_Click(object sender, RoutedEventArgs e)
    {
        _showHidden = !_showHidden;
        Rebuild();
    }

    private static TextBlock Header(string text, bool top) => new()
    {
        Text = text,
        FontSize = 20,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, top ? 16 : 28, 0, 4),
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppTextPrimaryBrush"],
    };

    private static TextBlock SubHeader(string text) => new()
    {
        Text = text,
        FontSize = 14,
        Margin = new Thickness(0, 8, 0, 2),
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppTextSecondaryBrush"],
    };

    /// <summary>一组卡片：按宽度自动排几列，保持 3:2。</summary>
    private ItemsRepeater Grid(IReadOnlyList<StoredMemory> memories, bool large)
    {
        var cards = memories.Select(m => Card(m, large)).ToList();
        return new ItemsRepeater
        {
            Layout = new UniformGridLayout
            {
                MinItemWidth = large ? 330 : 220,
                MinItemHeight = large ? 220 : 147,
                MinColumnSpacing = 12,
                MinRowSpacing = 12,
                ItemsStretch = UniformGridLayoutItemsStretch.Uniform,
            },
            ItemsSource = cards,
        };
    }

    private MemoryCard Card(StoredMemory m, bool large)
    {
        var card = new MemoryCard(m, CoverKey(m), _vm!.Thumbnails, large);
        card.Invoked += (_, _) => PlayRequested?.Invoke(this, m);
        var menu = new MenuFlyout();
        menu.Items.Add(Item(L("播放"), "", () => PlayRequested?.Invoke(this, m)));
        menu.Items.Add(Item(L("查看全部照片"), "", () => ShowAllRequested?.Invoke(this, m)));
        menu.Items.Add(Item(L("导出视频…"), "\uE714", () => ExportRequested?.Invoke(this, m)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(m.Hidden
            ? Item(L("恢复推荐"), "", () => _ = _vm.SetMemoryHiddenAsync(m.Id, false))
            : Item(L("不再推荐"), "", () => _ = _vm.SetMemoryHiddenAsync(m.Id, true)));
        card.ContextFlyout = menu;
        return card;
    }

    private static MenuFlyoutItem Item(string text, string glyph, Action click)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>封面的缩略图；封面已经不在图库里了（刚删、移进私密相册）就用这个回忆里还在的第一张。</summary>
    private ThumbnailKey? CoverKey(StoredMemory m)
    {
        var timeline = _vm!.Timeline;
        foreach (var id in m.CoverId is { } c ? m.PhotoIds.Prepend(c) : m.PhotoIds)
        {
            int i = timeline.IndexOf(id);
            if (i >= 0) return timeline.GetThumbnailKey(i);
        }
        return null;
    }
}
