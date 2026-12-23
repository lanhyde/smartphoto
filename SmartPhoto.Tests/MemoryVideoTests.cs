using System.Buffers.Binary;
using System.Text;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Core.Video;

namespace SmartPhoto.Tests;

/// <summary>回忆导出成视频的 Core 部分（docs/design/memory-export.md）：每一帧画什么、声音、MP4 的 moov 挪到前面。</summary>
public sealed class MemoryVideoTests
{
    // 标题卡 2 秒，三张各 3 秒，11 秒结束、最后 2 秒淡出音乐
    private static readonly ShowTimeline s_tl = new(2.0, [2.0, 5.0, 8.0], 11.0, 2.0);

    // ---------------- ShowFrames ----------------

    [Fact]
    public void Frames_LengthIsTimelinePlusEndFade()
    {
        var f = new ShowFrames(s_tl, fps: 30);
        Assert.Equal(12.0, f.TotalSec, 9);
        Assert.Equal(360, f.FrameCount);
        Assert.Equal(1.5, f.TimeOf(45), 9);
        Assert.Equal(0, new ShowFrames(new ShowTimeline(0, [], 0, 0)).FrameCount);
    }

    [Fact]
    public void Frames_TitleCard_FadesInThenCrossfadesIntoFirstPhoto()
    {
        var f = new ShowFrames(s_tl);
        var start = f.AtTime(0);
        Assert.Empty(start.Layers);                     // 封面从 0 淡入：第一帧还看不见
        Assert.Equal(0, start.TitleOpacity, 9);

        var title = f.AtTime(1.0);
        var cover = Assert.Single(title.Layers);
        Assert.Equal(-1, cover.Slide);
        Assert.Equal(1, cover.Opacity, 9);
        Assert.Equal(1, title.TitleOpacity, 9);

        // 第一张淡入到一半：封面和第一张交叉淡化，加起来不透明（不会闪黑）
        var mid = f.AtTime(2.0 + ShowFrames.SlideFade / 2);
        Assert.Equal([-1, 0], mid.Layers.Select(l => l.Slide));
        Assert.Equal(1, mid.Layers.Sum(l => l.Opacity), 9);
        Assert.True(mid.Layers[1].Opacity > 0.5);       // 缓出：新的一张先快后慢
        Assert.InRange(mid.TitleOpacity, 0.01, 0.99);
        Assert.Equal(0, f.AtTime(2.0 + ShowFrames.TitleFade).TitleOpacity, 9);

        // 每一帧都不会整个黑掉（结尾变黑以前）
        for (int i = 1; i < f.FrameCount; i++)
        {
            var fr = f.At(i);
            if (f.TimeOf(i) >= ShowFrames.SlideFade && f.TimeOf(i) < s_tl.EndSec)
                Assert.Equal(1, fr.Layers.Sum(l => l.Opacity), 6);
        }
    }

    [Fact]
    public void Frames_KenBurns_MatchesShowNumbering_AndNeverShowsEdges()
    {
        var f = new ShowFrames(s_tl);
        // 第 i 张用 KenBurns.For(i + 1)（封面是 0），刚开始时在起点、长度 = 放多久 + 2 × 淡入
        var k1 = KenBurns.For(1);
        var just = f.AtTime(2.0 + 1e-6).Layers.Single(l => l.Slide == 0);
        Assert.Equal(k1.StartScale, just.Scale, 5);
        var at = f.AtTime(4.0).Layers.Single();
        double p = 2.0 / (3.0 + 2 * ShowFrames.SlideFade);
        Assert.Equal(k1.StartScale + (k1.EndScale - k1.StartScale) * p, at.Scale, 9);
        Assert.Equal(k1.StartX + (k1.EndX - k1.StartX) * p, at.OffsetX, 9);

        var k0 = KenBurns.For(0);
        Assert.Equal(k0.StartScale + (k0.EndScale - k0.StartScale) * (1.0 / (2.0 + 2 * ShowFrames.SlideFade)),
            f.AtTime(1.0).Layers.Single().Scale, 9);

        for (int i = 0; i < f.FrameCount; i++)
            foreach (var l in f.At(i).Layers)
                Assert.True(KenBurns.Covers(l.Scale, l.OffsetX, l.OffsetY), $"第 {i} 帧第 {l.Slide} 张露边");
    }

