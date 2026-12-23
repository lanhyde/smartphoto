using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Core.Timeline;
using Windows.Storage.Streams;

namespace SmartPhoto.Controls.Timeline;

/// <summary>时间线各个部件共享的东西：当前模型、缩略图服务、内存缓存。</summary>
internal sealed class TimelineContext(ThumbnailService thumbnails, ThumbnailMemoryCache memory)
{
    public ThumbnailService Thumbnails { get; } = thumbnails;
    public ThumbnailMemoryCache Memory { get; } = memory;
    public TimelineModel? Model { get; set; }

    /// <summary>实况照片悬停播放（没有提供实况视频查询时为 null）。</summary>
    public LiveHoverPlayer? LiveHover { get; set; }

    /// <summary>每次清空缩略图缓存时加一；格子发现代数变了就会重新加载。</summary>
    public int Generation { get; set; }

    /// <summary>格子被点击：(照片快照, 照片下标, 格子元素)。</summary>
    public Action<TimelineIndex, int, Microsoft.UI.Xaml.FrameworkElement>? PhotoInvoked { get; set; }

    /// <summary>多选模式：点格子是勾选 / 取消，不打开大图。</summary>
    public bool IsSelecting { get; set; }

    /// <summary>格子上标「精选」的照片（回忆的「看全部照片」）；null = 不标。</summary>
    public IReadOnlySet<long>? Highlighted { get; set; }

    /// <summary>选中的照片 id。</summary>
    public HashSet<long> Selected { get; } = new();

    /// <summary>选中的照片变了（格子被点了）。</summary>
    public Action? SelectionChanged { get; set; }

    /// <summary>
    /// 从格子拖出去（docs/design/drag-out.md）：(要拖的照片 id, 拖动事件)。null 或者返回 false 时不能拖。
    /// </summary>
    public Func<IReadOnlyList<long>, Microsoft.UI.Xaml.DragStartingEventArgs, bool>? DragOut { get; set; }

    /// <summary>
    /// 给一个格子加载缩略图：内存缓存 → 磁盘缓存/生成 → 按格子大小解码。
    /// 解码尺寸设成格子大小（逻辑像素），年视图的小格子不会占用大位图的内存。
    /// </summary>
    public async Task LoadAsync(Image image, TimelineIndex index, int photoIndex, double cellSize, CancellationToken ct)
    {
        try
        {
            var key = index.GetThumbnailKey(photoIndex);
            var bytes = Memory.TryGet(key);
            if (bytes is null)
            {
                // 网盘「仅在线」的照片：只用以前做好的缩略图，不现做（读原图会把它整个下载下来）
                if (index.Photos[photoIndex].IsOnlineOnly && !File.Exists(Thumbnails.GetCachePath(key))) return;
                var path = await Thumbnails.RequestAsync(key, ct);
                if (path is null || ct.IsCancellationRequested) return;
                bytes = await File.ReadAllBytesAsync(path, ct);
                if (ct.IsCancellationRequested) return;
                Memory.Add(key, bytes);
            }

            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
            // UniformToFill 正方形格子：短边要铺满格子
            int px = (int)Math.Ceiling(cellSize);
            var aspect = index.Photos[photoIndex].DisplayAspect;
            if (aspect is >= 1) bitmap.DecodePixelHeight = px;
            else if (aspect is not null) bitmap.DecodePixelWidth = px;

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            if (!ct.IsCancellationRequested) image.Source = bitmap;
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // 缓存文件刚被清掉、文件损坏之类：留空白格子
        }
    }
}
