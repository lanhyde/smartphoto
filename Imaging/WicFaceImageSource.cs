using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Imaging;

/// <summary>
/// 人物与宠物识别的解码（docs/design/people-pets.md 第 3 节）：原图整读进内存，WIC 解到长边 1280，
/// 方向、色彩、缩放算法和大图一样（WicDecoding），输出 BGRA。
/// </summary>
public sealed class WicFaceImageSource : IFaceImageSource
{
    private const int LongSide = FaceDetection.AnalyzeLongSide;

    public async Task<BgraImage> DecodeAsync(string path, CancellationToken ct)
    {
        var (bitmap, _, _) = await WicDecoding.DecodeToFitAsync(path, LongSide, LongSide, (long)LongSide * LongSide, ct).ConfigureAwait(false);
        using (bitmap)
        {
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyToBuffer(pixels.AsBuffer());
            return new BgraImage(pixels, bitmap.PixelWidth, bitmap.PixelHeight);
        }
    }

    /// <summary>
    /// 场景搜索用（docs/design/scene-search.md 第 6 节）：解码一张缓存里的缩略图（JPEG，短边 320），原尺寸输出 BGRA。
    /// 长边限到 2048（全景图的缩略图很长），模型只取中间的正方形。
    /// </summary>
    public static async Task<BgraImage> DecodeThumbnailAsync(string path, CancellationToken ct)
    {
        const int Max = 2048;
        var (bitmap, _, _) = await WicDecoding.DecodeToFitAsync(path, Max, Max, (long)Max * Max, ct).ConfigureAwait(false);
        using (bitmap)
        {
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyToBuffer(pixels.AsBuffer());
            return new BgraImage(pixels, bitmap.PixelWidth, bitmap.PixelHeight);
        }
    }
}
