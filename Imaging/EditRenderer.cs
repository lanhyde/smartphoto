using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using SmartPhoto.Core.Editing;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Imaging;

/// <summary>
/// 离屏渲染编辑后的照片（缩略图、大图、导出共用），结果是 SoftwareBitmap（Bgra8 预乘、sRGB）。
///
/// 解码尺寸按"最终要多大"倒推：比如裁掉了一大半、只要屏幕大小，就只解码到让裁剪区域够屏幕用的尺寸，
/// 不会先解原图再缩。拉直会放大画面，解码时把放大倍数也算进去，保证清晰。
/// GPU 纹理有尺寸上限（一般 16384），超过的按比例缩小（导出 1 亿像素级别的全景图时才会碰到）。
/// Win2D 的共享设备是多线程安全的，缩略图的多个工作线程可以同时渲染。
/// </summary>
internal static class EditRenderer
{
    /// <param name="scaleFor">给出编辑后原尺寸的宽高，返回要的缩放比例（≤1）。</param>
    /// <param name="sourcePath">原图文件路径：配方有修补、上色时用来找补丁和颜色图的缓存（docs/design/retouch.md、colorize.md）；null 时不补、不上色。</param>
    /// <returns>渲染结果，以及编辑后画面在原分辨率下的尺寸。</returns>
    public static Task<(SoftwareBitmap Bitmap, uint FullWidth, uint FullHeight)> RenderAsync(
        BitmapDecoder decoder, EditRecipe recipe, Func<double, double, double> scaleFor, long maxPixels, CancellationToken ct,
        string? sourcePath = null)
    {
        var (ow, oh) = WicDecoding.OrientedSize(decoder);
        return RenderCoreAsync(ow, oh, s => WicDecoding.DecodeScaledAsync(decoder, s, ct), recipe, scaleFor, maxPixels, ct,
            recipe.KeyFrameMs is null ? sourcePath : null);
    }

    /// <summary>
    /// 实况照片选了视频帧当主照片：源图换成视频在 recipe.KeyFrameMs 处的一帧（"原尺寸" = 视频的显示尺寸），
    /// 后面的裁剪/调节/滤镜完全一样。
    /// </summary>
    public static async Task<(SoftwareBitmap Bitmap, uint FullWidth, uint FullHeight)> RenderKeyFrameAsync(
        string videoPath, EditRecipe recipe, Func<double, double, double> scaleFor, long maxPixels, CancellationToken ct)
    {
        var (vw, vh, _) = await VideoFrames.GetInfoAsync(videoPath, ct);
        int at = recipe.SourceKeyFrameMs ?? 0;
        return await RenderCoreAsync((uint)vw, (uint)vh,
            s => VideoFrames.GetFrameAsync(videoPath, at, (int)Math.Round(vw * s), (int)Math.Round(vh * s), ct),
            recipe, scaleFor, maxPixels, ct);
    }

    /// <summary>
    /// 视频的一帧按配方渲染（docs/design/video-edit.md）：缩略图用剪后第一帧（第 8 节），存这一帧为照片用当前那一帧（第 9 节）。
    /// 视频上没有意义的几项（实况主照片、实况效果、修补）不管。"原尺寸" = 视频的显示尺寸。
    /// </summary>
    public static async Task<(SoftwareBitmap Bitmap, uint FullWidth, uint FullHeight)> RenderVideoFrameAsync(
        string videoPath, EditRecipe recipe, int atMs, Func<double, double, double> scaleFor, long maxPixels, CancellationToken ct)
    {
        var (vw, vh, _) = await VideoFrames.GetInfoAsync(videoPath, ct);
        return await RenderCoreAsync((uint)vw, (uint)vh,
            s => VideoFrames.GetFrameAsync(videoPath, Math.Max(0, atMs), (int)Math.Round(vw * s), (int)Math.Round(vh * s), ct),
            recipe.ForVideo(), scaleFor, maxPixels, ct);
    }

    /// <summary>
    /// 按配方选源图并渲染：长曝光并且叠得出来，就用叠好的图（docs/design/live-effects.md 第 7 节）；
    /// 选了视频帧、并且视频还在，就用视频帧；否则用原照片（视频被删了也照样能显示，只是回到原照片，配方保留）。
    /// </summary>
    public static async Task<(SoftwareBitmap Bitmap, uint FullWidth, uint FullHeight)> RenderSourceAsync(
        string photoPath, string? liveVideoPath, EditRecipe recipe, Func<double, double, double> scaleFor, long maxPixels, CancellationToken ct)
    {
        if (await LongExposureSourceAsync(recipe, liveVideoPath, ct).ConfigureAwait(false) is { } le)
            photoPath = le;
        else if (recipe.SourceKeyFrameMs is not null && VideoFrames.Exists(liveVideoPath))
            return await RenderKeyFrameAsync(liveVideoPath!, recipe, scaleFor, maxPixels, ct).ConfigureAwait(false);
        var bytes = await File.ReadAllBytesAsync(photoPath, ct).ConfigureAwait(false);
        var decoder = await WicDecoding.OpenAsync(bytes, ct).ConfigureAwait(false);
        return await RenderAsync(decoder, recipe with { KeyFrameMs = null }, scaleFor, maxPixels, ct, photoPath).ConfigureAwait(false);
    }

