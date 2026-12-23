using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core;
using SmartPhoto.Core.Geo;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>补位置建议页上的一组：哪天、补到哪里、几张、参照哪张、相差几分钟。</summary>
public sealed class LocationSuggestGroupItem
{
    public LocationSuggestionGroup Group { get; init; } = null!;
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string ApplyText { get; init; } = "";
    public IReadOnlyList<SuggestThumbItem> Thumbs { get; init; } = [];
    /// <summary>点缩略图打开大图时可以左右切换的照片：参照 + 这一组。</summary>
    public IReadOnlyList<long> PhotoIds { get; init; } = [];
}

public sealed class SuggestThumbItem
{
    public ThumbnailKey Key { get; init; }
    public long PhotoId { get; init; }
    public bool IsReference { get; init; }
    /// <summary>最后一格上显示「+N」：这一组还有 N 张没显示出来。</summary>
    public int MoreCount { get; init; }
    public string ToolTip { get; init; } = "";
    public LocationSuggestGroupItem? Group { get; set; }
}

/// <summary>
/// 按时间补位置（式样书 docs/design/date-location.md 3.5）。结果不自动写进去：一组一组「补上」/「跳过」，或者「全部补上」。
/// 补上的记成用户改的位置（可以复原）；跳过的以后不再提示。补上和跳过都可以撤销。
/// </summary>
public sealed partial class LocationSuggestPage : UserControl
{
    private const int MaxThumbs = 9;

    private MainViewModel _vm = null!;
    private readonly ObservableCollection<LocationSuggestGroupItem> _items = [];
    private Func<Task>? _undo;
    private int _loadVersion;

    public LocationSuggestPage()
    {
        InitializeComponent();
        GroupList.ItemsSource = _items;
    }

    /// <summary>点了「← 地图」。</summary>
    public event EventHandler? BackRequested;

    /// <summary>点了一张缩略图：(这一组的照片, 这一张)。主窗口用这些照片打开大图。</summary>
    public event EventHandler<(IReadOnlyList<long> Ids, long PhotoId)>? PhotoInvoked;

    public void Initialize(MainViewModel vm, ThumbnailService thumbnails)
    {
        _vm = vm;
        SuggestThumb.Thumbnails = thumbnails;
    }

    /// <summary>每次切到这个页面时调用：重新算一遍建议。</summary>
    public void OnShown()
    {
        ResultBar.IsOpen = false;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        int version = ++_loadVersion;
        LoadingBar.Visibility = Visibility.Visible;
        try
        {
            var groups = await _vm.GetLocationSuggestionsAsync();
            if (version != _loadVersion) return;
            _items.Clear();
            foreach (var g in groups) if (MakeItem(g) is { } item) _items.Add(item);
            UpdateHeader();
        }
        catch (Exception ex)
        {
            App.LogCrash("补位置建议", ex);
        }
        finally
        {
            if (version == _loadVersion) LoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    private LocationSuggestGroupItem? MakeItem(LocationSuggestionGroup g)
    {
        var timeline = _vm.Timeline;
        // 参照照片：这一组里用得最多的那张
        long refId = g.Items.GroupBy(i => i.ReferenceId).OrderByDescending(x => x.Count()).First().Key;
        var thumbs = new List<SuggestThumbItem>();
        int refIndex = timeline.IndexOf(refId);
        string refName = refIndex >= 0 ? Path.GetFileName(timeline.Photos[refIndex].RelativePath) : "";
        if (refIndex >= 0)
            thumbs.Add(new SuggestThumbItem { Key = timeline.GetThumbnailKey(refIndex), PhotoId = refId, IsReference = true,
                ToolTip = L($"参照：{refName}（带位置）") });
        var shown = g.Items.Select(i => (i, idx: timeline.IndexOf(i.PhotoId))).Where(x => x.idx >= 0).ToList();
        if (shown.Count == 0) return null;   // 时间线快照里都没有了（刚删掉之类）
        for (int k = 0; k < shown.Count && k < MaxThumbs; k++)
        {
            var (s, idx) = shown[k];
            bool last = k == MaxThumbs - 1 && shown.Count > MaxThumbs;
            thumbs.Add(new SuggestThumbItem
            {
                Key = timeline.GetThumbnailKey(idx), PhotoId = s.PhotoId, IsReference = false,
                MoreCount = last ? shown.Count - MaxThumbs + 1 : 0,
                ToolTip = L($"{Path.GetFileName(timeline.Photos[idx].RelativePath)} · {new DateTime(s.TakenAtTicks):HH:mm} · 相差 {s.MinutesApart} 分钟"),
            });
        }

        var d = g.Day;
        var minutes = g.MinMinutes == g.MaxMinutes ? $"{g.MinMinutes}" : $"{g.MinMinutes}–{g.MaxMinutes}";
        var refText = g.Items.Select(i => i.ReferenceId).Distinct().Count() > 1 ? L($"参照 {refName} 等") : L($"参照 {refName}");
        var item = new LocationSuggestGroupItem
        {
            Group = g,
            Title = $"{LocDate.Format(d.ToDateTime(TimeOnly.MinValue), DateStyle.DateWeekday)} · {g.Place}",
            Detail = L($"{g.Items.Count:N0} 张无位置 · 前后 {minutes} 分钟内有一张在{g.Place}拍摄的照片（{refText}）"),
            ApplyText = L($"补充 {g.Items.Count:N0} 张"),
            Thumbs = thumbs,
            PhotoIds = [.. thumbs.Where(t => t.IsReference).Select(t => t.PhotoId), .. shown.Select(x => x.i.PhotoId)],
        };
        foreach (var t in thumbs) t.Group = item;
        return item;
    }

    private void UpdateHeader()
    {
        int photos = _items.Sum(i => i.Group.Items.Count);
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyAllButton.IsEnabled = photos > 0;
        ApplyAllButton.Content = photos > 0 ? L($"全部补充（{photos:N0} 张）") : L("全部补充");
        SubtitleText.Text = photos > 0
            ? L($"{photos:N0} 张无位置的照片在前后 30 分钟内有一张带位置的照片（通常为同一次外出时用手机拍摄），可使用其位置。仅修改图库，原文件不变；补充的位置可撤销。")
            : "";
    }

    // ---------------- 补上 / 跳过 ----------------

    private static LocationSuggestGroupItem? ItemOf(object sender) => (sender as FrameworkElement)?.DataContext as LocationSuggestGroupItem;

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item) return;
        try
        {
            var before = await _vm.ApplyLocationSuggestionsAsync(item.Group.Items.ToList());
            _items.Remove(item);
            UpdateHeader();
            ShowResult(L($"已为 {item.Group.Items.Count:N0} 张补充位置：{item.Group.Place}"), async () =>
            {
                await _vm.UndoDateLocationAsync(before);
                await LoadAsync();
            });
        }
        catch (Exception ex)
        {
            App.LogCrash("补上位置", ex);
        }
    }