    [Fact]
    public void Frames_End_FreezesKenBurnsAndFadesToBlack_CreditInLastThreeSeconds()
    {
        var f = new ShowFrames(s_tl, credit: true);
        var atEnd = f.AtTime(11.0).Layers.Single();
        var later = f.AtTime(11.6).Layers.Single();
        Assert.Equal(2, later.Slide);
        Assert.Equal(atEnd.Scale, later.Scale, 9);      // 结束以后推拉停住
        Assert.Equal(0, f.AtTime(10.9).Black, 9);
        Assert.Equal(ShowFrames.Ease(0.5), f.AtTime(11.5).Black, 9);
        Assert.Equal(1, f.AtTime(12.0).Black, 9);

        Assert.Equal(0, f.AtTime(8.9).CreditOpacity, 9);   // 总长 12 秒：9 秒起
        Assert.Equal(ShowFrames.Ease(0.5), f.AtTime(9.25).CreditOpacity, 9);
        Assert.Equal(1, f.AtTime(10).CreditOpacity, 9);
        Assert.Equal(0, new ShowFrames(s_tl, credit: false).AtTime(10).CreditOpacity, 9);
    }

    [Fact]
    public void Frames_SlidesNeeded_IncludesWhatIsAboutToAppear()
    {
        var f = new ShowFrames(s_tl);
        Assert.Equal([-1], f.SlidesNeeded(1.0));
        Assert.Equal([-1, 0], f.SlidesNeeded(1.0, lookAhead: 1.5));
        Assert.Equal([0, 1], f.SlidesNeeded(5.1));
        Assert.Equal([1, 2], f.SlidesNeeded(6.0, lookAhead: 2.5));
    }

    [Fact]
    public void Frames_FollowMusicFitterTimeline_EveryPhotoShownFully()
    {
        var track = new MusicTrack
        {
            Id = "a", Title = "a", Artist = "Kevin MacLeod", Mood = MusicMood.Warm, File = "a.m4a", Bpm = 96, DurationSec = 200,
            FirstBeatSec = 0.4, Source = "", License = "CC BY 4.0", LicenseUrl = "", Credit = "",
        };
        var tl = MusicFitter.Fit(track, 20);
        var f = new ShowFrames(tl, fps: 30, credit: true);
        Assert.Equal((int)Math.Round((tl.EndSec + ShowFrames.EndFade) * 30), f.FrameCount);
        for (int i = 0; i < tl.PhotoCount; i++)
        {
            var mid = f.AtTime(tl.SlideStarts[i] + tl.DurationOf(i) / 2);
            var layer = Assert.Single(mid.Layers);
            Assert.Equal(i, layer.Slide);
            Assert.Equal(1, layer.Opacity, 9);
        }
    }

    // ---------------- 声音 ----------------

