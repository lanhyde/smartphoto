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
/// 导出：按配方在原分辨率渲染，存成 JPEG（质量 0.95），并把原图的 EXIF 搬过去（见 <see cref="ExifBlock"/>）。
/// 原图只读：目标路径和原图相同时拒绝。先写临时文件再改名，写到一半失败不会留下半个文件。
/// </summary>
internal static class EditExporter
{
    private const long MaxPixels = 250_000_000;
    /// <summary>EXIF 超过这么大就先切掉断开的 IFD1（一个 JPEG 段最多 65,533 字节，留出写时间和位置的地方）。</summary>
    private const int ExifRoomThreshold = 60_000;

    /// <param name="DateLocationWritten">写进了用户改过的拍摄时间 / 位置（或者按用户的意思去掉了位置）。</param>
    /// <param name="ExifTooLarge">原图有 EXIF，但太大、放不进 JPEG，导出的文件没有 EXIF。</param>
    /// <param name="ExifDroppedForPrivacy">选了去掉位置 / 设备信息，但原图的 EXIF 结构不认识、没法只去掉那几项：整块 EXIF 都没写。</param>
    public sealed record Result(int Width, int Height, bool ExifCopied, bool DateLocationWritten = false, bool ExifTooLarge = false,
        bool ExifDroppedForPrivacy = false);

    /// <param name="liveVideoPath">实况照片的视频：配方选了视频帧当主照片时，导出的是那一帧（分辨率是视频的）。</param>
    /// <param name="overrides">用户改过的拍摄时间和位置（docs/design/date-location.md 3.6）：写进导出的 EXIF；原图没有 EXIF 时新建一个。</param>
    /// <param name="options">尺寸、质量、去掉位置 / 设备信息（docs/design/export-share.md）；null = 原尺寸、高质量、全保留。</param>
    public static async Task<Result> ExportAsync(string sourcePath, string? liveVideoPath, EditRecipe? recipe, string destinationPath,
        CancellationToken ct, ExifOverrides? overrides = null, ExportOptions? options = null)
    {
        options ??= ExportOptions.Default;
        if (Core.SupportedFormats.TryGetFormat(Path.GetFileName(sourcePath), out var format) && Core.SupportedFormats.IsRaw(format))
        {
            // RAW 的 EXIF 搬不进 JPEG：至少把拍摄时间和位置写进去（docs/design/raw.md）
            try { overrides = ExifOverrides.FillFromRaw(overrides, Core.Metadata.PhotoMetadataReader.Read(sourcePath, File.GetLastWriteTimeUtc(sourcePath))); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        overrides = options.Combine(overrides);
        if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L("无法覆盖原图，请使用其他文件名。"));

        SoftwareBitmap bitmap;
        if (recipe is null || recipe.IsIdentity)
        {
            var bytes = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
            var decoder = await WicDecoding.OpenAsync(bytes, ct).ConfigureAwait(false);
            bitmap = await WicDecoding.DecodeScaledAsync(decoder, 1.0, ct).ConfigureAwait(false);
        }
        else
        {
            (bitmap, _, _) = await EditRenderer.RenderSourceAsync(sourcePath, liveVideoPath, recipe, (_, _) => 1.0, MaxPixels, ct).ConfigureAwait(false);
        }

        byte[] jpeg;
        int w, h;
        using (bitmap)
        {
            (w, h) = options.TargetSize(bitmap.PixelWidth, bitmap.PixelHeight);
            FlattenOntoWhite(bitmap);
            using var mem = new InMemoryRandomAccessStream();
            var props = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(options.Quality, Windows.Foundation.PropertyType.Single) },
            };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, mem, props).AsTask(ct);
            encoder.SetSoftwareBitmap(bitmap);
            if (w != bitmap.PixelWidth || h != bitmap.PixelHeight)
            {
                // 缩小（只缩不放）：编码时缩，Fant 插值缩小时最清楚
                encoder.BitmapTransform.ScaledWidth = (uint)w;
                encoder.BitmapTransform.ScaledHeight = (uint)h;
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
            }
            await encoder.FlushAsync().AsTask(ct);
            jpeg = new byte[mem.Size];
            mem.Seek(0);
            await mem.AsStreamForRead().ReadExactlyAsync(jpeg, ct).ConfigureAwait(false);
        }

        bool exifCopied = false, dateLocationWritten = false, exifTooLarge = false, droppedForPrivacy = false;
        var original = ExifBlock.ReadTiff(sourcePath);
        // 原图没有 EXIF：有要写的时间或位置才新建（只是去掉位置时没有可去的）
        bool needNew = overrides is { TakenAt: not null } or { Location: not null };
        var tiff = original ?? (needNew ? ExifBlock.Empty() : null);
        byte[]? finalExif = tiff is null ? null : ExifBlock.Patch(tiff, w, h);
        if (tiff is not null && finalExif is null && (options.RemoveLocation || options.RemoveDeviceInfo))
            droppedForPrivacy = true;   // 结构不认识：要求去掉信息时宁可不写 EXIF

        if (finalExif is not null)
        {
            // 接近一个 JPEG 段的上限（安卓手机 IFD1 里的大预览图）：先切掉断开的 IFD1，给改过的时间和位置留地方
            if (finalExif.Length > ExifRoomThreshold) finalExif = ExifBlock.TrimUnreferencedTail(finalExif);
            if (overrides is { HasChanges: true })
            {
                if (ExifBlock.ApplyOverrides(finalExif, overrides) is { } withOverrides)
                {
                    finalExif = withOverrides;
                    dateLocationWritten = true;
                }
                else if (overrides.RemoveLocation) droppedForPrivacy = true;   // 去不掉位置：宁可不写 EXIF
            }
            if (options.RemoveDeviceInfo && !droppedForPrivacy)
            {
                if (ExifBlock.RemoveDeviceInfo(finalExif) is { } clean) finalExif = ExifBlock.TrimUnreferencedTail(clean);
                else droppedForPrivacy = true;
            }
            if (droppedForPrivacy)
            {
                finalExif = null;
                dateLocationWritten = false;
            }
        }

        if (finalExif is not null)
        {
            var withExif = ExifBlock.InsertIntoJpeg(jpeg, finalExif);
            bool inserted = withExif.Length != jpeg.Length;
            exifCopied = inserted && original is not null;
            dateLocationWritten &= inserted;
            exifTooLarge = !inserted && original is not null;
            jpeg = withExif;
        }

        var tmp = destinationPath + ".tmp";
        await File.WriteAllBytesAsync(tmp, jpeg, ct).ConfigureAwait(false);
        File.Move(tmp, destinationPath, overwrite: true);
        return new Result(w, h, exifCopied, dateLocationWritten, exifTooLarge, droppedForPrivacy);
    }

    /// <summary>JPEG 没有透明通道：半透明像素合成到白底（和缩略图一致）。</summary>
    private static void FlattenOntoWhite(SoftwareBitmap bitmap)
    {
        var buf = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        var ibuf = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(buf);
        bitmap.CopyToBuffer(ibuf);
        bool any = false;
        for (int i = 3; i < buf.Length; i += 4)
        {
            int inv = 255 - buf[i];
            if (inv == 0) continue;
            any = true;
            buf[i - 3] = (byte)Math.Min(255, buf[i - 3] + inv);
            buf[i - 2] = (byte)Math.Min(255, buf[i - 2] + inv);
            buf[i - 1] = (byte)Math.Min(255, buf[i - 1] + inv);
            buf[i] = 255;
        }
        if (any) bitmap.CopyFromBuffer(ibuf);
    }
}
