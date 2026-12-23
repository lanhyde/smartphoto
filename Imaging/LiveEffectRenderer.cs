using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Live;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace SmartPhoto.Imaging;

/// <summary>
/// 实况效果的渲染（docs/design/live-effects.md 第 4–8 节）：读帧（<see cref="VideoFrameReader"/>，显卡解码、系统转正）、
/// 对齐、循环 / 来回编成小视频（套裁剪、旋转、调色、滤镜，不套修补）、长曝光叠成一张图。
/// <para>
/// 分两遍读：第一遍读小图（对齐、找循环点），第二遍读原尺寸出画面。第二遍手上最多留 <see cref="ChunkFrames"/> 帧
///（1440×1080 一帧 6 MB），来回往回放时一段一段倒着读（跳到那一段前面、顺着读进来再倒着用）。
/// </para>
/// 不用界面线程。同一时间只做一个（调用方 <see cref="LiveEffectCache"/> 排队）。
/// </summary>
public static partial class LiveEffectRenderer
{
    /// <summary>第二遍手上最多留多少帧（循环开头要淡进来的那几帧另外留着）。</summary>
    public const int ChunkFrames = 16;

    /// <summary>第一遍读的尺寸：长边不超过这个，再按块平均缩成 <see cref="LiveAlign.Size"/>。</summary>
    private const int AnalyzeSide = 512;

    /// <summary>第一遍：读小图、对齐、找循环点。读不了抛异常。</summary>
    public static LiveAnalysis Analyze(CanvasDevice device, string videoPath, CancellationToken ct)
    {
        int fullW, fullH;
        using (var probe = new VideoFrameReader(videoPath, VideoFrames.MaxLongSide, VideoFrames.MaxLongSide, device))
        { fullW = probe.Width; fullH = probe.Height; }

        using var reader = new VideoFrameReader(videoPath, AnalyzeSide, AnalyzeSide, device);
        int w = reader.Width, h = reader.Height;
        using var target = new CanvasRenderTarget(device, w, h, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
        var grays = new List<GrayFrame>();
        var times = new List<TimeSpan>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var t = reader.ReadFrame((bmp, _) =>
            {
                using var ds = target.CreateDrawingSession();
                ds.DrawImage(bmp, new Rect(0, 0, w, h), bmp.Bounds);
            });
            if (t is null) break;
            // 同一个时间的帧（个别文件开头有重复的）只要一个
            if (times.Count > 0 && t.Value <= times[^1]) continue;
            times.Add(t.Value);
            grays.Add(GrayFrame.FromBgra(target.GetPixelBytes(), w, h, w * 4));
        }
        if (times.Count == 0) throw new InvalidDataException(L("未能从视频中读取画面"));

        var alignment = grays.Count >= 2 ? LiveAlign.Align(grays) : LiveAlignment.None(grays.Count);
        var aligned = alignment.Failed ? grays : [.. grays.Select((g, i) =>
            g.Shifted(alignment.Shifts[i].Dx * g.Width, alignment.Shifts[i].Dy * g.Height))];
        var probeInfo = new LiveAnalysis(fullW, fullH, times, alignment, null);
        var loop = LiveEffectRules.LongEnough(probeInfo.DurationSec, times.Count)
            ? LiveLoop.Find(aligned, probeInfo.Fps, alignment.Margin)
            : null;
        return probeInfo with { Loop = loop };
    }