    private async void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item) return;
        try
        {
            var ids = item.Group.Items.Select(i => i.PhotoId).ToList();
            await _vm.SkipLocationSuggestionsAsync(ids, skip: true);
            _items.Remove(item);
            UpdateHeader();
            ShowResult(L($"已跳过 {ids.Count:N0} 张（{item.Group.Place}），以后不再提示"), async () =>
            {
                await _vm.SkipLocationSuggestionsAsync(ids, skip: false);
                await LoadAsync();
            });
        }
        catch (Exception ex)
        {
            App.LogCrash("跳过补位置建议", ex);
        }
    }

    private async void ApplyAll_Click(object sender, RoutedEventArgs e)
    {
        var all = _items.SelectMany(i => i.Group.Items).ToList();
        if (all.Count == 0) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L($"是否为 {all.Count:N0} 张照片补充位置？"),
            Content = L($"{_items.Count:N0} 组建议将全部应用，每张使用前后 30 分钟内最近一张带位置照片的位置。\n\n") +
                      L("仅修改图库，原文件不变。补充的位置可在「调整位置」中还原，现在也可撤销。"),
            PrimaryButtonText = L("全部补充"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var before = await _vm.ApplyLocationSuggestionsAsync(all);
            _items.Clear();
            UpdateHeader();
            ShowResult(L($"已为 {all.Count:N0} 张补充位置"), async () =>
            {
                await _vm.UndoDateLocationAsync(before);
                await LoadAsync();
            });
        }
        catch (Exception ex)
        {
            App.LogCrash("全部补上位置", ex);
        }
    }

    // ---------------- 其它 ----------------

    private void ShowResult(string message, Func<Task> undo)
    {
        _undo = undo;
        ResultBar.Message = message;
        UndoButton.Visibility = Visibility.Visible;
        ResultBar.IsOpen = true;
    }

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        ResultBar.IsOpen = false;
        var undo = _undo;
        _undo = null;
        if (undo is null) return;
        try { await undo(); }
        catch (Exception ex) { App.LogCrash("撤销补位置", ex); }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void Thumb_Invoked(object? sender, SuggestThumbItem thumb)
    {
        if (thumb.Group is { } g) PhotoInvoked?.Invoke(this, (g.PhotoIds, thumb.PhotoId));
    }
}
