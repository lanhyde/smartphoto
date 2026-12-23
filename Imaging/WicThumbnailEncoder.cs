using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Thumbnails;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SmartPhoto.Imaging;

/// <summary>
/// 用 Windows.Graphics.Imaging（底层是 WIC）生成缩略图。
/// 解码时直接带缩放：JPEG 会走 DCT 缩放，不用先解出全尺寸图。
/// HEIC 依赖系统装了 HEIF + HEVC 扩展，没有的话 CreateAsync 会抛异常（第 4 步处理）。
///
/// 性能要点（2026-11-27 在机械硬盘上实测）：
///  - 原图一次性整读进内存，再从内存解码。若让 WIC 边解码边从文件读，多个工作线程会交错地
///    小块读多个文件，机械硬盘来回寻道：每个文件 284 ms，整读只要 44 ms。
///  - 同时读盘的线程最多 2 个（解码仍按 CPU 核数并行）。SSD 上整读只要几毫秒，这个限制不会成为瓶颈。
///  - 插值必须用 Fant。试过：Linear/Cubic 快 2-3 倍但严重混叠（1 像素条纹测试标准差 74/89，Fant 为 10）；
///    "先 2 的幂 NearestNeighbor 再 Fant"的两段式也不行，WinRT 这条路不会触发 JPEG 的 DCT 缩放，只是隔点取样。
///    机械硬盘上后台生成的瓶颈是读盘（约 20 张/秒），不是解码。
/// </summary>
public sealed class WicThumbnailEncoder : IThumbnailEncoder
{
    private const float JpegQuality = 0.85f;
    private static readonly SemaphoreSlim s_diskGate = new(2);

    // 分阶段累计耗时（Stopwatch ticks），用来在界面上看瓶颈在哪
    private static long s_count, s_waitTicks, s_readTicks, s_decodeTicks, s_writeTicks;

    /// <summary>各阶段平均耗时，例如「等盘 12 · 读盘 45 · 解码 160 · 写入 3 ms」。还没有数据时返回 null。</summary>
    public static string? DescribeTimings()
    {
        long n = Interlocked.Read(ref s_count);
        if (n == 0) return null;
        double Ms(ref long t) => Interlocked.Read(ref t) * 1000.0 / Stopwatch.Frequency / n;
        return L($"等待磁盘 {Ms(ref s_waitTicks):F0} · 读取磁盘 {Ms(ref s_readTicks):F0} · 解码 {Ms(ref s_decodeTicks):F0} · 写入 {Ms(ref s_writeTicks):F0} ms（{n:N0} 张的平均值）");
    }

    public static void ResetTimings()
    {
        Interlocked.Exchange(ref s_count, 0);
        Interlocked.Exchange(ref s_waitTicks, 0);
        Interlocked.Exchange(ref s_readTicks, 0);
        Interlocked.Exchange(ref s_decodeTicks, 0);
        Interlocked.Exchange(ref s_writeTicks, 0);
    }

