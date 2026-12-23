using System;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Editing;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Imaging;

/// <summary>
/// 大图和对比视图共用的解码：没编辑过的用 <see cref="WicDecoding.DecodeToFitAsync"/>，编辑过的按配方渲染
/// （<see cref="EditRenderer.RenderToFitAsync"/>）。都在后台线程上做，返回位图和原图（转正后）的像素尺寸。
/// </summary>
internal static class PhotoDecode
{
    /// <summary>屏幕尺寸那一级的总像素上限。</summary>
    public const long ScreenMaxPixels = 40_000_000;

    /// <summary>放大以后补解码原图的总像素上限（约 256 MB 的 BGRA 位图）。</summary>
    public const long FullMaxPixels = 64_000_000;

    /// <param name="liveVideo">配方选了视频帧当主照片时找实况视频（查数据库，在后台线程上调用）；可以为 null。</param>
    public static Task<(SoftwareBitmap Bitmap, uint OrigW, uint OrigH)> ToFitAsync(string path, EditRecipe? recipe,
        Func<string?>? liveVideo, double boxW, double boxH, long maxPixels, CancellationToken ct) =>
        Task.Run(async () =>
        {
            if (recipe is null)
            {
                var (bmp, ow, oh) = await WicDecoding.DecodeToFitAsync(path, boxW, boxH, maxPixels, ct).ConfigureAwait(false);
                return (bmp, ow, oh);
            }
            var live = recipe.UsesLiveVideo ? liveVideo?.Invoke() : null;
            var (eb, ew, eh) = await EditRenderer.RenderToFitAsync(path, live, recipe, boxW, boxH, maxPixels, ct).ConfigureAwait(false);
            return (eb, ew, eh);
        }, ct);

    /// <summary>放大到超过显示的位图（多 10% 以上）而且还没到原图：该补解码原图了。</summary>
    public static bool NeedsFullResolution(double hostWidthDip, double zoom, double rasterScale, uint displayedPixelWidth, uint origW) =>
        displayedPixelWidth > 0 && displayedPixelWidth < origW && hostWidthDip * zoom * rasterScale > displayedPixelWidth * 1.1;
}