    private static byte[] Wav(int rate, int channels, short[] samples, bool extensible = false, bool listChunk = false, uint? dataLen = null)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(0); w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(extensible ? 40 : 16);
        w.Write((ushort)(extensible ? 0xFFFE : 1)); w.Write((ushort)channels); w.Write(rate);
        w.Write(rate * channels * 2); w.Write((ushort)(channels * 2)); w.Write((ushort)16);
        if (extensible)
        {
            w.Write((ushort)22); w.Write((ushort)16); w.Write(3u);
            w.Write((ushort)1); w.Write(new byte[14]);   // 子格式 GUID：PCM
        }
        if (listChunk) { w.Write("LIST"u8); w.Write(5); w.Write("abcde"u8); w.Write((byte)0); }   // 单数长度后面补一个字节
        w.Write("data"u8);
        w.Write(dataLen ?? (uint)(samples.Length * 2));
        foreach (var s in samples) w.Write(s);
        return ms.ToArray();
    }

    [Fact]
    public void ReadWav_FindsFormatAndData()
    {
        short[] samples = [1, 2, 3, 4, 5, 6];
        foreach (var (ext, list, len) in new (bool, bool, uint?)[] { (false, false, null), (true, true, null), (false, true, 0xFFFFFFFF), (false, false, 0) })
        {
            var wav = Wav(48000, 2, samples, ext, list, len);
            var info = ShowAudio.ReadWav(wav);
            Assert.Equal((48000, 2, 16), (info.SampleRate, info.Channels, info.BitsPerSample));
            Assert.Equal(3, info.Frames);
            Assert.Equal(samples, ShowAudio.Samples(wav, info).ToArray());
        }
        Assert.Throws<InvalidDataException>(() => ShowAudio.ReadWav("RIFF0000WAVE"u8));
        var floatWav = Wav(48000, 2, samples);
        floatWav[20] = 3;   // 格式 3 = 浮点
        Assert.Throws<InvalidDataException>(() => ShowAudio.ReadWav(floatWav));
        Assert.Throws<InvalidDataException>(() => ShowAudio.ReadWav(Encoding.ASCII.GetBytes("not a wav file at all")));
    }

    [Fact]
    public void Render_LoopsOrPadsAndFadesOutLinearly()
    {
        const int rate = 1000;
        var source = Enumerable.Repeat((short)1000, rate * 2).ToArray();   // 1 秒立体声
        var looped = ShowAudio.Render(source, 2, rate, totalSec: 3.0, fadeStartSec: 2.0, fadeEndSec: 3.0, loop: true);
        Assert.Equal(3000 * 2, looped.Length);
        Assert.Equal(1000, looped[1500 * 2]);            // 第二遍
        Assert.Equal(1000, looped[1999 * 2 + 1]);
        Assert.Equal(500, looped[2500 * 2]);             // 淡出一半
        Assert.Equal(1, looped[2999 * 2]);               // 快到 0

        var padded = ShowAudio.Render(source, 2, rate, 3.0, 2.0, 3.0, loop: false);
        Assert.Equal(1000, padded[999 * 2]);
        Assert.Equal(0, padded[1000 * 2]);               // 曲子完了：静音

        var early = ShowAudio.Render(source, 2, rate, 3.0, 0.5, 0.8, loop: true);
        Assert.Equal(1000, early[499 * 2]);
        Assert.All(early.Skip(800 * 2), s => Assert.Equal(0, s));   // 淡出完以后静音

        Assert.Equal(3000 * 2, ShowAudio.Render([], 2, rate, 3.0, 2, 3, true).Length);
    }

    // ---------------- MP4 的 moov 挪到前面 ----------------

    private static byte[] BoxBytes(string type, params byte[][] body)
    {
        int len = 8 + body.Sum(b => b.Length);
        var buf = new byte[len];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)len);
        Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        int at = 8;
        foreach (var b in body) { b.CopyTo(buf, at); at += b.Length; }
        return buf;
    }

    private static byte[] OffsetTable(string type, IEnumerable<long> offsets)
    {
        var list = offsets.ToList();
        int width = type == "stco" ? 4 : 8;
        var body = new byte[8 + list.Count * width];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), (uint)list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            if (width == 4) BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(8 + i * 4), (uint)list[i]);
            else BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(8 + i * 8), (ulong)list[i]);
        }
        return BoxBytes(type, body);
    }

    private static byte[] Trak(byte[] table) =>
        BoxBytes("trak", BoxBytes("tkhd", new byte[12]), BoxBytes("mdia", BoxBytes("minf", BoxBytes("stbl", BoxBytes("stsd", new byte[8]), table))));

    /// <summary>ftyp、free、mdat（里面是 0..255 循环的字节）、moov（两条轨：一条 stco、一条 co64，指向 mdat 里的几处）。</summary>
    private static (byte[] File, long[] Offsets) SlowStartFile(bool largeMdatHeader = false, long? badOffset = null)
    {
        var ftyp = BoxBytes("ftyp", "isom"u8.ToArray(), new byte[4]);
        var free = BoxBytes("free", new byte[3]);
        var payload = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7 % 251)).ToArray();
        byte[] mdat;
        if (largeMdatHeader)
        {
            mdat = new byte[16 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(mdat, 1);
            "mdat"u8.CopyTo(mdat.AsSpan(4));
            BinaryPrimitives.WriteUInt64BigEndian(mdat.AsSpan(8), (ulong)mdat.Length);
            payload.CopyTo(mdat, 16);
        }
        else mdat = BoxBytes("mdat", payload);
        long dataAt = ftyp.Length + free.Length + (largeMdatHeader ? 16 : 8);
        long[] offsets = [dataAt, dataAt + 100, dataAt + 1234, dataAt + 4999];
        var moov = BoxBytes("moov", BoxBytes("mvhd", new byte[20]),
            Trak(OffsetTable("stco", badOffset is { } b ? [b] : offsets[..2])), Trak(OffsetTable("co64", offsets[2..])));
        return ([.. ftyp, .. free, .. mdat, .. moov], offsets);
    }

    private static List<long> ReadOffsets(byte[] file)
    {
        var result = new List<long>();
        foreach (var type in new[] { "stco", "co64" })
        {
            int at = file.AsSpan().IndexOf(Encoding.ASCII.GetBytes(type));
            uint count = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at + 8));
            for (int i = 0; i < count; i++)
                result.Add(type == "stco"
                    ? BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(at + 12 + i * 4))
                    : (long)BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(at + 12 + i * 8)));
        }
        return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FastStart_MovesMoovBeforeMdat_OffsetsStillPointAtSameData(bool largeMdatHeader)
    {
        var (file, offsets) = SlowStartFile(largeMdatHeader);
        Assert.False(Mp4FastStart.IsFastStart(new MemoryStream(file)));
        var output = new MemoryStream();
        Assert.True(Mp4FastStart.Rewrite(new MemoryStream(file), output));
        var result = output.ToArray();
        Assert.Equal(file.Length, result.Length);
        Assert.True(Mp4FastStart.IsFastStart(new MemoryStream(result)));
        // 顺序：ftyp free moov mdat
        Assert.Equal("ftyp", Encoding.ASCII.GetString(result, 4, 4));
        int moovAt = result.AsSpan().IndexOf("moov"u8) - 4, mdatAt = result.AsSpan().IndexOf("mdat"u8) - 4;
        Assert.True(moovAt < mdatAt);

        var moved = ReadOffsets(result);
        Assert.Equal(offsets.Length, moved.Count);
        for (int i = 0; i < offsets.Length; i++)
            Assert.Equal(file[offsets[i]], result[moved[i]]);
        long moovSize = mdatAt - moovAt;   // 数据整体往后挪了 moov 那么长
        Assert.All(moved.Zip(offsets), p => Assert.Equal(p.Second + moovSize, p.First));
    }

    [Fact]
    public void FastStart_AlreadyFastOrOffsetsTooBig_LeavesFileAlone()
    {
        var (file, _) = SlowStartFile();
        var fast = new MemoryStream();
        Mp4FastStart.Rewrite(new MemoryStream(file), fast);
        var again = new MemoryStream();
        Assert.False(Mp4FastStart.Rewrite(new MemoryStream(fast.ToArray()), again));
        Assert.Equal(0, again.Length);

        var (big, _) = SlowStartFile(badOffset: uint.MaxValue - 10);
        var output = new MemoryStream();
        Assert.False(Mp4FastStart.Rewrite(new MemoryStream(big), output));
        Assert.Equal(0, output.Length);

        Assert.False(Mp4FastStart.Rewrite(new MemoryStream(BoxBytes("ftyp", new byte[8])), new MemoryStream()));
        var broken = (byte[])file.Clone();
        int moovStart = file.AsSpan().IndexOf("moov"u8) - 4;
        BinaryPrimitives.WriteUInt32BigEndian(broken.AsSpan(moovStart + 8), 0xFFFFFF);   // moov 里第一个盒子（mvhd）长度不对
        Assert.ThrowsAny<Exception>(() => Mp4FastStart.Rewrite(new MemoryStream(broken), new MemoryStream()));
    }
}