    public async Task<(int Width, int Height)> CreateThumbnailAsync(
        string sourcePath, string destinationPath, int targetShortSide, int maxLongSide,
        Core.Editing.EditRecipe? recipe, string? liveVideoPath, CancellationToken ct)
    {
        long t0 = Stopwatch.GetTimestamp();
        Func<double, double, double> thumbScale = (fw, fh) =>
            Math.Min((double)targetShortSide / Math.Min(fw, fh), (double)maxLongSide / Math.Max(fw, fh));

        // 长曝光：叠好的图当原图（docs/design/live-effects.md 第 7 节）；叠不出来照常用原照片
        if (!IsVideo(sourcePath) && await EditRenderer.LongExposureSourceAsync(recipe, liveVideoPath, ct).ConfigureAwait(false) is { } le)
            sourcePath = le;
        // 实况照片选了视频帧当主照片：直接从视频取那一帧来渲染，不用读原照片
        else if (recipe?.SourceKeyFrameMs is not null && !IsVideo(sourcePath) && VideoFrames.Exists(liveVideoPath))
        {
            SoftwareBitmap kf;
            await s_diskGate.WaitAsync(ct).ConfigureAwait(false);
            long k1 = Stopwatch.GetTimestamp();
            try
            {
                (kf, _, _) = await EditRenderer.RenderKeyFrameAsync(liveVideoPath!, recipe, thumbScale, long.MaxValue, ct).ConfigureAwait(false);
            }
            finally
            {
                s_diskGate.Release();
            }
            return await EncodeAsync(kf, destinationPath, t0, k1, Stopwatch.GetTimestamp(), ct);
        }

        // 编辑过的视频：剪后第一帧按配方画（docs/design/video-edit.md 第 8 节）
        if (IsVideo(sourcePath) && recipe?.ForVideo() is { IsIdentity: false } videoRecipe)
        {
            SoftwareBitmap frame;
            await s_diskGate.WaitAsync(ct).ConfigureAwait(false);
            long v1 = Stopwatch.GetTimestamp();
            try
            {
                (frame, _, _) = await EditRenderer.RenderVideoFrameAsync(sourcePath, videoRecipe, videoRecipe.Video.TrimStartMs ?? 0,
                    thumbScale, long.MaxValue, ct).ConfigureAwait(false);
            }
            finally
            {
                s_diskGate.Release();
            }
            return await EncodeAsync(frame, destinationPath, t0, v1, Stopwatch.GetTimestamp(), ct);
        }

        BitmapDecoder decoder;
        long t1, t2;
        if (IsVideo(sourcePath))
        {
            // 视频不整读（可能几百 MB）：让解码器取一帧，它只读需要的那一小段
            await s_diskGate.WaitAsync(ct).ConfigureAwait(false);
            t1 = Stopwatch.GetTimestamp();
            try
            {
                decoder = await VideoFrames.OpenFrameAsync(sourcePath, targetShortSide * 2, ct).ConfigureAwait(false);
            }
            finally
            {
                s_diskGate.Release();
            }
            t2 = Stopwatch.GetTimestamp();
        }
        else
        {
            byte[] bytes;
            await s_diskGate.WaitAsync(ct).ConfigureAwait(false);
            t1 = Stopwatch.GetTimestamp();
            try
            {
                bytes = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
            }
            finally
            {
                s_diskGate.Release();
            }
            t2 = Stopwatch.GetTimestamp();
            decoder = await WicDecoding.OpenAsync(bytes, ct);
        }

        // 短边缩到 targetShortSide，长边不超过 maxLongSide，不放大（方向无关，按比例算）
        SoftwareBitmap bitmap;
        if (recipe is { IsIdentity: false } && !IsVideo(sourcePath))
        {
            // 编辑过：按配方渲染，短边按编辑后（裁剪后）的画面算
            (bitmap, _, _) = await EditRenderer.RenderAsync(decoder, recipe with { KeyFrameMs = null }, thumbScale, long.MaxValue, ct, sourcePath);
        }
        else if (IsRaw(sourcePath) && await RawEmbeddedThumbnailAsync(decoder, targetShortSide, ct) is { } embedded)
        {
            // RAW：解全图第一次要 1–4 秒，内嵌的缩略图（1024 像素左右，已经转正）20–70 ms（docs/design/raw.md 2.3）
            uint w = embedded.PixelWidth, h = embedded.PixelHeight;
            double scale = Math.Min(1.0, Math.Min(
                (double)targetShortSide / Math.Min(w, h),
                (double)maxLongSide / Math.Max(w, h)));
            bitmap = await WicDecoding.DecodeScaledAsync(embedded, scale, ct);
        }
        else
        {
            uint w = decoder.PixelWidth, h = decoder.PixelHeight;
            double scale = Math.Min(1.0, Math.Min(
                (double)targetShortSide / Math.Min(w, h),
                (double)maxLongSide / Math.Max(w, h)));
            bitmap = await WicDecoding.DecodeScaledAsync(decoder, scale, ct);
        }
        return await EncodeAsync(bitmap, destinationPath, t0, t1, t2, ct);
    }

