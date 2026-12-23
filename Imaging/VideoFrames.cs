using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Metadata;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

namespace SmartPhoto.Imaging;

/// <summary>
/// 从视频里取帧，用 Media Foundation（MediaComposition），竖拍视频已经转正。
///
/// 2026-11-27 实测：
///  - 没用系统的文件缩略图（StorageFile.GetThumbnailAsync）：这台机器上 MOV 只返回文件图标。
///  - 每帧约 0.3–0.9 秒（机械硬盘，含打开文件）；一次要多帧用 GetThumbnailsAsync，10 帧约 1 秒。
///  - 宽高传 0（原尺寸）时，竖拍 4K HEVC（2160×3840）转正有 bug：下面 44% 是纯绿色；
///    指定较小的尺寸（1080×1920）就正常。实况视频最大 1440×1920，没问题。
///  - 指定的宽高比例和视频不一致时会加黑边（不会拉伸），所以必须按 moov 里读到的显示宽高来要。
/// </summary>
public static class VideoFrames
{
    /// <summary>取帧时长边的上限：避开上面 4K 的 bug（实况视频本身不超过这个尺寸）。</summary>
    public const int MaxLongSide = 1920;

    /// <summary>
    /// 视频画面的显示尺寸（已按旋转转正），长边不超过 <see cref="MaxLongSide"/>，以及时长。
    /// 读不到 moov 时退回 MediaClip 的编码尺寸（可能没转正）。
    /// </summary>
    public static async Task<(int Width, int Height, TimeSpan Duration)> GetInfoAsync(string path, CancellationToken ct)
    {
        int w = 0, h = 0;
        TimeSpan duration = TimeSpan.Zero;
        if (QuickTimeMetadata.TryRead(path) is { } info)
        {
            w = info.Width ?? 0;
            h = info.Height ?? 0;
            if (info.DurationMs is { } d) duration = TimeSpan.FromMilliseconds(d);
        }
        if (w <= 0 || h <= 0 || duration <= TimeSpan.Zero)
        {
            var clip = await OpenClipAsync(path, ct);
            var props = clip.GetVideoEncodingProperties();
            if (w <= 0 || h <= 0) { w = (int)props.Width; h = (int)props.Height; }
            if (duration <= TimeSpan.Zero) duration = clip.OriginalDuration;
        }
        double s = Math.Min(1.0, (double)MaxLongSide / Math.Max(w, h));
        return ((int)Math.Round(w * s), (int)Math.Round(h * s), duration);
    }

    private static async Task<MediaClip> OpenClipAsync(string path, CancellationToken ct)
    {
        var file = await StorageFile.GetFileFromPathAsync(path).AsTask(ct);
        return await MediaClip.CreateFromFileAsync(file).AsTask(ct);
    }

    /// <summary>
    /// 缩略图用：取靠近开头的一帧（第 0.5 秒左右，短视频取 1/4 处；开头一帧经常是黑的），短边约 shortSide（不放大）。
    /// 系统解不了这个视频时（比如缺 HEVC 扩展）抛异常。
    /// </summary>
    public static async Task<BitmapDecoder> OpenFrameAsync(string path, int shortSide, CancellationToken ct)
    {
        // 显示宽高（已按旋转矩阵转正）；读不到时退回原尺寸
        uint w = 0, h = 0;
        if (QuickTimeMetadata.TryRead(path) is { Width: > 0 and var dw, Height: > 0 and var dh })
        {
            double scale = Math.Min(1.0, (double)shortSide / Math.Min(dw, dh));
            w = (uint)Math.Max(2, Math.Round(dw * scale));
            h = (uint)Math.Max(2, Math.Round(dh * scale));
        }

        var clip = await OpenClipAsync(path, ct);
        var composition = new MediaComposition();
        composition.Clips.Add(clip);

        var at = TimeSpan.FromMilliseconds(Math.Min(500, clip.OriginalDuration.TotalMilliseconds / 4));
        // NearestKeyFrame 不用从关键帧往后解，快得多
        var image = await composition.GetThumbnailAsync(at, (int)w, (int)h, VideoFramePrecision.NearestKeyFrame).AsTask(ct);
        // image 的生命周期跟着 decoder（decoder 内部持有引用），这里不能 Dispose
        return await BitmapDecoder.CreateAsync(image).AsTask(ct);
    }

    /// <summary>
    /// 精确取第 atMs 毫秒的那一帧，输出 width × height（要和视频的显示宽高比一致，见类说明）。
    /// 结果是 Bgra8 预乘的位图。超出时长时取最后一帧。
    /// </summary>
    public static async Task<SoftwareBitmap> GetFrameAsync(string path, int atMs, int width, int height, CancellationToken ct)
    {
        var clip = await OpenClipAsync(path, ct);
        var composition = new MediaComposition();
        composition.Clips.Add(clip);
        var at = ClampTime(atMs, clip.OriginalDuration);
        using var image = await composition.GetThumbnailAsync(at, Math.Max(2, width), Math.Max(2, height), VideoFramePrecision.NearestFrame).AsTask(ct);
        var decoder = await BitmapDecoder.CreateAsync(image).AsTask(ct);
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(ct);
    }

    /// <summary>一次取多帧（编辑器的胶片条），比逐帧取快得多。</summary>
    public static async Task<SoftwareBitmap[]> GetFramesAsync(string path, TimeSpan[] times, int width, int height, CancellationToken ct)
    {
        var clip = await OpenClipAsync(path, ct);
        var composition = new MediaComposition();
        composition.Clips.Add(clip);
        var clamped = Array.ConvertAll(times, t => ClampTime((int)t.TotalMilliseconds, clip.OriginalDuration));
        var images = await composition.GetThumbnailsAsync(clamped, Math.Max(2, width), Math.Max(2, height), VideoFramePrecision.NearestFrame).AsTask(ct);
        var result = new SoftwareBitmap[images.Count];
        for (int i = 0; i < images.Count; i++)
        {
            using var image = images[i];
            var decoder = await BitmapDecoder.CreateAsync(image).AsTask(ct);
            result[i] = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(ct);
        }
        return result;
    }

    /// <summary>不能超出时长（最后一帧往前留 1 毫秒），也不能是负数。</summary>
    private static TimeSpan ClampTime(int ms, TimeSpan duration)
    {
        double max = Math.Max(0, duration.TotalMilliseconds - 1);
        return TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, max));
    }

    public static bool Exists(string? path) => !string.IsNullOrEmpty(path) && File.Exists(path);
}