    /// <summary>长曝光：对齐后的每一帧按线性亮度平均。结果是视频的显示尺寸（裁掉的边放大回来），BGRA。</summary>
    public static (byte[] Pixels, int Width, int Height) RenderLongExposure(CanvasDevice device, string videoPath, LiveAnalysis a, CancellationToken ct)
    {
        using var frames = new FrameStore(device, videoPath, a);
        int w = frames.Width, h = frames.Height;
        using var aligned = new CanvasRenderTarget(device, w, h, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
        var sum = new LongExposure(w, h);
        for (int i = 0; i < a.FrameCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (frames.Get(i) is not { } bmp) continue;
            using (var ds = aligned.CreateDrawingSession())
                DrawAligned(ds, bmp, a, i, w, h, 1f);
            sum.Add(aligned.GetPixelBytes(), w * 4);
        }
        if (sum.Count == 0) throw new InvalidDataException(L("未能从视频中读取画面"));
        return (sum.Result(), w, h);
    }

    /// <summary>
    /// 循环 / 来回编成 MP4（无声，H.264）：一遍的帧重复 <paramref name="repeat"/> 遍。画面套 <paramref name="recipe"/> 的裁剪、旋转、调色、滤镜。
    /// 先写到 <c>.partial</c>，编完改名；取消、出错时删掉。
    /// </summary>
    public static async Task EncodeAsync(CanvasDevice device, string videoPath, LiveAnalysis a, LiveEffect effect, EditRecipe recipe,
        string outputPath, int repeat, IProgress<double>? progress, CancellationToken ct)
    {
        if (effect is not (LiveEffect.Loop or LiveEffect.Bounce)) throw new ArgumentException(L("仅「循环」和「来回」效果可编码为视频"), nameof(effect));
        if (!a.IsAvailable(effect)) throw new InvalidOperationException(L("此视频无法应用此效果"));
        var once = a.Sequence(effect);
        var sequence = Enumerable.Repeat(once, Math.Max(1, repeat)).SelectMany(s => s).ToList();
        var look = LiveEffectFiles.ClipLook(recipe);

        string partial = outputPath + ".partial";
        try
        {
            using var frames = new FrameStore(device, videoPath, a);
            // 循环开头要淡进来的那几帧一直留着（每一遍最后都要用）
            frames.Pin(once.Where(f => f.Weight > 0).Select(f => f.B).Distinct());
            using var painter = new Painter(device, frames, a, look);
            try
            {
                await EncodeFramesAsync(painter, sequence, a.OutputFps, partial, softwareOnly: false, progress, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                // 硬件编码器不收这个尺寸之类的：用软件再来一遍
                Debug.WriteLine($"实况效果：硬件编码失败，改用软件：{ex.Message}");
                TryDelete(partial);
                await EncodeFramesAsync(painter, sequence, a.OutputFps, partial, softwareOnly: true, progress, ct);
            }
            File.Move(partial, outputPath, overwrite: true);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    /// <summary>
    /// 对齐（docs/design/live-effects.md 第 4 节第 4 条）：输出的 (x, y) 取第 i 帧的 (m·W + x·(1 − 2m) + dx·W, …)，
    /// 也就是挪回来、四边裁掉 m、再放大回 W×H。位移比裁边大（裁边最多 10%）时取景框靠在边上，不露出空白。
    /// </summary>
    private static void DrawAligned(CanvasDrawingSession ds, CanvasBitmap bmp, LiveAnalysis a, int i, int w, int h, float opacity)
    {
        double m = a.Alignment.Margin;
        var (dx, dy) = i < a.Alignment.Shifts.Count ? a.Alignment.Shifts[i] : (0, 0);
        double sw = w * (1 - 2 * m), sh = h * (1 - 2 * m);
        double sx = Math.Clamp(m * w + dx * w, 0, w - sw), sy = Math.Clamp(m * h + dy * h, 0, h - sh);
        ds.DrawImage(bmp, new Rect(0, 0, w, h), new Rect(sx, sy, sw, sh), opacity, CanvasImageInterpolation.Linear);
    }

    // ---------------- 编码 ----------------

    private static async Task EncodeFramesAsync(Painter painter, IReadOnlyList<BlendFrame> sequence, int fps, string path,
        bool softwareOnly, IProgress<double>? progress, CancellationToken ct)
    {
        int width = painter.OutWidth, height = painter.OutHeight;
        var video = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)width, (uint)height);
        video.FrameRate.Numerator = (uint)fps;
        video.FrameRate.Denominator = 1;
        VideoEditExporter.MarkTopDown(video);
        var mss = new MediaStreamSource(new VideoStreamDescriptor(video))
        {
            Duration = TimeSpan.FromSeconds(sequence.Count / (double)fps),
            BufferTime = TimeSpan.Zero,
        };
        int next = 0;
        Exception? renderError = null;
        double frameTicks = TimeSpan.TicksPerSecond / (double)fps;
        mss.SampleRequested += (_, e) =>
        {
            if (ct.IsCancellationRequested || renderError is not null || next >= sequence.Count) return;   // 不给样本 = 流结束
            try
            {
                int f = next++;
                var target = painter.Render(sequence[f]);
                // 读回内存再交给编码器（直接交显卡上的画面会偶尔出黑帧，docs/design/video-edit.md 第 15 节），画面马上放回池子
                var sample = VideoEditExporter.ToSample(target, TimeSpan.FromTicks((long)(f * frameTicks)));
                painter.Return(target);
                sample.Duration = TimeSpan.FromTicks((long)frameTicks);
                e.Request.Sample = sample;
                if (f % 10 == 0) progress?.Report(f / (double)sequence.Count);
            }
            catch (Exception ex) { renderError = ex; }
        };

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        profile.Audio = null;
        profile.Video!.Width = (uint)width;
        profile.Video.Height = (uint)height;
        profile.Video.Bitrate = MemoryVideoExporter.BitrateFor(Math.Min(width, height));
        profile.Video.FrameRate.Numerator = (uint)fps;
        profile.Video.FrameRate.Denominator = 1;

        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(Path.GetFullPath(path))!).AsTask(ct);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.ReplaceExisting).AsTask(ct);
        using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite).AsTask(ct))
        {
            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = !softwareOnly };
            var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, stream, profile).AsTask(ct);
            if (!prep.CanTranscode) throw new InvalidOperationException(L($"无法编码：{prep.FailureReason}"));
            await prep.TranscodeAsync().AsTask(ct);
        }
        ct.ThrowIfCancellationRequested();
        if (renderError is not null) throw new InvalidOperationException(L("绘制帧时出错"), renderError);
        if (next < sequence.Count) throw new InvalidOperationException(L($"编码提前结束（{next}/{sequence.Count} 帧）"));
        progress?.Report(1);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }

    /// <summary>画一帧：对齐（两帧时按权重叠）→ 套编辑 → 画到偶数尺寸的画面上（H.264 要偶数）。画面放回池子再用。</summary>
    private sealed partial class Painter : IDisposable
    {
        private readonly CanvasDevice _device;
        private readonly FrameStore _frames;
        private readonly LiveAnalysis _a;
        private readonly EditRecipe _look;
        private readonly CanvasRenderTarget _aligned;
        private readonly Stack<CanvasRenderTarget> _pool = new();
        private readonly List<CanvasRenderTarget> _all = [];
        private readonly object _lock = new();

        public Painter(CanvasDevice device, FrameStore frames, LiveAnalysis a, EditRecipe look)
        {
            _device = device;
            _frames = frames;
            _a = a;
            _look = look;
            _aligned = new CanvasRenderTarget(device, frames.Width, frames.Height, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
            var size = EditPipeline.OutputSize(frames.Width, frames.Height, look.Geometry, applyCrop: true);
            OutWidth = Math.Max(2, (int)Math.Round(size.Width) / 2 * 2);
            OutHeight = Math.Max(2, (int)Math.Round(size.Height) / 2 * 2);
        }

        public int OutWidth { get; }
        public int OutHeight { get; }

        public CanvasRenderTarget Render(BlendFrame f)
        {
            int w = _frames.Width, h = _frames.Height;
            using (var ds = _aligned.CreateDrawingSession())
            {
                ds.Clear(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                if (_frames.Get(f.A) is { } a) DrawAligned(ds, a, _a, f.A, w, h, 1f);
                if (f.Weight > 0 && _frames.Get(f.B) is { } b) DrawAligned(ds, b, _a, f.B, w, h, (float)f.Weight);
            }
            CanvasRenderTarget target;
            lock (_lock)
            {
                if (!_pool.TryPop(out target!))
                {
                    target = new CanvasRenderTarget(_device, OutWidth, OutHeight, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
                    _all.Add(target);
                }
            }
            var effect = EditPipeline.Build(_aligned, w, h, _look, applyCrop: true, 1.0, out _);
            try
            {
                using var ds = target.CreateDrawingSession();
                ds.Clear(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                ds.DrawImage(effect);
            }
            finally
            {
                if (!ReferenceEquals(effect, _aligned)) (effect as IDisposable)?.Dispose();
            }
            // 等显卡真的画完再交给编码器：编码器（硬件的在它自己的设备上）直接读这块画面，不等我们这边的显卡命令。
            // 刚读完一段帧时显卡上排着一大堆解码和拷贝，不等的话会读到还没画的（黑的）画面（2026-12-08 实测：读一段之后黑十几帧）。
            // 读回一个像素就得等前面的命令都做完。
            _ = target.GetPixelColors(0, 0, 1, 1);
            return target;
        }

        public void Return(CanvasRenderTarget target)
        {
            lock (_lock) _pool.Push(target);
        }

        public void Dispose()
        {
            _aligned.Dispose();
            lock (_lock) foreach (var t in _all) t.Dispose();
        }
    }

    /// <summary>
    /// 第二遍的帧（原尺寸，显卡上）：按第一遍记下的时间认帧号。要的帧不在手上时读一段进来：
    /// 往后要就从它开始顺着读 <see cref="ChunkFrames"/> 帧（接着上次读到的地方，不用跳）；
    /// 往回要（来回的后半）就读它前面那一段（跳过去，会落在前面的关键帧上，读到那一段再留下）。
    /// </summary>
    internal sealed partial class FrameStore : IDisposable
    {
        private readonly CanvasDevice _device;
        private readonly VideoFrameReader _reader;
        private readonly IReadOnlyList<TimeSpan> _times;
        private readonly Dictionary<int, CanvasRenderTarget> _held = [];
        private readonly HashSet<int> _pinned = [];
        private readonly Stack<CanvasRenderTarget> _free = new();
        private int _nextIndex;          // 读下一帧会是第几帧（-1 = 不知道，要跳）
        private int _lastWanted = -1;

        public FrameStore(CanvasDevice device, string videoPath, LiveAnalysis a)
        {
            _device = device;
            _times = a.Times;
            _reader = new VideoFrameReader(videoPath, VideoFrames.MaxLongSide, VideoFrames.MaxLongSide, device);
            Width = _reader.Width;
            Height = _reader.Height;
            _nextIndex = 0;
        }

        public int Width { get; }
        public int Height { get; }

        /// <summary>读了几次段（测试、量速度用）。</summary>
        public int Loads { get; private set; }

        public void Pin(IEnumerable<int> indices)
        {
            var list = indices.Where(i => i >= 0 && i < _times.Count).OrderBy(i => i).ToList();
            if (list.Count == 0) return;
            Load(list[0], list[^1]);
            foreach (var i in list) if (_held.ContainsKey(i)) _pinned.Add(i);
        }

        /// <summary>第 i 帧（读不到返回 null）；画面在下一次 Get 之前有效（钉住的一直有效）。</summary>
        public CanvasBitmap? Get(int i)
        {
            if (i < 0 || i >= _times.Count) return null;
            if (_pinned.Contains(i)) return _held[i];   // 钉住的不算「往哪个方向读」
            if (!_held.TryGetValue(i, out var bmp))
            {
                bool backward = _lastWanted >= 0 && i == _lastWanted - 1;
                if (backward) Load(Math.Max(0, i - ChunkFrames + 1), i);
                else Load(i, Math.Min(_times.Count - 1, i + ChunkFrames - 1));
                // 这一帧没读到（跳过了头、文件比第一遍短）：用手上最近的一帧顶上
                if (!_held.TryGetValue(i, out bmp) && _held.Count > 0)
                    bmp = _held[_held.Keys.MinBy(k => Math.Abs(k - i))];
            }
            _lastWanted = i;
            return bmp;
        }

        private void Load(int from, int to)
        {
            Loads++;
            // 没钉住的都放掉
            foreach (var k in _held.Keys.Where(k => !_pinned.Contains(k)).ToList())
            {
                _free.Push(_held[k]);
                _held.Remove(k);
            }
            if (_nextIndex != from)
            {
                // 往前挪一点点：落在这一帧上或者之前
                _reader.Seek(_times[from] - TimeSpan.FromMilliseconds(1) < TimeSpan.Zero ? TimeSpan.Zero : _times[from] - TimeSpan.FromMilliseconds(1));
                _nextIndex = -1;
            }
            while (true)
            {
                int got = -1;
                var t = _reader.ReadFrame((bmp, time) =>
                {
                    int idx = IndexOf(time);
                    if (idx < from || idx > to || _held.ContainsKey(idx)) { got = idx; return; }
                    if (!_free.TryPop(out var target))
                        target = new CanvasRenderTarget(_device, Width, Height, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
                    using (var ds = target.CreateDrawingSession())
                        ds.DrawImage(bmp, new Rect(0, 0, Width, Height), bmp.Bounds);
                    _held[idx] = target;
                    got = idx;
                });
                if (t is null) { _nextIndex = _times.Count; break; }
                _nextIndex = got + 1;
                if (got >= to) break;
            }
        }

        /// <summary>离这个时间最近的那一帧。</summary>
        private int IndexOf(TimeSpan t)
        {
            int lo = 0, hi = _times.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (_times[mid] < t) lo = mid + 1; else hi = mid;
            }
            if (lo > 0 && (t - _times[lo - 1]).Duration() <= (_times[lo] - t).Duration()) lo--;
            return lo;
        }

        public void Dispose()
        {
            _reader.Dispose();
            foreach (var b in _held.Values) b.Dispose();
            foreach (var b in _free) b.Dispose();
        }
    }
}
