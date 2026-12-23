using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Core.Video;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.UI;

namespace SmartPhoto.Imaging;

/// <summary>
/// 导出一段回忆要的东西。<see cref="LoadPhoto"/>(第几张, 最大宽, 最大高, ct)：按这个大小解码第几张照片（编辑过的按配方渲染），
/// 读不出来返回 null；<see cref="CoverIndex"/> 是标题卡用哪一张。<see cref="Timeline"/> 已经按照片张数和曲子排好（和放映同一个 <see cref="MusicFitter"/>）。
/// <see cref="MusicPath"/>：曲子文件（null = 没有声音）；<see cref="LoopMusic"/>：比视频短时循环（自己的音乐），否则补静音。
/// <see cref="Credit"/>：最后 3 秒画面下方的署名（自带曲子），null = 不加。
/// </summary>
public sealed record MemoryVideoRequest(
    string Title,
    string? Detail,
    ShowTimeline Timeline,
    int CoverIndex,
    Func<int, double, double, CancellationToken, Task<SoftwareBitmap?>> LoadPhoto,
    string? MusicPath,
    bool LoopMusic,
    string? Credit,
    int Width = 1920,
    int Height = 1080,
    int Fps = 30)
{
    /// <summary>不用硬件编码（测试、硬件编码出错时）。</summary>
    public bool SoftwareOnly { get; init; }

    /// <summary>
    /// 视频片段（docs/design/memory-clips.md）：第 i 张是片段时是它的视频文件和时长，照片为 null（整个为 null = 全是照片）。
    /// 片段不调 <see cref="LoadPhoto"/>；从视频的 1/3 处（<see cref="MemoryClips.StartSec"/>）开始取帧。
    /// </summary>
    public IReadOnlyList<MemoryClipSource?>? Clips { get; init; }

    /// <summary>
    /// 第几张照片上要尽量留在画面里的点（脸的中点，相对转正后的照片 0–1；<see cref="FrameFit.FocusOf"/>），null = 居中。
    /// 照片铺满画面、要裁边时往那边挪（docs/design/memory-export.md 第 13 节）。整个为 null = 都居中。
    /// </summary>
    public Func<int, (double X, double Y)?>? Focus { get; init; }

    /// <summary>年度回顾：第 i 张出现时左下角的章节字幕（null = 不出；整个为 null = 都不出）。</summary>
    public IReadOnlyList<string?>? Captions { get; init; }

    /// <summary>年度回顾：结尾卡的一行字（<see cref="ShowTimeline.EndCardSec"/> 起画；null = 不画）。</summary>
    public string? EndCard { get; init; }
}

/// <summary>一段视频片段：文件、时长（秒，数据库里的；读得到文件里的就用文件里的）。</summary>
/// <param name="StartSec">从第几秒开始剪（视频的时长、这一张放多久 → 秒；避开误拍和太暗的几秒，docs/design/clip-quality.md）；null 时按 1/3 规则。</param>
/// <param name="Recipe">视频的编辑（docs/design/video-edit.md 第 8 节）：画面按配方画（转、裁、调色、滤镜），剪过的到剪的结尾就停；null = 原样。</param>
public sealed record MemoryClipSource(string Path, double DurationSec, Func<double, double, double>? StartSec = null,
    SmartPhoto.Core.Editing.EditRecipe? Recipe = null);

/// <summary>导完的结果：文件、有几张读不出来（照片和片段；用前一张照片顶上）、有没有声音（曲子读不了时没有）。</summary>
public sealed record MemoryVideoResult(string Path, int FailedPhotos, bool HasAudio, bool AudioFailed, TimeSpan Elapsed);

/// <summary>
/// 把回忆导出成 MP4（docs/design/memory-export.md 第 3–6 节）：按 <see cref="ShowFrames"/> 用 Win2D 一帧一帧画，
/// GPU 上的画面直接交给 <see cref="MediaStreamSource"/> + <see cref="MediaTranscoder"/> 编成 H.264 + AAC；
/// 曲子先由系统转成 PCM 的 WAV，<see cref="ShowAudio"/> 截好长度、淡出；最后 <see cref="Mp4FastStart"/> 把目录挪到前面。
/// <para>
/// 先写到同一个文件夹的 <c>名字.mp4.partial</c>，导完改名；取消、出错时删掉临时文件，不留半截。
/// 照片只解码眼前要用的两三张（提前 2 秒解码下一张），用完就扔。
/// </para>
/// 不用界面线程，也不依赖应用的其他部分（工具 tools/video/exportcheck 直接编译这个文件来核对）。
/// </summary>
public static partial class MemoryVideoExporter
{
    private const int SampleRate = 48000, Channels = 2;
    private const int AudioChunkFrames = SampleRate / 10;      // 0.1 秒一块
    private const double LookAheadSec = 2.0;
    private static readonly Color s_black = Color.FromArgb(255, 0, 0, 0);
    private static readonly Color s_white = Color.FromArgb(255, 255, 255, 255);

