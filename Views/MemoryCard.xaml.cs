using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;
using Windows.Storage.Streams;
using Windows.System;

namespace SmartPhoto.Views;

/// <summary>
/// 回忆页上的一张卡片。点一下（或回车、空格）= <see cref="Invoked"/>；右键菜单由页面设（<c>ContextFlyout</c>）。
/// 封面用缩略图服务（短边 360 左右，大卡片也够用）。
/// </summary>
public sealed partial class MemoryCard : UserControl
{
    private readonly ThumbnailKey? _cover;
    private readonly ThumbnailService _thumbnails;
    private readonly int _decodeHeight;
    private bool _loading;

    public MemoryCard(StoredMemory memory, ThumbnailKey? cover, ThumbnailService thumbnails, bool large)
    {
        InitializeComponent();
        Memory = memory;
        var (main, detail) = MemoryShelf.CardText(memory);
        MainText.Text = main;
        MainText.FontSize = large ? 22 : 16;
        DetailText.Text = detail;
        AutomationProperties.SetName(this, L($"{memory.Title}，{memory.PhotoIds.Count} 张"));
        _cover = cover;
        _thumbnails = thumbnails;
        _decodeHeight = large ? 360 : 240;
        // 只加载一次、不在 Unloaded 时取消：ItemsRepeater 量第一张卡片的大小时会把它装上、卸下、再装上，
        // Loaded / Unloaded 的顺序还不一定，取消了就再也加载不上（每组第一张没封面）。封面就几十张，加载完也不贵
        Loaded += (_, _) => Load();
        KeyDown += (_, e) =>
        {
            if (e.Key is VirtualKey.Enter or VirtualKey.Space) { e.Handled = true; Invoked?.Invoke(this, EventArgs.Empty); }
        };
    }

    private void Load()
    {
        if (_loading || _cover is not { } key) return;
        _loading = true;
        _ = LoadAsync(key, _thumbnails, _decodeHeight, CancellationToken.None);
    }

    public StoredMemory Memory { get; }

    public event EventHandler? Invoked;

    private void Root_Tapped(object sender, TappedRoutedEventArgs e) => Invoked?.Invoke(this, EventArgs.Empty);

    private void Root_PointerEntered(object sender, PointerRoutedEventArgs e) => HoverOverlay.Opacity = 1;

    private void Root_PointerExited(object sender, PointerRoutedEventArgs e) => HoverOverlay.Opacity = 0;

    private async Task LoadAsync(ThumbnailKey key, ThumbnailService thumbnails, int decodeHeight, CancellationToken ct)
    {
        try
        {
            var path = await thumbnails.RequestAsync(key, ct);
            if (path is null || ct.IsCancellationRequested) return;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (ct.IsCancellationRequested) return;
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelHeight = decodeHeight };
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            if (!ct.IsCancellationRequested) Cover.Source = bitmap;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }   // 文件刚被删、缓存被清：留空白
    }
}
