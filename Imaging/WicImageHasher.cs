using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Duplicates;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Imaging;

/// <summary>
/// 重复分析的像素计算（式样书 docs/design/duplicates.md 3.1、3.3）：WIC 解码 → 灰度 → Core 算哈希 / 清晰度。
///  - pHash：缓存里的缩略图（短边 320 的 JPEG，已经转正）整张解码，缩小交给 Core 的面积平均，
///    这样结果和解码器的插值方式无关。
///  - 清晰度：原图解码到长边 1024（WIC 解码时就缩小，JPEG 走 DCT 缩放），方向和大图一样按 WicDecoding 的规则转正。
/// 原图读盘和缩略图生成共用「同时最多 2 个读盘」的思路：这里只用 1 个，后台分析不和界面抢硬盘。
/// </summary>
public sealed class WicImageHasher : IImageHasher
{
    private static readonly SemaphoreSlim s_originalDiskGate = new(1);

    public async Task<PerceptualHashResult> HashThumbnailAsync(string thumbnailPath, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(thumbnailPath, ct).ConfigureAwait(false);
        var decoder = await WicDecoding.OpenAsync(bytes, ct).ConfigureAwait(false);
        // 缩略图是我们自己写的 JPEG：没有 EXIF 方向、已经是 sRGB，按原样解出来就行
        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
        var (gray, w, h) = ToGray(bitmap);
        return PerceptualHash.FromGray(gray, w, h);
    }

    public async Task<double> MeasureSharpnessAsync(string originalPath, CancellationToken ct)
    {
        byte[] bytes;
        await s_originalDiskGate.WaitAsync(ct).ConfigureAwait(false);
        try { bytes = await File.ReadAllBytesAsync(originalPath, ct).ConfigureAwait(false); }
        finally { s_originalDiskGate.Release(); }

        var decoder = await WicDecoding.OpenAsync(bytes, ct).ConfigureAwait(false);
        double scale = Math.Min(1.0, (double)Sharpness.SampleLongSide / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        using var bitmap = await WicDecoding.DecodeScaledAsync(decoder, scale, ct).ConfigureAwait(false);
        var (gray, w, h) = ToGray(bitmap);
        return Sharpness.LaplacianVariance(gray, w, h);
    }

    private static (byte[] Gray, int Width, int Height) ToGray(SoftwareBitmap bitmap)
    {
        int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
        var bgra = new byte[w * h * 4];
        bitmap.CopyToBuffer(bgra.AsBuffer());
        return (GrayPixels.FromBgra(bgra, w, h), w, h);
    }
}
