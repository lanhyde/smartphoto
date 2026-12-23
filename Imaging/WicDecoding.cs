using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SmartPhoto.Imaging;

/// <summary>
/// 缩略图和大图共用的 WIC 解码规则，保证两边方向、色彩、缩放算法一致：
///  - 方向：HEIF 解码器自己按容器的 irot 转正，必须忽略 EXIF（iPhone 两处都写，按 EXIF 再转就转两次）；
///    其它格式按 EXIF Orientation 转正。
///  - 色彩：统一转到 sRGB（iPhone 照片是 Display P3）。
///  - 缩放：Fant。Linear/Cubic 快但会严重混叠（见 WicThumbnailEncoder 的说明）。
/// </summary>
public static class WicDecoding
{
    /// <summary>把整个文件一次读进内存再建解码器（机械硬盘上比边解码边读快得多）。</summary>
    public static async Task<BitmapDecoder> OpenAsync(byte[] fileBytes, CancellationToken ct)
    {
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(fileBytes.AsBuffer()).AsTask(ct);
        stream.Seek(0);
        // stream 的生命周期跟着 decoder：decoder 内部持有引用，这里不能 Dispose
        return await BitmapDecoder.CreateAsync(stream).AsTask(ct);
    }

    public static ExifOrientationMode OrientationModeFor(BitmapDecoder decoder) =>
        decoder.DecoderInformation.CodecId == BitmapDecoder.HeifDecoderId
            ? ExifOrientationMode.IgnoreExifOrientation
            : ExifOrientationMode.RespectExifOrientation;

    /// <summary>转正后的像素尺寸。</summary>
    public static (uint Width, uint Height) OrientedSize(BitmapDecoder decoder) =>
        OrientationModeFor(decoder) == ExifOrientationMode.RespectExifOrientation
            ? (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight)
            : (decoder.PixelWidth, decoder.PixelHeight);

    /// <summary>
    /// 按比例 scale（≤1，不放大）解码并转正，输出 Bgra8 预乘、sRGB。
    /// </summary>
    public static async Task<SoftwareBitmap> DecodeScaledAsync(BitmapDecoder decoder, double scale, CancellationToken ct)
    {
        scale = Math.Clamp(scale, 0, 1);
        uint w = decoder.PixelWidth, h = decoder.PixelHeight;
        // 统一按比例缩放：不论系统把缩放放在旋转前还是旋转后，都不会变形
        uint sw = Math.Max(1u, (uint)Math.Round(w * scale));
        uint sh = Math.Max(1u, (uint)Math.Round(h * scale));
        var mode = OrientationModeFor(decoder);

        var transform = new BitmapTransform
        {
            ScaledWidth = sw,
            ScaledHeight = sh,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        var bitmap = await DecodeAsync(decoder, transform, mode, ct);

        // 保险：如果系统把 ScaledWidth/Height 理解成"旋转后"的尺寸，90° 旋转的照片会被拉伸。
        // 识别方法：需要按 EXIF 转 90°、宽高不等，而输出尺寸恰好等于我们给的（未旋转）尺寸。
        bool swaps = mode == ExifOrientationMode.RespectExifOrientation
            && decoder.OrientedPixelWidth != decoder.PixelWidth;
        if (swaps && w != h && bitmap.PixelWidth == sw && bitmap.PixelHeight == sh)
        {
            bitmap.Dispose();
            transform.ScaledWidth = sh;
            transform.ScaledHeight = sw;
            bitmap = await DecodeAsync(decoder, transform, mode, ct);
        }
        return bitmap;
    }

    /// <summary>
    /// 大图用：读文件并解码到能装进 maxWidth × maxHeight（转正后的方向）的尺寸，不放大。
    /// maxPixels 限制总像素数，防止超大全景图解出几百 MB 的位图。
    /// 返回位图和原图（转正后）的尺寸。
    /// </summary>
    public static async Task<(SoftwareBitmap Bitmap, uint OriginalWidth, uint OriginalHeight)> DecodeToFitAsync(
        string path, double maxWidth, double maxHeight, long maxPixels, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var decoder = await OpenAsync(bytes, ct).ConfigureAwait(false);
        var (ow, oh) = OrientedSize(decoder);

        double scale = Math.Min(1.0, Math.Min(maxWidth / ow, maxHeight / oh));
        double pixels = ow * scale * oh * scale;
        // 0.999：宽高各自四舍五入后乘积可能略超上限
        if (pixels > maxPixels) scale *= Math.Sqrt(maxPixels / pixels) * 0.999;

        var bitmap = await DecodeScaledAsync(decoder, scale, ct).ConfigureAwait(false);
        return (bitmap, ow, oh);
    }

    private static async Task<SoftwareBitmap> DecodeAsync(BitmapDecoder decoder, BitmapTransform transform,
        ExifOrientationMode mode, CancellationToken ct)
    {
        return await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            mode,
            ColorManagementMode.ColorManageToSRgb).AsTask(ct);
    }
}
