using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Memories;
using Windows.Graphics.DirectX;

namespace SmartPhoto.Imaging;

/// <summary>
/// 回忆看视频时取帧（docs/design/clip-quality.md 第 4 节）：和导出一样用 <see cref="VideoFrameReader"/>（Source Reader + 显卡，系统自己转正），
/// 画到长边 <see cref="ClipScanner.FrameLongSide"/> 的画布上再拷回内存。要的时间往后挨得近时顺着读，远了才跳（跳会落在前面的关键帧上，再往后读到那个时间）。
/// 一个显卡设备一直留着（后台用，第一次用时建）；同一时间只读一段。
/// </summary>
public sealed partial class MfClipFrameReader : IClipFrameReader, IDisposable
{
    /// <summary>
    /// 下一个要的时间离现在读到的不超过这么多秒就顺着读，不跳。顺着读要把中间每一帧都解出来（2026-12-08 实测：
    /// 1080p 30 帧的 251 秒视频每 2 秒一帧顺着读要 19 秒），所以只在挨得很近时顺着读。
    /// </summary>
    private const double ReadOnSec = 1.2;

    private readonly object _lock = new();
    private CanvasDevice? _device;

    public Task ReadAsync(string path, IReadOnlyList<double> timesSec, Action<int, BgraImage> onFrame, CancellationToken ct) =>
        Task.Run(() =>
        {
            lock (_lock)
            {
                try { Read(path, timesSec, onFrame, ct); }
                catch (COMException e) when (IsRetryable(e.HResult))
                {
                    // 文件被占用、没权限、显卡出错：下次再试（不当作视频看不了）
                    if (IsDeviceLost(e.HResult)) { _device?.Dispose(); _device = null; }
                    throw new IOException(e.Message, e);
                }
            }
        }, ct);

    private void Read(string path, IReadOnlyList<double> timesSec, Action<int, BgraImage> onFrame, CancellationToken ct)
    {
        _device ??= new CanvasDevice();
        int side = ClipScanner.FrameLongSide;
        using var reader = new VideoFrameReader(path, side, side, _device);
        double s = Math.Min(1, side / (double)Math.Max(reader.Width, reader.Height));
        int w = Math.Max(1, (int)Math.Round(reader.Width * s)), h = Math.Max(1, (int)Math.Round(reader.Height * s));
        using var target = new CanvasRenderTarget(_device, w, h, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
        double halfFrame = reader.Fps > 0 ? 0.5 / reader.Fps : 0.02;

        double? last = null;   // 上一帧的时间（秒）
        for (int i = 0; i < timesSec.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            double want = timesSec[i];
            if (last is not { } l || want < l || want - l > ReadOnSec) reader.Seek(TimeSpan.FromSeconds(want));
            bool got = false, ended = false;
            while (!got)
            {
                var time = reader.ReadFrame((bmp, t) =>
                {
                    if (t.TotalSeconds + halfFrame < want) return;
                    using (var ds = target.CreateDrawingSession())
                        ds.DrawImage(bmp, new Windows.Foundation.Rect(0, 0, w, h), bmp.Bounds);
                    got = true;
                });
                if (time is null) { ended = true; break; }
                last = time.Value.TotalSeconds;
            }
            if (ended && !got) break;   // 读到头了（时长比记的短）：后面的不要了
            onFrame(i, new BgraImage(target.GetPixelBytes(), w, h));
        }
    }

    /// <summary>Win32 的错误（文件被占用、找不到、没权限……）和显卡的错误：下次再试。</summary>
    private static bool IsRetryable(int hr) => (hr & 0xFFFF0000) == unchecked((int)0x80070000) || IsDeviceLost(hr);

    private static bool IsDeviceLost(int hr) => (hr & 0xFFFF0000) == unchecked((int)0x887A0000);

    public void Dispose()
    {
        lock (_lock) { _device?.Dispose(); _device = null; }
    }
}
