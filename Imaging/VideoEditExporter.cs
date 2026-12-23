using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Core.Video;
using Windows.Graphics.DirectX;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace SmartPhoto.Imaging;

/// <param name="Path">做好的文件。</param>
/// <param name="HasAudio">有没有音轨（去掉了声音、原视频没声音、声音读不了都是 false）。</param>
public sealed record VideoEditResult(string Path, int Width, int Height, int Frames, bool HasAudio, TimeSpan Elapsed);

/// <summary>
/// 导出剪辑过的视频（docs/design/video-edit.md 第 7 节）：剪后那一段一帧一帧按配方画（转、裁、调色、滤镜），H.264 + AAC 编成 MP4。
/// <para>
/// 第 0 步（第 15 节）量出来的几件事：
///   · 画好的帧要读回内存再交给编码器：直接交显卡上的画面会偶尔出黑帧。读回来要告诉编码器每行从上往下（否则上下颠倒）；
///   · HEVC 跳过去会落在后面的关键帧上：往前多跳一点，直到读到的第一帧不晚于开头；
///   · 系统读声音时不管文件里的编辑表（iPhone 的声音轨从 2112 个样本开始放），按两轨起点的差把声音挪回来。
/// </para>
/// </summary>
public static class VideoEditExporter
{
    private const int SampleRate = 48000, Channels = 2, AudioChunkFrames = 4800;

    // 交给编码器的内存画面每行多少字节（MF_MT_DEFAULT_STRIDE）：正数 = 从上往下
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");

