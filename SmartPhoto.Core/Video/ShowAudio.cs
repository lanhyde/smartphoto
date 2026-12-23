using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SmartPhoto.Core.Video;

/// <summary>16 位 PCM 的 WAV 文件里的格式和声音数据在哪儿。</summary>
public readonly record struct WavInfo(int SampleRate, int Channels, int BitsPerSample, int DataOffset, int DataLength)
{
    /// <summary>一共几帧（每帧 = 每个声道一个样本）。</summary>
    public int Frames => DataLength / (Channels * (BitsPerSample / 8));
}

/// <summary>
/// 回忆视频的声音（docs/design/memory-export.md 第 4 节）：曲子先由系统转成 16 位 PCM 的 WAV，
/// 这里读出声音数据，按视频长度截好（短了循环或补静音），在时间表的淡出段音量从 1 线性降到 0（和放映一样）。
/// </summary>
public static class ShowAudio
{
    /// <summary>读 WAV 头：只认 PCM（格式 1 或 WAVE_FORMAT_EXTENSIBLE 里的 PCM）16 位。不是就抛 <see cref="InvalidDataException"/>。</summary>
    public static WavInfo ReadWav(ReadOnlySpan<byte> wav)
    {
        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException(L("不是 WAV 文件"));
        int pos = 12, rate = 0, channels = 0, bits = 0;
        bool fmt = false;
        while (pos + 8 <= wav.Length)
        {
            var id = wav.Slice(pos, 4);
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(wav[(pos + 4)..]);
            int body = pos + 8;
            if (id.SequenceEqual("fmt "u8))
            {
                if (len < 16 || body + 16 > wav.Length) throw new InvalidDataException(L("WAV 格式块不完整"));
                int format = BinaryPrimitives.ReadUInt16LittleEndian(wav[body..]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wav[(body + 2)..]);
                rate = BinaryPrimitives.ReadInt32LittleEndian(wav[(body + 4)..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(wav[(body + 14)..]);
                // 0xFFFE = WAVE_FORMAT_EXTENSIBLE：子格式 GUID 的前两个字节是真正的格式
                if (format == 0xFFFE && len >= 26 && body + 26 <= wav.Length) format = BinaryPrimitives.ReadUInt16LittleEndian(wav[(body + 24)..]);
                if (format != 1 || bits != 16 || channels is < 1 or > 8 || rate <= 0) throw new InvalidDataException(L("仅支持 16 位 PCM 格式的 WAV"));
                fmt = true;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (!fmt) throw new InvalidDataException(L("WAV 中的 data 块位于格式块之前"));
                // 系统写的 WAV 有时长度写成 0 或 0xFFFFFFFF（边写边记）：按文件实际剩下的算
                long dataLen = Math.Min(len, (long)wav.Length - body);
                if (len == 0) dataLen = wav.Length - body;
                int frame = channels * 2;
                return new WavInfo(rate, channels, bits, body, (int)(dataLen / frame * frame));
            }
            pos = body + (int)Math.Min(len + (len & 1), int.MaxValue - body);
        }
        throw new InvalidDataException(L("WAV 中没有音频数据"));
    }

    /// <summary>
    /// 做成视频用的声音：<paramref name="totalSec"/> 秒长（帧数取整）。曲子从头放；比视频短时 <paramref name="loop"/> = true 就从头再接（自己的音乐），
    /// 否则后面补静音。<paramref name="fadeStartSec"/> 到 <paramref name="fadeEndSec"/> 之间音量从 1 线性降到 0，之后静音。
    /// </summary>
    public static short[] Render(ReadOnlySpan<short> source, int channels, int sampleRate, double totalSec,
        double fadeStartSec, double fadeEndSec, bool loop)
    {
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        int frames = FrameCount(totalSec, sampleRate);
        var output = new short[frames * channels];
        int sourceFrames = source.Length / channels;
        if (sourceFrames == 0) return output;

        // 先铺满（循环或者只铺一遍）
        int done = 0;
        do
        {
            int n = Math.Min(sourceFrames, frames - done);
            source[..(n * channels)].CopyTo(output.AsSpan(done * channels));
            done += n;
        } while (loop && done < frames);

        // 淡出
        int fadeFrom = Math.Clamp(FrameCount(fadeStartSec, sampleRate), 0, frames);
        int fadeTo = Math.Clamp(FrameCount(fadeEndSec, sampleRate), fadeFrom, frames);
        int span = fadeTo - fadeFrom;
        for (int f = fadeFrom; f < frames; f++)
        {
            double gain = f >= fadeTo || span == 0 ? 0 : 1 - (f - fadeFrom) / (double)span;
            for (int c = 0; c < channels; c++)
            {
                int i = f * channels + c;
                output[i] = (short)Math.Round(output[i] * gain);
            }
        }
        return output;
    }

    /// <summary>WAV 里的声音数据（16 位）。</summary>
    public static ReadOnlySpan<short> Samples(ReadOnlySpan<byte> wav, WavInfo info) =>
        MemoryMarshal.Cast<byte, short>(wav.Slice(info.DataOffset, info.DataLength));

    /// <summary><paramref name="sec"/> 秒是第几帧（四舍五入）。</summary>
    public static int FrameCount(double sec, int sampleRate) => (int)Math.Round(Math.Max(0, sec) * sampleRate);
}
