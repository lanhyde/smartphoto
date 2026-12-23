using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Imaging;

/// <summary>
/// 人物页的圆形头像（docs/design/people-pets.md 8.5 节）：原图按识别时一样的规则解到长边 1280，
/// 按脸框放大 1.6 倍裁成正方形，存 256 像素的 JPEG（LocalState\faces\{脸的 id}.jpg），以后直接读文件。
/// </summary>
public sealed class FaceAvatarService
{
    private const int DecodeLongSide = FaceDetection.AnalyzeLongSide;
    private const float JpegQuality = 0.88f;

    private readonly LibraryDatabase _db;
    private readonly SemaphoreSlim _gate = new(2);
    private readonly Dictionary<long, Task<string?>> _inFlight = [];
    private readonly object _lock = new();

    public FaceAvatarService(LibraryDatabase db, string directory)
    {
        _db = db;
        Directory = directory;
    }

    public string Directory { get; }

    /// <summary>这张脸的头像文件；还没有就裁一张。照片读不了、脸没了时返回 null。</summary>
    public Task<string?> GetAsync(long faceId, CancellationToken ct)
    {
        var path = FaceAvatarFiles.PathFor(Directory, faceId);
        if (File.Exists(path)) return Task.FromResult<string?>(path);
        lock (_lock)
        {
            // 同一张脸同时要几次（页面刷新）时只裁一次；裁的那次不跟着某一个调用方取消
            if (!_inFlight.TryGetValue(faceId, out var task))
            {
                task = Task.Run(() => CreateAsync(faceId, path));
                _inFlight[faceId] = task;
                _ = task.ContinueWith(_ => { lock (_lock) _inFlight.Remove(faceId); }, TaskScheduler.Default);
            }
            return task.WaitAsync(ct);
        }
    }

    private async Task<string?> CreateAsync(long faceId, string path)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (File.Exists(path)) return path;
            if (_db.GetFaceCropSource(faceId) is not { } src) return null;
            var (bitmap, _, _) = await WicDecoding.DecodeToFitAsync(src.FullPath, DecodeLongSide, DecodeLongSide,
                (long)DecodeLongSide * DecodeLongSide, CancellationToken.None).ConfigureAwait(false);
            byte[] square;
            int side;
            using (bitmap)
            {
                int bw = bitmap.PixelWidth, bh = bitmap.PixelHeight;
                var pixels = new byte[bw * bh * 4];
                bitmap.CopyToBuffer(pixels.AsBuffer());
                (int x, int y, side) = FaceAvatarFiles.CropSquare(bw, bh, src.X, src.Y, src.W, src.H);
                square = new byte[side * side * 4];
                for (int row = 0; row < side; row++)
                    Buffer.BlockCopy(pixels, ((y + row) * bw + x) * 4, square, row * side * 4, side * 4);
            }
            System.IO.Directory.CreateDirectory(Directory);
            var tmp = path + ".tmp";
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var ras = output.AsRandomAccessStream())
            {
                var props = new BitmapPropertySet
                {
                    { "ImageQuality", new BitmapTypedValue(JpegQuality, Windows.Foundation.PropertyType.Single) },
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras, props);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)side, (uint)side, 96, 96, square);
                int size = Math.Min(FaceAvatarFiles.Size, side);
                encoder.BitmapTransform.ScaledWidth = (uint)size;
                encoder.BitmapTransform.ScaledHeight = (uint)size;
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
                await encoder.FlushAsync();
            }
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>删掉没主的头像（后台线程）。</summary>
    public int SweepOrphans()
    {
        try { return FaceAvatarFiles.SweepOrphans(Directory, _db.GetAllFaceIds()); }
        catch (Exception ex) { App.LogCrash("人物头像：清理", ex); return 0; }
    }

    /// <summary>整个缓存删掉（关掉人物识别时）。</summary>
    public void DeleteAll() => FaceAvatarFiles.DeleteAll(Directory);
}
