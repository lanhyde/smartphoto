using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Metadata;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SmartPhoto.Imaging;

/// <summary>
/// 「存这一帧为照片」（docs/design/video-edit.md 第 9 节）：视频里这一帧按配方（转、裁、调色、滤镜）画成原尺寸的 JPEG，
/// 存在视频旁边，名字「原名_帧_0m12s.jpg」；拍摄时间 = 视频的拍摄时间 + 这一帧的位置，位置和视频一样。
/// 新照片由文件夹监视加进图库（和别的新文件一样）。
/// </summary>
public static class VideoFrameSaver
{
    private const float Quality = 0.95f;

    /// <param name="atMs">原视频上的位置（毫秒）。</param>
    /// <param name="videoTakenAt">视频的拍摄时间（本地时间）；null = 不写。</param>
    /// <param name="location">视频的位置；null = 不写。</param>
    /// <returns>新照片的完整路径。</returns>
    public static async Task<string> SaveAsync(string videoPath, EditRecipe recipe, int atMs, DateTime? videoTakenAt,
        (double Latitude, double Longitude)? location, CancellationToken ct)
    {
        var (bitmap, _, _) = await EditRenderer.RenderVideoFrameAsync(videoPath, recipe, atMs, (_, _) => 1.0, long.MaxValue, ct).ConfigureAwait(false);
        byte[] jpeg;
        int w, h;
        using (bitmap)
        {
            w = bitmap.PixelWidth;
            h = bitmap.PixelHeight;
            using var mem = new InMemoryRandomAccessStream();
            var props = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(Quality, Windows.Foundation.PropertyType.Single) },
            };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, mem, props).AsTask(ct);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync().AsTask(ct);
            jpeg = new byte[mem.Size];
            mem.Seek(0);
            await mem.AsStreamForRead().ReadExactlyAsync(jpeg, ct).ConfigureAwait(false);
        }

        // EXIF：新建一块，写上大小、拍摄时间、位置
        if (ExifBlock.Patch(ExifBlock.Empty(), w, h) is { } tiff)
        {
            var overrides = new ExifOverrides(
                TakenAt: videoTakenAt is { } t ? VideoFramePhoto.TakenAt(t, atMs) : null,
                Location: location);
            if (overrides.HasChanges && ExifBlock.ApplyOverrides(tiff, overrides) is { } withDate) tiff = withDate;
            jpeg = ExifBlock.InsertIntoJpeg(jpeg, tiff);
        }

        string dir = Path.GetDirectoryName(Path.GetFullPath(videoPath))!;
        string name = VideoFramePhoto.FileName(Path.GetFileName(videoPath), atMs, n => File.Exists(Path.Combine(dir, n)));
        string path = Path.Combine(dir, name);
        string tmp = path + ".tmp";
        await File.WriteAllBytesAsync(tmp, jpeg, ct).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: false);
        return path;
    }
}
