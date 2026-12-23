using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.ViewModels;
using Windows.Storage.Streams;

namespace SmartPhoto.Views;

/// <summary>重复项页面上的一张照片。列表是虚拟化的：<see cref="Item"/> 换了就取消旧的缩略图加载、加载新的。</summary>
public sealed partial class DuplicateCard : UserControl
{
    private CancellationTokenSource? _loadCts;
    private DuplicateMemberItem? _subscribed;

    public DuplicateCard()
    {
        InitializeComponent();
        Unloaded += (_, _) => { Unsubscribe(); _loadCts?.Cancel(); };
        Loaded += (_, _) => { if (Item is { } item && _subscribed is null) Show(item); };
    }

    /// <summary>缩略图服务（重复项页面初始化时设置）。</summary>
    internal static ThumbnailService? Thumbnails { get; set; }

    /// <summary>点了缩略图（打开大图）。</summary>
    public event EventHandler<DuplicateMemberItem>? Invoked;

    public DuplicateMemberItem? Item
    {
        get => (DuplicateMemberItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(DuplicateMemberItem), typeof(DuplicateCard),
        new PropertyMetadata(null, (d, e) => ((DuplicateCard)d).OnItemChanged(e.NewValue as DuplicateMemberItem)));

    private void OnItemChanged(DuplicateMemberItem? item)
    {
        Unsubscribe();
        _loadCts?.Cancel();
        Thumb.Source = null;
        if (item is not null) Show(item);
    }

    private void Show(DuplicateMemberItem item)
    {
        _subscribed = item;
        item.PropertyChanged += Item_PropertyChanged;
        Line1.Text = item.Line1;
        Line2.Text = item.Line2;
        ToolTipService.SetToolTip(Line1, item.FullPath);
        UpdateState();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _ = LoadAsync(item, cts.Token);
    }

    private void Unsubscribe()
    {
        if (_subscribed is not null) _subscribed.PropertyChanged -= Item_PropertyChanged;
        _subscribed = null;
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e) => UpdateState();

    private void UpdateState()
    {
        if (_subscribed is not { } item) return;
        Check.IsChecked = item.IsChecked;
        KeepBadge.Visibility = item.IsKeep ? Visibility.Visible : Visibility.Collapsed;
        Dim.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if (_subscribed is { } item) item.IsChecked = Check.IsChecked == true;
    }

    private void Thumb_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (_subscribed is { } item) Invoked?.Invoke(this, item);
    }

    private async Task LoadAsync(DuplicateMemberItem item, CancellationToken ct)
    {
        if (Thumbnails is null) return;
        try
        {
            var path = await Thumbnails.RequestAsync(item.Photo.ThumbnailKey, ct);
            if (path is null || ct.IsCancellationRequested) return;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (ct.IsCancellationRequested) return;
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
            // 正方形格子、UniformToFill：短边铺满 160
            if (item.Photo.Width is int w && item.Photo.Height is int h && w > 0 && h > 0)
            {
                if (w >= h) bitmap.DecodePixelHeight = 160; else bitmap.DecodePixelWidth = 160;
            }
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            if (!ct.IsCancellationRequested && _subscribed == item) Thumb.Source = bitmap;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }   // 文件刚被删、缓存被清：留空白
    }
}
