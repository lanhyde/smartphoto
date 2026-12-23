using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.ViewModels;
using Windows.Storage.Streams;

namespace SmartPhoto.Views;

/// <summary>补位置建议页上的一张缩略图。列表是虚拟化的：<see cref="Item"/> 换了就取消旧的加载。</summary>
public sealed partial class SuggestThumb : UserControl
{
    private CancellationTokenSource? _loadCts;

    public SuggestThumb()
    {
        InitializeComponent();
        Unloaded += (_, _) => _loadCts?.Cancel();
        Loaded += (_, _) => { if (Item is { } item && Thumb.Source is null) Show(item); };
    }

    internal static ThumbnailService? Thumbnails { get; set; }

    public event EventHandler<SuggestThumbItem>? Invoked;

    public SuggestThumbItem? Item
    {
        get => (SuggestThumbItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(SuggestThumbItem), typeof(SuggestThumb),
        new PropertyMetadata(null, (d, e) => ((SuggestThumb)d).OnItemChanged(e.NewValue as SuggestThumbItem)));

    private void OnItemChanged(SuggestThumbItem? item)
    {
        _loadCts?.Cancel();
        Thumb.Source = null;
        if (item is not null) Show(item);
    }

    private void Show(SuggestThumbItem item)
    {
        RefBadge.Visibility = item.IsReference ? Visibility.Visible : Visibility.Collapsed;
        MoreOverlay.Visibility = item.MoreCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreText.Text = item.MoreCount > 0 ? string.Create(Loc.Culture, $"+{item.MoreCount:N0}") : "";
        ToolTipService.SetToolTip(this, item.ToolTip);
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        _ = LoadAsync(item, cts.Token);
    }

    private void Thumb_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (Item is { } item) Invoked?.Invoke(this, item);
    }

    private async Task LoadAsync(SuggestThumbItem item, CancellationToken ct)
    {
        if (Thumbnails is null) return;
        try
        {
            var path = await Thumbnails.RequestAsync(item.Key, ct);
            if (path is null || ct.IsCancellationRequested) return;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (ct.IsCancellationRequested) return;
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelHeight = 96 };
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            if (!ct.IsCancellationRequested && Item == item) Thumb.Source = bitmap;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }   // 文件刚被删、缓存被清：留空白
    }
}