    /// <summary>
    /// 导出到 <paramref name="outputPath"/>（已经有就替换：「另存为」窗口问过了）。<paramref name="tempDir"/> 放转好的 WAV，导完删掉。
    /// <paramref name="progress"/>：0–1。取消抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task<MemoryVideoResult> ExportAsync(MemoryVideoRequest req, string outputPath, string tempDir,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (req.Timeline.PhotoCount == 0) throw new ArgumentException(L("回忆中没有照片"), nameof(req));
        if (req.Width <= 0 || req.Height <= 0 || req.Width % 2 != 0 || req.Height % 2 != 0)
            throw new ArgumentException(L("画面尺寸必须为正偶数"), nameof(req));
        var watch = Stopwatch.StartNew();
        string partial = outputPath + ".partial", raw = outputPath + ".raw.partial";
        string? wav = null;
        try
        {
            var frames = new ShowFrames(req.Timeline, req.Fps, credit: req.Credit is not null,
                clips: req.Clips?.Select(c => c is not null).ToList(), captions: req.Captions?.Select(c => c is not null).ToList());
            // 声音：0–5%（转 WAV）
            short[]? pcm = null;
            bool audioFailed = false;
            if (req.MusicPath is { } music)
            {
                try
                {
                    Directory.CreateDirectory(tempDir);
                    wav = Path.Combine(tempDir, $"music-{Guid.NewGuid():N}.wav");
                    pcm = await RenderAudioAsync(music, wav, frames, req.LoopMusic, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Debug.WriteLine($"回忆导出：曲子读不了，没有声音：{ex.Message}");
                    audioFailed = true;
                }
            }
            progress?.Report(0.05);

            // 画面 + 编码：5–95%
            int failed;
            using (var device = new CanvasDevice())
            {
                var painter = new Painter(device, req, frames);
                try
                {
                    await EncodeAsync(req, frames, painter, pcm, raw, new Scaled(progress, 0.05, 0.9), ct);
                    failed = painter.FailedCount;
                }
                finally { painter.Dispose(); }
            }

            // 目录挪到前面：95–100%
            ct.ThrowIfCancellationRequested();
            bool moved;
            using (var input = File.OpenRead(raw))
            using (var output = File.Create(partial))
                moved = Mp4FastStart.Rewrite(input, output, ct);
            if (moved) File.Delete(raw);
            else { File.Delete(partial); File.Move(raw, partial); }
            File.Move(partial, outputPath, overwrite: true);
            await WriteTitleAsync(outputPath, string.IsNullOrEmpty(req.Detail) ? req.Title : $"{req.Title} · {req.Detail}");
            progress?.Report(1);
            return new MemoryVideoResult(outputPath, failed, pcm is not null, audioFailed, watch.Elapsed);
        }
        catch
        {
            TryDelete(partial);
            TryDelete(raw);
            throw;
        }
        finally
        {
            if (wav is not null) TryDelete(wav);
        }
    }