    /// <summary>
    /// 导出到 <paramref name="outputPath"/>（已经有就替换）。<paramref name="tempDir"/> 放转好的声音，导完删掉。
    /// <paramref name="stamp"/>：写进文件的拍摄时间和位置（null = 不写）。<paramref name="progress"/>：0–1。取消抛 <see cref="OperationCanceledException"/>，做了一半的文件删掉。
    /// </summary>
    public static async Task<VideoEditResult> ExportAsync(string sourcePath, EditRecipe recipe, string outputPath, string tempDir,
        MovieStamp? stamp = null, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        recipe = recipe.ForVideo().Normalized();
        string partial = outputPath + ".partial", raw = outputPath + ".raw.partial";
        string? wav = null;
        try
        {
            using var device = new CanvasDevice();
            using var reader = new VideoFrameReader(sourcePath, 8192, 8192, device);
            var (start, end) = VideoTrim.Range(recipe.Video, reader.Duration.TotalMilliseconds);
            start /= 1000; end /= 1000;
            if (end - start <= 0) throw new InvalidDataException(L("视频无内容"));

            // 声音：0–5%
            short[]? pcm = null;
            if (!recipe.Video.Muted)
            {
                Directory.CreateDirectory(tempDir);
                wav = Path.Combine(tempDir, $"clip-{Guid.NewGuid():N}.wav");
                pcm = await ReadAudioAsync(sourcePath, wav, start, end, ct);
            }
            progress?.Report(0.05);

            var frames = await EncodeAsync(device, reader, recipe, start, end, pcm, raw, new Scaled(progress, 0.05, 0.93), ct);

            // 目录挪到前面、写上拍摄时间和位置：98–100%
            ct.ThrowIfCancellationRequested();
            bool moved;
            using (var input = File.OpenRead(raw))
            using (var output = File.Create(partial))
                moved = Mp4FastStart.Rewrite(input, output, ct, stamp);
            if (moved) File.Delete(raw);
            else { File.Delete(partial); File.Move(raw, partial); }
            File.Move(partial, outputPath, overwrite: true);
            progress?.Report(1);
            return new VideoEditResult(outputPath, frames.Width, frames.Height, frames.Count, pcm is not null, watch.Elapsed);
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
    /// 画好的一帧交给编码器：读回内存再交（第 15 节：直接交显卡上的画面会偶尔出黑帧）。读完画面马上能再用。
    /// 编码的格式要先用 <see cref="MarkTopDown"/> 标好。回忆导出、实况效果导出也用这个。
    /// </summary>
    public static MediaStreamSample ToSample(CanvasRenderTarget target, TimeSpan timestamp) =>
        MediaStreamSample.CreateFromBuffer(target.GetPixelBytes().AsBuffer(), timestamp);

    /// <summary>内存里的 BGRA 每行从上往下（不标的话系统当作从下往上，画面上下颠倒）。</summary>
    public static void MarkTopDown(VideoEncodingProperties bgra) => bgra.Properties[DefaultStride] = bgra.Width * 4;

    /// <summary>
    /// 视频码率（按画面大小）：1080p 约 16 Mbps、4K 约 40 Mbps（第 10 节第 3 条，和手机拍的差不多），720p 约 10 Mbps。
    /// </summary>
    public static uint BitrateFor(int width, int height)
    {
        double px = (double)width * height / (1920.0 * 1080);
        return (uint)Math.Clamp(16e6 * Math.Pow(px, 0.66), 2e6, 48e6);
    }

    /// <summary>帧率写成分数：29.97 → 30000/1001 之类，别的按千分之一。</summary>
    public static (uint Numerator, uint Denominator) FrameRate(double fps)
    {
        foreach (var (n, d) in new (uint, uint)[] { (24000, 1001), (30000, 1001), (60000, 1001) })
            if (Math.Abs(fps - n / (double)d) < 0.02) return (n, d);
        if (fps <= 0 || double.IsNaN(fps)) return (30, 1);
        return ((uint)Math.Round(fps * 1000), 1000);
    }

    /// <summary>
    /// 这一段的声音 → 48 kHz 立体声 PCM。原视频没声音返回 null（不算出错）。
    /// 系统读到的声音比画面晚「声音轨起点 − 画面轨起点」：从后面那么多开始读；挪到了开头前面的补静音。
    /// </summary>
    private static async Task<short[]?> ReadAudioAsync(string source, string wavPath, double start, double end, CancellationToken ct)
    {
        var (videoStart, audioStart) = QuickTimeMetadata.ReadTrackStarts(source);
        double shift = Math.Clamp(audioStart - videoStart, -1, 1);
        double from = start + shift, to = end + shift;
        double pad = Math.Max(0, -from);
        from = Math.Max(0, from);

        var input = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(source)).AsTask(ct);
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(wavPath)!).AsTask(ct);
        var output = await folder.CreateFileAsync(Path.GetFileName(wavPath), CreationCollisionOption.ReplaceExisting).AsTask(ct);
        var profile = MediaEncodingProfile.CreateWav(AudioEncodingQuality.High);
        profile.Audio = AudioEncodingProperties.CreatePcm(SampleRate, Channels, 16);
        var transcoder = new MediaTranscoder { TrimStartTime = TimeSpan.FromSeconds(from), TrimStopTime = TimeSpan.FromSeconds(to) };
        PrepareTranscodeResult prep;
        try { prep = await transcoder.PrepareFileTranscodeAsync(input, output, profile).AsTask(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Debug.WriteLine($"剪辑导出：没有声音：{ex.Message}");
            return null;
        }
        if (!prep.CanTranscode)
        {
            Debug.WriteLine($"剪辑导出：没有声音：{prep.FailureReason}");
            return null;
        }
        await prep.TranscodeAsync().AsTask(ct);

        var bytes = await File.ReadAllBytesAsync(wavPath, ct);
        var info = ShowAudio.ReadWav(bytes);
        if (info.SampleRate != SampleRate || info.Channels != Channels) throw new InvalidDataException(L("转换后的 WAV 格式不正确"));
        var samples = ShowAudio.Samples(bytes, info);
        int padSamples = ShowAudio.FrameCount(pad, SampleRate) * Channels;
        int want = ShowAudio.FrameCount(end - start, SampleRate) * Channels;
        var pcm = new short[want];
        samples[..Math.Min(samples.Length, Math.Max(0, want - padSamples))].CopyTo(pcm.AsSpan(Math.Min(padSamples, want)));
        return pcm;
    }

    private static async Task<(int Width, int Height, int Count)> EncodeAsync(CanvasDevice device, VideoFrameReader reader, EditRecipe recipe,
        double start, double end, short[]? pcm, string path, IProgress<double> progress, CancellationToken ct)
    {
        int w = reader.Width, h = reader.Height;
        var size = EditPipeline.OutputSize(w, h, recipe.Geometry, applyCrop: true);
        int ow = Math.Max(2, (int)Math.Round(size.Width) / 2 * 2), oh = Math.Max(2, (int)Math.Round(size.Height) / 2 * 2);
        double fps = reader.Fps > 0 ? reader.Fps : 30;
        double half = 0.5 / fps;
        var (num, den) = FrameRate(fps);

        SeekTo(reader, start, fps);

        var video = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)ow, (uint)oh);
        video.FrameRate.Numerator = num;
        video.FrameRate.Denominator = den;
        MarkTopDown(video);
        var videoDesc = new VideoStreamDescriptor(video);
        var mss = pcm is null
            ? new MediaStreamSource(videoDesc)
            : new MediaStreamSource(videoDesc, new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(SampleRate, Channels, 16)));
        mss.Duration = TimeSpan.FromSeconds(end - start);
        mss.BufferTime = TimeSpan.Zero;

        byte[]? audio = pcm is null ? null : MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
        int nextChunk = 0, count = 0;
        bool done = false;
        TimeSpan? first = null;
        Exception? error = null;
        var endTs = TimeSpan.FromSeconds(end);
        var frameDuration = TimeSpan.FromSeconds(1 / fps);
        using var target = new CanvasRenderTarget(device, ow, oh, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
        var black = Windows.UI.Color.FromArgb(255, 0, 0, 0);

        mss.SampleRequested += (_, e) =>
        {
            var request = e.Request;
            if (ct.IsCancellationRequested || error is not null) return;   // 不给样本 = 流结束；外面再按取消 / 出错处理
            try
            {
                if (request.StreamDescriptor is AudioStreamDescriptor)
                {
                    const int chunkBytes = AudioChunkFrames * Channels * 2;
                    long at = (long)nextChunk * chunkBytes;
                    if (audio is null || at >= audio.Length) return;
                    int len = (int)Math.Min(chunkBytes, audio.Length - at);
                    var s = MediaStreamSample.CreateFromBuffer(audio.AsBuffer((int)at, len),
                        TimeSpan.FromTicks((long)(nextChunk * (double)AudioChunkFrames / SampleRate * TimeSpan.TicksPerSecond)));
                    s.Duration = TimeSpan.FromTicks((long)(len / (Channels * 2.0) / SampleRate * TimeSpan.TicksPerSecond));
                    nextChunk++;
                    request.Sample = s;
                    return;
                }
                if (done) return;
                MediaStreamSample? sample = null;
                while (sample is null)
                {
                    var ts = reader.ReadFrame((bmp, t) =>
                    {
                        if (t.TotalSeconds < start - half || t >= endTs) return;
                        var image = EditPipeline.Build(bmp, w, h, recipe, applyCrop: true, 1.0, out Windows.Foundation.Size _);
                        using (var ds = target.CreateDrawingSession())
                        {
                            ds.Clear(black);
                            ds.DrawImage(image);
                        }
                        first ??= t;
                        // 读回内存再交（见类说明）：画面马上能画下一帧
                        sample = ToSample(target, t - first.Value);
                        sample.Duration = frameDuration;
                        count++;
                    });
                    if (ts is null || ts >= endTs) { if (sample is null) { done = true; return; } break; }
                }
                request.Sample = sample;
                if (count % 15 == 0) progress.Report(count / fps / (end - start));
            }
            catch (Exception ex) { error = ex; }
        };

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        profile.Video!.Width = (uint)ow;
        profile.Video.Height = (uint)oh;
        profile.Video.Bitrate = BitrateFor(ow, oh);
        profile.Video.FrameRate.Numerator = num;
        profile.Video.FrameRate.Denominator = den;
        profile.Audio = pcm is null ? null : AudioEncodingProperties.CreateAac(SampleRate, Channels, 192_000);

        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(Path.GetFullPath(path))!).AsTask(ct);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), CreationCollisionOption.ReplaceExisting).AsTask(ct);
        using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite).AsTask(ct))
        {
            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
            var prep = await transcoder.PrepareMediaStreamSourceTranscodeAsync(mss, stream, profile).AsTask(ct);
            if (!prep.CanTranscode) throw new InvalidOperationException(L($"无法编码：{prep.FailureReason}"));
            await prep.TranscodeAsync().AsTask(ct);
        }
        ct.ThrowIfCancellationRequested();
        if (error is not null) throw new InvalidOperationException(L("绘制帧时出错"), error);
        if (count == 0) throw new InvalidDataException(L("未读取到任何帧"));
        return (ow, oh, count);
    }

    /// <summary>
    /// 跳到 <paramref name="start"/> 秒前面，接着读就是开头那一帧。
    /// 有的视频（HEVC）跳过去会落在后面的关键帧上：往前多跳（1、2、4……秒），直到读到的第一帧不晚于开头。
    /// </summary>
    public static void SeekTo(VideoFrameReader reader, double start, double fps)
    {
        double back = 0.001, half = 0.5 / Math.Max(1, fps);
        while (true)
        {
            reader.Seek(TimeSpan.FromSeconds(Math.Max(0, start - back)));
            var t = reader.ReadFrame(null);
            if (t is null || t.Value.TotalSeconds <= start + half || start - back <= 0) break;
            back = back < 1 ? 1 : back * 2;
        }
        reader.Seek(TimeSpan.FromSeconds(Math.Max(0, start - back)));
    }

    private sealed class Scaled(IProgress<double>? inner, double from, double span) : IProgress<double>
    {
        public void Report(double value) => inner?.Report(from + span * Math.Clamp(value, 0, 1));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