    /// <summary>
    /// 长曝光的源图（叠好的 PNG，缓存里没有就叠）：不是长曝光、视频不在、叠不出来返回 null（照常用原照片）。
    /// 修补照样套：PNG 当原图，补丁缓存按它的路径存。
    /// </summary>
    public static async Task<string?> LongExposureSourceAsync(EditRecipe? recipe, string? liveVideoPath, CancellationToken ct)
    {
        if (recipe?.LiveEffect != LiveEffect.LongExposure || !VideoFrames.Exists(liveVideoPath)) return null;
        return await LiveEffectCache.LongExposureAsync(liveVideoPath!, ct).ConfigureAwait(false);
    }

    private static async Task<(SoftwareBitmap Bitmap, uint FullWidth, uint FullHeight)> RenderCoreAsync(
        uint ow, uint oh, Func<double, Task<SoftwareBitmap>> decode, EditRecipe recipe,
        Func<double, double, double> scaleFor, long maxPixels, CancellationToken ct, string? retouchPath = null)
    {
        var full = EditPipeline.OutputSize(ow, oh, recipe.Geometry, applyCrop: true);
        uint fullW = (uint)Math.Max(1, Math.Round(full.Width)), fullH = (uint)Math.Max(1, Math.Round(full.Height));

        var device = CanvasDevice.GetSharedDevice();
        int maxTex = device.MaximumBitmapSizeInPixels;

        double scale = Math.Min(1.0, scaleFor(full.Width, full.Height));
        double outPixels = full.Width * scale * full.Height * scale;
        if (outPixels > maxPixels) scale *= Math.Sqrt(maxPixels / outPixels) * 0.999;
        scale = Math.Min(scale, (maxTex - 1) / Math.Max(full.Width, full.Height));

        // 拉直放大了画面：源图要解得更大一点才不糊
        var frame = EditPipeline.FrameSize(ow, oh, recipe.Geometry);
        double zoom = EditPipeline.StraightenZoom(frame.Width, frame.Height, recipe.Geometry.Straighten);
        double decodeScale = Math.Min(1.0, scale * zoom);
        decodeScale = Math.Min(decodeScale, (maxTex - 1) / (double)Math.Max(ow, oh));

        using var decoded = await decode(decodeScale);
        ct.ThrowIfCancellationRequested();
        // 修补在最前面：在原图上贴补丁，再裁剪、调节、滤镜（docs/design/retouch.md 第 1 节第 5 条）
        var source = retouchPath is not null && !recipe.Retouch.IsIdentity
            ? await RetouchService.ApplyAsync(decoded, ow, oh, decode, retouchPath, recipe.Retouch, ct)
            : decoded;
        using var _ = ReferenceEquals(source, decoded) ? null : source;
        // 上色在修补之后、裁剪之前（docs/design/colorize.md 第 5.3 节）：模型看的是修补过的整张
        var colored = retouchPath is not null && !recipe.Colorize.IsIdentity && recipe.LiveEffect != LiveEffect.LongExposure
            ? await ColorizeService.ApplyAsync(source, ow, oh, decode, retouchPath, recipe, ct)
            : source;
        using var __ = ReferenceEquals(colored, source) ? null : colored;
        source = colored;
        // 实际解出来的尺寸可能有取整误差，几何按实际尺寸算
        double srcW = source.PixelWidth, srcH = source.PixelHeight;
        double geoScale = scale * ow / srcW;

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var bmp = Render(device, source, srcW, srcH, recipe, geoScale);
                return (bmp, fullW, fullH);
            }
            catch (Exception ex) when (attempt == 0 && device.IsDeviceLost(ex.HResult))
            {
                // 显卡驱动重置、睡眠唤醒等：共享设备丢了，拿一个新的重试一次
                device.RaiseDeviceLost();
                device = CanvasDevice.GetSharedDevice();
            }
        }
    }

    private static SoftwareBitmap Render(CanvasDevice device, SoftwareBitmap source, double srcW, double srcH,
        EditRecipe recipe, double geoScale)
    {
        using var input = EditPipeline.ToCanvasBitmap(device, source);
        var effect = EditPipeline.Build(input, srcW, srcH, recipe, applyCrop: true, geoScale, out var size);
        try
        {
            int w = (int)size.Width, h = (int)size.Height;
            using var target = new CanvasRenderTarget(device, w, h, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(Microsoft.UI.Colors.Transparent);
                ds.DrawImage(effect);
            }
            var bytes = target.GetPixelBytes();
            return SoftwareBitmap.CreateCopyFromBuffer(bytes.AsBuffer(), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            (effect as IDisposable)?.Dispose();
        }
    }

    /// <summary>渲染到能装进 maxWidth × maxHeight 的尺寸（大图查看用，对应 WicDecoding.DecodeToFitAsync）。</summary>
    public static Task<(SoftwareBitmap Bitmap, uint FullWidth, uint FullHeight)> RenderToFitAsync(
        string path, string? liveVideoPath, EditRecipe recipe, double maxWidth, double maxHeight, long maxPixels, CancellationToken ct) =>
        RenderSourceAsync(path, liveVideoPath, recipe, (w, h) => Math.Min(maxWidth / w, maxHeight / h), maxPixels, ct);
}