    /// <summary>
    /// 文件里写上标题（系统的属性，Windows 资源管理器和播放器里看得到）。写不了就算了。
    /// 属性处理程序改写文件时可能把 moov 又放到后面：写完再看一眼，在后面就再挪一次。文件已经是完整的了，这一步不管取消。
    /// </summary>
    private static async Task WriteTitleAsync(string path, string title)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            await file.Properties.SavePropertiesAsync([new KeyValuePair<string, object>("System.Title", title)]);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"回忆导出：没能写标题：{ex.Message}");
            return;
        }
        try
        {
            using (var fs = File.OpenRead(path))
                if (Mp4FastStart.IsFastStart(fs)) return;
            string tmp = path + ".partial";
            bool moved;
            using (var input = File.OpenRead(path))
            using (var output = File.Create(tmp))
                moved = Mp4FastStart.Rewrite(input, output);
            if (moved) File.Move(tmp, path, overwrite: true);
            else TryDelete(tmp);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"回忆导出：写标题以后挪 moov 失败：{ex.Message}");
            TryDelete(path + ".partial");
        }
    }

    /// <summary>曲子 → 48 kHz 立体声 16 位 PCM 的 WAV（系统转码）→ 截好长度、淡出。</summary>
    private static async Task<short[]> RenderAudioAsync(string music, string wavPath, ShowFrames frames, bool loop, CancellationToken ct)
    {
        var input = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(music)).AsTask(ct);
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(wavPath)!).AsTask(ct);
        var output = await folder.CreateFileAsync(Path.GetFileName(wavPath), CreationCollisionOption.ReplaceExisting).AsTask(ct);
        var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.High);
        profile.Audio = AudioEncodingProperties.CreatePcm(SampleRate, Channels, 16);
        var prep = await new MediaTranscoder().PrepareFileTranscodeAsync(input, output, profile).AsTask(ct);
        if (!prep.CanTranscode) throw new InvalidDataException(L($"无法转换音乐：{prep.FailureReason}"));
        await prep.TranscodeAsync().AsTask(ct);

        var bytes = await File.ReadAllBytesAsync(wavPath, ct);
        var info = ShowAudio.ReadWav(bytes);
        if (info.SampleRate != SampleRate || info.Channels != Channels) throw new InvalidDataException(L("转换后的 WAV 格式不正确"));
        var t = frames.Timeline;
        return ShowAudio.Render(ShowAudio.Samples(bytes, info), Channels, SampleRate, frames.TotalSec, t.FadeStartSec, t.EndSec, loop);
    }

    private static async Task EncodeAsync(MemoryVideoRequest req, ShowFrames frames, Painter painter, short[]? pcm, string path,
        IProgress<double> progress, CancellationToken ct)
    {
        int frameCount = frames.FrameCount;
        var video = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)req.Width, (uint)req.Height);
        video.FrameRate.Numerator = (uint)req.Fps;
        video.FrameRate.Denominator = 1;
        VideoEditExporter.MarkTopDown(video);
        var videoDesc = new VideoStreamDescriptor(video);
        var mss = pcm is null
            ? new MediaStreamSource(videoDesc)
            : new MediaStreamSource(videoDesc, new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(SampleRate, Channels, 16)));
        mss.Duration = TimeSpan.FromSeconds(frames.TotalSec);
        mss.BufferTime = TimeSpan.Zero;

        byte[]? audio = pcm is null ? null : MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
        int nextFrame = 0, nextChunk = 0;
        Exception? renderError = null;
        var frameTicks = TimeSpan.TicksPerSecond / (double)req.Fps;

        mss.SampleRequested += async (_, e) =>
        {
            var request = e.Request;
            if (ct.IsCancellationRequested || renderError is not null) return;   // 不给样本 = 流结束；外面再按取消 / 出错处理
            if (request.StreamDescriptor is AudioStreamDescriptor)
            {
                const int chunkBytes = AudioChunkFrames * Channels * 2;
                long at = (long)nextChunk * chunkBytes;
                if (audio is null || at >= audio.Length) return;
                int len = (int)Math.Min(chunkBytes, audio.Length - at);
                var sample = MediaStreamSample.CreateFromBuffer(audio.AsBuffer((int)at, len),
                    TimeSpan.FromTicks((long)(nextChunk * (double)AudioChunkFrames / SampleRate * TimeSpan.TicksPerSecond)));
                sample.Duration = TimeSpan.FromTicks((long)(len / (Channels * 2.0) / SampleRate * TimeSpan.TicksPerSecond));
                nextChunk++;
                request.Sample = sample;
                return;
            }
            if (nextFrame >= frameCount) return;
            var deferral = request.GetDeferral();
            try
            {
                int f = nextFrame++;
                var target = await painter.RenderAsync(f, ct);
                // 读回内存再交给编码器（直接交显卡上的画面会偶尔出黑帧，docs/design/video-edit.md 第 15 节），画面马上放回池子
                var sample = VideoEditExporter.ToSample(target, TimeSpan.FromTicks((long)(f * frameTicks)));
                painter.Return(target);
                sample.Duration = TimeSpan.FromTicks((long)frameTicks);
                request.Sample = sample;
                if (f % 15 == 0) progress.Report(f / (double)frameCount);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { renderError = ex; }
            finally { deferral.Complete(); }
        };

        int shortSide = Math.Min(req.Width, req.Height);   // 竖屏 1080×1920 和横屏 1920×1080 一样按 1080p
        var profile = MediaEncodingProfile.CreateMp4(shortSide > 720 ? VideoEncodingQuality.HD1080p : VideoEncodingQuality.HD720p);
        profile.Video!.Width = (uint)req.Width;
        profile.Video.Height = (uint)req.Height;
        profile.Video.Bitrate = BitrateFor(shortSide);
        profile.Video.FrameRate.Numerator = (uint)req.Fps;
        profile.Video.FrameRate.Denominator = 1;
        profile.Audio = pcm is null ? null : AudioEncodingProperties.CreateAac(SampleRate, Channels, 192_000);

        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(Path.GetFullPath(path))!).AsTask(ct);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.ReplaceExisting).AsTask(ct);
        using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite).AsTask(ct))
        {
            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = !req.SoftwareOnly };
            var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, stream, profile).AsTask(ct);
            if (!prep.CanTranscode) throw new InvalidOperationException(L($"无法编码：{prep.FailureReason}"));
            await prep.TranscodeAsync().AsTask(ct);
        }
        ct.ThrowIfCancellationRequested();
        if (renderError is not null) throw new InvalidOperationException(L("绘制帧时出错"), renderError);
        if (nextFrame < frameCount) throw new InvalidOperationException(L($"编码提前结束（{nextFrame}/{frameCount} 帧）"));
    }

    /// <summary>视频码率（<paramref name="height"/> 是画面短边）：1080p 8 Mbps、720p 4 Mbps，别的按像素数比例（测试用的小画面不低于 0.5 Mbps）。</summary>
    public static uint BitrateFor(int height) => height switch
    {
        >= 1080 => 8_000_000,
        >= 720 => 4_000_000,
        _ => (uint)Math.Max(500_000, 4_000_000.0 * height * height / (720.0 * 720.0)),
    };

    /// <summary>大概多大（字节）：视频码率 + 声音 192 kbps，加一点容器的余量。</summary>
    public static long EstimateBytes(double seconds, int height) =>
        (long)(seconds * (BitrateFor(height) + 192_000) / 8 * 1.02);

    /// <summary>把 0–1 的进度换算到总进度的一段（马上转交，不像 Progress&lt;T&gt; 那样丢到别的线程、顺序乱）。</summary>
    private sealed class Scaled(IProgress<double>? inner, double from, double span) : IProgress<double>
    {
        public void Report(double value) => inner?.Report(from + span * Math.Clamp(value, 0, 1));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }

    /// <summary>画帧：照片的解码缓存、画面池子、标题卡和署名的文字。</summary>
    private sealed partial class Painter : IDisposable
    {
        private readonly CanvasDevice _device;
        private readonly MemoryVideoRequest _req;
        private readonly ShowFrames _frames;
        private readonly Dictionary<int, Task<CanvasBitmap?>> _cache = [];
        private readonly HashSet<int> _failed = [];
        private readonly Stack<CanvasRenderTarget> _pool = new();
        private readonly List<CanvasRenderTarget> _all = [];
        private readonly CancellationTokenSource _decodeCts = new();
        private static readonly Windows.UI.Text.FontWeight SemiBold = new() { Weight = 600 }, Regular = new() { Weight = 400 };
        private readonly float _k;   // 按 1080p 放映的大小缩放文字（画面短边 / 1080：竖屏和横屏一样大）
        private CanvasTextLayout? _title, _detail, _credit, _endCard;
        private readonly Dictionary<int, CanvasTextLayout> _captions = [];
        private readonly Dictionary<int, ClipFrames> _clips = [];
        private readonly Dictionary<int, CanvasRenderTarget> _backdrops = [];   // 模糊背景（缩小的），按第几张；片段每帧重画
        private readonly Dictionary<int, (double X, double Y)?> _focus = [];
        private CanvasRenderTarget? _backdropSource;
        /// <summary>模糊背景先画在画面 1/8 大小上模糊（便宜），再放大铺满。</summary>
        private const int BackdropDiv = 8;

        public Painter(CanvasDevice device, MemoryVideoRequest req, ShowFrames frames)
        {
            _device = device;
            _req = req;
            _frames = frames;
            _k = Math.Min(req.Width, req.Height) / 1080f;
        }

        public int FailedCount { get { lock (_cache) return _failed.Count(s => s >= 0) + _clips.Values.Count(c => c.Failed); } }

        public void Return(CanvasRenderTarget target)
        {
            lock (_pool) _pool.Push(target);
        }

        public async Task<CanvasRenderTarget> RenderAsync(int frame, CancellationToken ct)
        {
            double t = _frames.TimeOf(frame);
            var shot = _frames.AtTime(t);
            // 这一帧的照片（读不出来的用前一张顶上），然后让缓存只留要用的和马上要用的
            var bitmaps = new List<(ShowLayer Layer, CanvasBitmap Bitmap, int Slide, bool Clip)>(shot.Layers.Count);
            var keep = new HashSet<int>(_frames.SlidesNeeded(t, LookAheadSec));
            foreach (var layer in shot.Layers)
            {
                // 片段：取视频里对应时间的那一帧；放不了就和读不出来的照片一样用前一张照片顶上
                if (layer.ClipSec is { } clipSec && ClipFrame(layer.Slide, clipSec) is { } video)
                {
                    bitmaps.Add((layer with { Scale = 1, OffsetX = 0, OffsetY = 0 }, video, layer.Slide, true));
                    continue;
                }
                var (slide, bmp) = await ResolveAsync(layer.Slide, ct);
                keep.Add(slide);
                if (bmp is not null) bitmaps.Add((layer.IsClip ? layer with { ClipSec = null } : layer, bmp, slide, false));
            }
            Trim(keep);
            foreach (int s in keep) if (!_frames.IsClip(s)) _ = Get(s);   // 提前解码（片段用到时才打开）

            CanvasRenderTarget target;
            lock (_pool)
            {
                if (_pool.Count > 0) target = _pool.Pop();
                else
                {
                    target = new CanvasRenderTarget(_device, _req.Width, _req.Height, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
                    _all.Add(target);
                }
            }
            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(s_black);
                foreach (var (layer, bmp, slide, clip) in bitmaps) DrawLayer(ds, bmp, layer, slide, clip);
                if (shot.TitleOpacity > 0) DrawTitle(ds, (float)shot.TitleOpacity);
                if (shot.CaptionOpacity > 0 && _req.Captions is { } caps && shot.CaptionSlide < caps.Count && caps[shot.CaptionSlide] is { } caption)
                    DrawCaption(ds, shot.CaptionSlide, caption, (float)shot.CaptionOpacity);
                if (shot.EndCardOpacity > 0 && _req.EndCard is not null) DrawEndCard(ds, (float)shot.EndCardOpacity);
                if (shot.CreditOpacity > 0) DrawCredit(ds, (float)shot.CreditOpacity);
                if (shot.Black > 0) ds.FillRectangle(0, 0, _req.Width, _req.Height, Color.FromArgb((byte)Math.Round(255 * shot.Black), 0, 0, 0));
            }
            // 等显卡把这一帧画完再交给编码器：编码器在它自己的设备上读这块画面，不会等 Win2D 的命令执行完。
            // 不等的话会读到只清成黑色、照片还没画上去的画面（2026-12-07：真照片的 720p 视频里 2,687 帧有 77 帧全黑，看起来一闪一闪）。
            // 读回一个像素就会提交并等完前面的命令，比整帧读回便宜得多。
            target.GetPixelColors(0, 0, 1, 1);
            return target;
        }

        /// <summary>
        /// 一张照片（或片段的一帧）按 <see cref="FrameFit"/> 放进画面（第 13 节）：形状差不多的盖满（有脸往脸那边挪），
        /// 差太多的完整放在中间、后面铺模糊背景。再以画面中心为原点放大 <see cref="ShowLayer.Scale"/> 倍、平移画面宽高的 OffsetX / OffsetY（推拉）。
        /// </summary>
        private void DrawLayer(CanvasDrawingSession ds, CanvasBitmap bmp, ShowLayer layer, int slide, bool clip)
        {
            var size = bmp.SizeInPixels;
            float w = _req.Width, h = _req.Height;
            float fit = Math.Min(w / size.Width, h / size.Height);
            var frameFit = FrameFit.For(size.Width, size.Height, w, h, clip ? null : FocusOf(slide));
            if (!frameFit.Fill)
            {
                var backdrop = Backdrop(slide, bmp, frameFit, redraw: clip);
                ds.DrawImage(backdrop, new Rect(0, 0, w, h), backdrop.Bounds, (float)layer.Opacity, CanvasImageInterpolation.Linear);
            }
            var (scale, x, y) = frameFit.With(layer);
            ds.Transform =
                Matrix3x2.CreateTranslation(-size.Width / 2f, -size.Height / 2f) *
                Matrix3x2.CreateScale(fit * (float)scale) *
                Matrix3x2.CreateTranslation(w / 2f + (float)(x * w), h / 2f + (float)(y * h));
            var rect = new Rect(0, 0, size.Width, size.Height);
            ds.DrawImage(bmp, rect, rect, (float)layer.Opacity, CanvasImageInterpolation.HighQualityCubic);
            ds.Transform = Matrix3x2.Identity;
        }

        /// <summary>第 <paramref name="slide"/> 张的脸的中点（问一次记着；封面是 -1）。</summary>
        private (double X, double Y)? FocusOf(int slide)
        {
            if (_req.Focus is null) return null;
            if (!_focus.TryGetValue(slide, out var f))
            {
                try { f = _req.Focus(slide < 0 ? _req.CoverIndex : slide); }
                catch (Exception ex) { Debug.WriteLine($"回忆导出：第 {slide} 张的脸的位置读不了：{ex.Message}"); f = null; }
                _focus[slide] = f;
            }
            return f;
        }

        /// <summary>
        /// 模糊背景：照片盖满画面的 1/<see cref="BackdropDiv"/> 大小，高斯模糊、压暗 35%；画的时候再放大铺满。
        /// 照片的算一次记着；片段（<paramref name="redraw"/>）每帧重画（缩小了的，便宜）。
        /// </summary>
        private CanvasRenderTarget Backdrop(int slide, CanvasBitmap bmp, FrameFit frameFit, bool redraw)
        {
            if (_backdrops.TryGetValue(slide, out var done) && !redraw) return done;
            int bw = Math.Max(2, _req.Width / BackdropDiv), bh = Math.Max(2, _req.Height / BackdropDiv);
            _backdropSource ??= new CanvasRenderTarget(_device, bw, bh, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
            var target = done ?? new CanvasRenderTarget(_device, bw, bh, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
            _backdrops[slide] = target;
            var size = bmp.SizeInPixels;
            float scale = Math.Min((float)bw / size.Width, (float)bh / size.Height) * (float)frameFit.BackdropScale;
            using (var ds = _backdropSource.CreateDrawingSession())
            {
                ds.Clear(s_black);
                ds.Transform =
                    Matrix3x2.CreateTranslation(-size.Width / 2f, -size.Height / 2f) *
                    Matrix3x2.CreateScale(scale) *
                    Matrix3x2.CreateTranslation(bw / 2f, bh / 2f);
                ds.DrawImage(bmp, new Rect(0, 0, size.Width, size.Height), new Rect(0, 0, size.Width, size.Height), 1, CanvasImageInterpolation.Linear);
            }
            using (var ds = target.CreateDrawingSession())
            using (var blur = new GaussianBlurEffect { Source = _backdropSource, BlurAmount = 4f, BorderMode = EffectBorderMode.Hard, Optimization = EffectOptimization.Quality })
            {
                ds.Clear(s_black);
                ds.DrawImage(blur);
                ds.FillRectangle(0, 0, bw, bh, Color.FromArgb(0x59, 0, 0, 0));
            }
            return target;
        }

        /// <summary>标题卡：压暗（#73000000）、中间标题（48 半粗）和下面一行（20，#E6FFFFFF），间隔 10，最宽 1100（按 1080p 放映的大小）。</summary>
        private void DrawTitle(CanvasDrawingSession ds, float opacity)
        {
            float w = _req.Width, h = _req.Height;
            float maxW = Math.Min(1100 * _k, w - 96 * _k);
            _title ??= Layout(_req.Title, 48 * _k, SemiBold, maxW);
            if (_detail is null && !string.IsNullOrEmpty(_req.Detail)) _detail = Layout(_req.Detail, 20 * _k, Regular, maxW);
            float titleH = (float)_title.LayoutBounds.Height;
            float detailH = _detail is null ? 0 : (float)_detail.LayoutBounds.Height + 10 * _k;
            float top = (h - titleH - detailH) / 2;

            ds.FillRectangle(0, 0, w, h, Color.FromArgb((byte)Math.Round(0x73 * opacity), 0, 0, 0));
            ds.DrawTextLayout(_title, (w - maxW) / 2, top, WithAlpha(s_white, opacity));
            if (_detail is not null) ds.DrawTextLayout(_detail, (w - maxW) / 2, top + titleH + 10 * _k, WithAlpha(s_white, 0.9f * opacity));
        }

        /// <summary>署名：画面下方一行小字，带一点阴影（亮的照片上也看得清）。</summary>
        private void DrawCredit(CanvasDrawingSession ds, float opacity)
        {
            float w = _req.Width, h = _req.Height;
            _credit ??= Layout(_req.Credit!, 22 * _k, Regular, w - 96 * _k);
            float x = 48 * _k, y = h - 48 * _k - (float)_credit.LayoutBounds.Height;
            float o = Math.Max(1, 1.5f * _k);
            ds.DrawTextLayout(_credit, x + o, y + o, Color.FromArgb((byte)Math.Round(160 * opacity), 0, 0, 0));
            ds.DrawTextLayout(_credit, x, y, WithAlpha(s_white, 0.85f * opacity));
        }

        /// <summary>章节字幕（年度回顾）：左下角一行小字（22，#F0FFFFFF），离边 48，带一点阴影；和放映一样。</summary>
        private void DrawCaption(CanvasDrawingSession ds, int slide, string text, float opacity)
        {
            float w = _req.Width, h = _req.Height;
            if (!_captions.TryGetValue(slide, out var layout))
                _captions[slide] = layout = Layout(text, 22 * _k, Regular, Math.Min(900 * _k, w - 96 * _k), CanvasHorizontalAlignment.Left);
            float x = 48 * _k, y = h - 48 * _k - (float)layout.LayoutBounds.Height;
            float o = Math.Max(1, 1.5f * _k);
            ds.DrawTextLayout(layout, x + o, y + o, Color.FromArgb((byte)Math.Round(160 * opacity), 0, 0, 0));
            ds.DrawTextLayout(layout, x, y, WithAlpha(s_white, 0.94f * opacity));
        }

        /// <summary>结尾卡（年度回顾）：压暗（和标题卡一样）、中间一行字（32 半粗）。</summary>
        private void DrawEndCard(CanvasDrawingSession ds, float opacity)
        {
            float w = _req.Width, h = _req.Height;
            float maxW = Math.Min(1100 * _k, w - 96 * _k);
            _endCard ??= Layout(_req.EndCard!, 32 * _k, SemiBold, maxW);
            ds.FillRectangle(0, 0, w, h, Color.FromArgb((byte)Math.Round(0x73 * opacity), 0, 0, 0));
            ds.DrawTextLayout(_endCard, (w - maxW) / 2, (h - (float)_endCard.LayoutBounds.Height) / 2, WithAlpha(s_white, opacity));
        }

        private CanvasTextLayout Layout(string text, float size, Windows.UI.Text.FontWeight weight, float width,
            CanvasHorizontalAlignment align = CanvasHorizontalAlignment.Center)
        {
            var format = new CanvasTextFormat
            {
                FontSize = Math.Max(1, size),
                FontWeight = weight,
                HorizontalAlignment = align,
                WordWrapping = CanvasWordWrapping.Wrap,
            };
            return new CanvasTextLayout(_device, text, format, width, _req.Height);
        }

        private static Color WithAlpha(Color c, float a) => Color.FromArgb((byte)Math.Round(c.A * Math.Clamp(a, 0, 1)), c.R, c.G, c.B);

        /// <summary>第 <paramref name="slide"/> 张；读不出来（或者是放不了的片段）就往前找照片（前一张、……、封面），都不行返回 null（这一层不画）。</summary>
        private async Task<(int Slide, CanvasBitmap? Bitmap)> ResolveAsync(int slide, CancellationToken ct)
        {
            for (int s = slide; s >= -1; s--)
            {
                if (_frames.IsClip(s)) continue;
                var bmp = await Get(s).WaitAsync(ct);
                if (bmp is not null) return (s, bmp);
            }
            // 封面读不出来：用第一张
            if (slide < 0 && await Get(0).WaitAsync(ct) is { } first) return (0, first);
            return (slide, null);
        }

        private Task<CanvasBitmap?> Get(int slide)
        {
            lock (_cache)
            {
                if (!_cache.TryGetValue(slide, out var task)) _cache[slide] = task = Task.Run(() => DecodeAsync(slide));
                return task;
            }
        }

        private async Task<CanvasBitmap?> DecodeAsync(int slide)
        {
            var ct = _decodeCts.Token;
            int index = slide < 0 ? _req.CoverIndex : slide;
            try
            {
                // 推拉最多放大 KenBurns.Zoom 倍；铺满时还要放大到盖满（最多 4/3 倍）：按画面长边 × Zoom 的正方形解码，放大时也清楚
                double box = Math.Max(_req.Width, _req.Height) * KenBurns.Zoom;
                using var sb = await _req.LoadPhoto(index, box, box, ct);
                if (sb is not null && !ct.IsCancellationRequested)
                {
                    using var converted = sb.BitmapPixelFormat == BitmapPixelFormat.Bgra8 && sb.BitmapAlphaMode != BitmapAlphaMode.Straight
                        ? null
                        : SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    return CanvasBitmap.CreateFromSoftwareBitmap(_device, converted ?? sb);
                }
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex) { Debug.WriteLine($"回忆导出：第 {index} 张读不出来：{ex.Message}"); }
            lock (_cache) _failed.Add(slide);
            return null;
        }

        /// <summary>
        /// 第 <paramref name="slide"/> 张（片段）放到 <paramref name="clipSec"/> 秒的那一帧；第一次用到时打开视频、跳到开始的地方。
        /// 放不了（解码失败、文件不在）返回 null。
        /// </summary>
        private CanvasBitmap? ClipFrame(int slide, double clipSec)
        {
            if (!_clips.TryGetValue(slide, out var clip))
            {
                var source = _req.Clips![slide]!;
                var t = _frames.Timeline;
                double shown = (slide + 1 < t.PhotoCount ? t.SlideStarts[slide + 1] : t.EndSec) - t.SlideStarts[slide];
                int box = Math.Max(_req.Width, _req.Height);   // 铺满时放大到盖满也清楚
                _clips[slide] = clip = ClipFrames.Open(_device, source, shown + ShowFrames.SlideFade, box, box);
            }
            return clip.FrameAt(clipSec, 0.5 / _req.Fps);
        }

        /// <summary>扔掉不再要用的照片和片段（读不出来的记着，不再试）。</summary>
        private void Trim(HashSet<int> keep)
        {
            foreach (var s in _clips.Keys.Where(s => !keep.Contains(s) && !_clips[s].Failed && !_clips[s].Closed).ToList())
                _clips[s].Close();
            foreach (var s in _backdrops.Keys.Where(s => !keep.Contains(s)).ToList())
            {
                _backdrops[s].Dispose();
                _backdrops.Remove(s);
            }
            lock (_cache)
            {
                foreach (var s in _cache.Keys.Where(s => !keep.Contains(s) && !_failed.Contains(s)).ToList())
                {
                    var task = _cache[s];
                    _cache.Remove(s);
                    _ = task.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); }, TaskScheduler.Default);
                }
            }
        }

        public void Dispose()
        {
            _decodeCts.Cancel();
            lock (_cache)
            {
                foreach (var task in _cache.Values)
                    _ = task.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); }, TaskScheduler.Default);
                _cache.Clear();
            }
            _title?.Dispose(); _detail?.Dispose(); _credit?.Dispose(); _endCard?.Dispose();
            foreach (var c in _captions.Values) c.Dispose();
            foreach (var c in _clips.Values) c.Close();
            foreach (var b in _backdrops.Values) b.Dispose();
            _backdropSource?.Dispose();
            foreach (var rt in _all) rt.Dispose();
        }
    }

    /// <summary>
    /// 一段片段的帧：顺着读（<see cref="VideoFrameReader"/>），手上留两帧——现在画的这一帧和读到的下一帧——要的时间到了下一帧就换上去
    /// （按时间取最近的那一帧，不补帧；视频的帧率和导出的不一样也没关系）。读完了停在最后一帧。
    /// </summary>
    private sealed class ClipFrames
    {
        private VideoFrameReader? _reader;
        private CanvasRenderTarget? _current, _next;
        private double _currentSec = double.NegativeInfinity, _nextSec;
        private bool _hasCurrent, _hasNext, _ended;
        private readonly double _start;
        private double _end = double.PositiveInfinity;          // 剪过的视频到这里就停（原视频上的秒）
        private SmartPhoto.Core.Editing.EditRecipe? _recipe;    // 要按配方画（没改转裁调色滤镜时 null）

        private ClipFrames(VideoFrameReader? reader, double start) { _reader = reader; _start = start; }

        public bool Failed => _reader is null && !Closed;
        public bool Closed { get; private set; }

        /// <param name="clipSec">这一张一共放多久（加上淡出），用来算从第几秒开始。</param>
        public static ClipFrames Open(CanvasDevice device, MemoryClipSource source, double clipSec, int maxW, int maxH)
        {
            VideoFrameReader? reader = null;
            try
            {
                reader = new VideoFrameReader(source.Path, maxW, maxH, device);
                double duration = reader.Duration.TotalSeconds > 0 ? reader.Duration.TotalSeconds : source.DurationSec;
                double start = source.StartSec?.Invoke(duration, clipSec) ?? MemoryClips.StartSec(duration, clipSec);
                VideoEditExporter.SeekTo(reader, start, reader.Fps);
                var recipe = source.Recipe?.ForVideo();
                int w = reader.Width, h = reader.Height;
                if (recipe is { NeedsVideoDrawing: true })
                {
                    var size = EditPipeline.OutputSize(w, h, recipe.Geometry, applyCrop: true);
                    (w, h) = (Math.Max(2, (int)Math.Round(size.Width)), Math.Max(2, (int)Math.Round(size.Height)));
                }
                var clip = new ClipFrames(reader, start)
                {
                    _recipe = recipe is { NeedsVideoDrawing: true } ? recipe : null,
                    _end = recipe is { Video.IsTrimmed: true } ? SmartPhoto.Core.Editing.VideoTrim.Range(recipe.Video, duration * 1000).End / 1000 : double.PositiveInfinity,
                    _current = new CanvasRenderTarget(device, w, h, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore),
                    _next = new CanvasRenderTarget(device, w, h, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore),
                };
                return clip;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"回忆导出：片段 {source.Path} 读不了：{ex.Message}");
                reader?.Dispose();
                return new ClipFrames(null, 0);
            }
        }

        /// <summary>片段里第 <paramref name="clipSec"/> 秒的帧（视频里 = 开始的地方 + clipSec）；放不了返回 null。</summary>
        public CanvasBitmap? FrameAt(double clipSec, double tolerance)
        {
            if (_reader is null || Closed) return null;
            double want = _start + clipSec + tolerance;
            try
            {
                while (true)
                {
                    if (!_hasNext)
                    {
                        if (_ended) break;
                        if (!ReadNext()) { _ended = true; break; }
                    }
                    // 下一帧到时间了（或者手上还没有帧）：换上去，再读下一帧
                    if (_nextSec <= want || !_hasCurrent)
                    {
                        (_current, _next) = (_next, _current);
                        _currentSec = _nextSec;
                        _hasCurrent = true;
                        _hasNext = false;
                        continue;
                    }
                    break;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"回忆导出：片段读到一半出错：{ex.Message}");
                _ended = true;
            }
            return _hasCurrent ? _current : null;
        }

        private bool ReadNext()
        {
            var target = _next!;
            var recipe = _recipe;
            int w = _reader!.Width, h = _reader.Height;
            var time = _reader.ReadFrame((bmp, _) =>
            {
                using var ds = target.CreateDrawingSession();
                if (recipe is null) ds.DrawImage(bmp);
                else
                {
                    ds.Clear(Windows.UI.Color.FromArgb(255, 0, 0, 0));
                    ds.DrawImage(EditPipeline.Build(bmp, w, h, recipe, applyCrop: true, 1.0, out Windows.Foundation.Size _));
                }
            });
            if (time is not { } t || t.TotalSeconds >= _end) return false;   // 剪过的：到剪的结尾停在最后一帧
            _nextSec = t.TotalSeconds;
            _hasNext = true;
            return true;
        }

        public void Close()
        {
            if (Closed) return;
            Closed = true;
            _reader?.Dispose();
            _reader = null;
            _current?.Dispose();
            _next?.Dispose();
        }
    }
}