    /// <summary>压成 JPEG 写盘，并记各阶段耗时。会 Dispose 位图。</summary>
    private static async Task<(int Width, int Height)> EncodeAsync(SoftwareBitmap bitmap, string destinationPath,
        long t0, long t1, long t2, CancellationToken ct)
    {
        FlattenOntoWhite(bitmap);
        long t3 = Stopwatch.GetTimestamp();
        using (bitmap)
        {
            using (var output = new FileStream(destinationPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var outputRas = output.AsRandomAccessStream())
            {
                var props = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(JpegQuality, Windows.Foundation.PropertyType.Single) },
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outputRas, props).AsTask(ct);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync().AsTask(ct);
            }
            long t4 = Stopwatch.GetTimestamp();
            Interlocked.Add(ref s_waitTicks, t1 - t0);
            Interlocked.Add(ref s_readTicks, t2 - t1);
            Interlocked.Add(ref s_decodeTicks, t3 - t2);
            Interlocked.Add(ref s_writeTicks, t4 - t3);
            Interlocked.Increment(ref s_count);
            return (bitmap.PixelWidth, bitmap.PixelHeight);
        }
    }

    private static bool IsRaw(string path) =>
        Core.SupportedFormats.TryGetFormat(Path.GetFileName(path), out var f) && Core.SupportedFormats.IsRaw(f);

    /// <summary>
    /// RAW 里内嵌的缩略图（解码器的 GetThumbnailAsync）。不够大、拿不到、横竖和照片对不上时返回 null（退回解全图）。
    /// 2026-11-30 实测：Microsoft Raw Image Decoder 和 DNG 解码器给的缩略图已经按 EXIF 转正了。
    /// </summary>
    private static async Task<BitmapDecoder?> RawEmbeddedThumbnailAsync(BitmapDecoder raw, int targetShortSide, CancellationToken ct)
    {
        try
        {
            var stream = await raw.GetThumbnailAsync().AsTask(ct);
            var thumb = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
            uint tw = thumb.PixelWidth, th = thumb.PixelHeight;
            uint ow = raw.OrientedPixelWidth, oh = raw.OrientedPixelHeight;
            if (Math.Min(tw, th) < targetShortSide) return null;
            if (ow != oh && tw != th && (tw > th) != (ow > oh)) return null;
            return thumb;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;   // 没有内嵌缩略图（WINCODEC_ERR_CODECNOTHUMBNAIL）
        }
    }

    private static bool IsVideo(string path) =>
        Core.SupportedFormats.TryGetFormat(Path.GetFileName(path), out var f) && Core.SupportedFormats.IsVideo(f);

    /// <summary>
    /// JPEG 没有透明通道：把半透明像素合成到白底上，否则透明 PNG 的背景会变成黑色。
    /// 预乘格式下合成公式是 c' = c + (255 - a)。
    /// </summary>
    private static void FlattenOntoWhite(SoftwareBitmap bitmap)
    {
        var bytes = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        var buffer = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes);
        bitmap.CopyToBuffer(buffer);

        bool any = false;
        for (int i = 0; i < bytes.Length; i += 4)
        {
            int inv = 255 - bytes[i + 3];
            if (inv == 0) continue;
            any = true;
            bytes[i] = (byte)Math.Min(255, bytes[i] + inv);
            bytes[i + 1] = (byte)Math.Min(255, bytes[i + 1] + inv);
            bytes[i + 2] = (byte)Math.Min(255, bytes[i + 2] + inv);
            bytes[i + 3] = 255;
        }
        if (any) bitmap.CopyFromBuffer(buffer);
    }
}
