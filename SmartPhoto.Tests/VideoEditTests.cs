using System.Buffers.Binary;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Core.Video;
using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Sidecar;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Tests.Support.QuickTimeBuilder;

namespace SmartPhoto.Tests;

/// <summary>简单视频编辑的 Core 部分（docs/design/video-edit.md）：配方里的剪头尾 / 去掉声音、时间计算、存一帧为照片、粘贴。</summary>
public sealed class VideoEditTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private static readonly EditRecipe Trimmed = new()
    {
        Video = new VideoSettings { TrimStartMs = 2000, TrimEndMs = 9500, Muted = true },
    };

    // ---------------- 配方 ----------------

    [Fact]
    public void Video_IsAnEdit_WritesVersion6_AndRoundTrips()
    {
        Assert.False(Trimmed.IsIdentity);
        Assert.False(new EditRecipe { Video = new VideoSettings { Muted = true } }.IsIdentity);
        Assert.True(new EditRecipe { Video = VideoSettings.None }.IsIdentity);

        var json = EditRecipeJson.Serialize(Trimmed);
        Assert.Contains("\"v\":6", json);
        Assert.Contains("\"trimStartMs\":2000", json);
        Assert.Contains("\"muted\":true", json);
        Assert.Equal(Trimmed, EditRecipeJson.Parse(json));

        // 没剪也没去掉声音的配方不写 video，版本不变（哈希不变，缩略图不用重做）
        var plain = new EditRecipe { Adjust = new Adjustments { Exposure = 0.3 } };
        Assert.DoesNotContain("video", EditRecipeJson.Serialize(plain));
        Assert.Equal(1, EditRecipeJson.VersionOf(plain));
        Assert.Equal(6, EditRecipeJson.VersionOf(plain with { Video = Trimmed.Video }));
    }

    [Fact]
    public void OnlyEndTrimmed_RoundTrips()
    {
        var r = new EditRecipe { Video = new VideoSettings { TrimEndMs = 4000 } };
        var back = EditRecipeJson.Parse(EditRecipeJson.Serialize(r));
        Assert.Null(back.Video.TrimStartMs);
        Assert.Equal(4000, back.Video.TrimEndMs);
        Assert.False(back.Video.Muted);
    }

    [Fact]
    public void Normalized_DropsZeroStart_AndKeepsHalfSecond()
    {
        var v = new VideoSettings { TrimStartMs = 0, TrimEndMs = 100 }.Normalized();
        Assert.Null(v.TrimStartMs);
        Assert.Equal(VideoTrim.MinMs, v.TrimEndMs);

        v = new VideoSettings { TrimStartMs = 3000, TrimEndMs = 3100 }.Normalized();
        Assert.Equal(3500, v.TrimEndMs);
        Assert.Null(new VideoSettings { TrimStartMs = -5 }.Normalized().TrimStartMs);
    }

    [Fact]
    public void OlderProgram_SeesVersion6AsNewer()
    {
        // 版本 5 的程序读到 6 会抛 NotSupportedException（不覆盖）；这里用 9 模拟「比现在新」（7 是上色，8 是分色调节，docs/design/hsl.md）
        Assert.Throws<NotSupportedException>(() => EditRecipeJson.Parse("{\"v\":9}"));
        Assert.Equal(8, EditRecipe.CurrentVersion);
    }

    [Fact]
    public void ForVideo_DropsPhotoOnlyParts()
    {
        var r = new EditRecipe
        {
            KeyFrameMs = 300,
            LiveEffect = LiveEffect.Loop,
            Retouch = new RetouchSettings { Strokes = [new RetouchStroke { Points = [0.1, 0.1, 0.2, 0.2], Radius = 0.05 }] },
            Adjust = new Adjustments { Warmth = 0.4 },
            Video = Trimmed.Video,
        }.ForVideo();
        Assert.Null(r.KeyFrameMs);
        Assert.Equal(LiveEffect.Live, r.LiveEffect);
        Assert.True(r.Retouch.IsIdentity);
        Assert.Equal(0.4, r.Adjust.Warmth);
        Assert.Equal(Trimmed.Video, r.Video);
    }

    [Fact]
    public void NeedsVideoDrawing_OnlyForGeometryAdjustFilter()
    {
        Assert.False(Trimmed.NeedsVideoDrawing);
        Assert.True(Trimmed with { Geometry = new GeometrySettings { QuarterTurns = 1 } } is { NeedsVideoDrawing: true });
        Assert.True(Trimmed with { Filter = new FilterSettings { Name = "vivid", Intensity = 1 } } is { NeedsVideoDrawing: true });
    }

    [Fact]
    public void Sidecar_KeepsTrimAndMute()
    {
        var data = new SidecarData(new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc), Edit: Trimmed);
        var json = SidecarFile.Serialize(data);
        Assert.Contains("trimEndMs", json);
        var (status, back) = SidecarFile.Parse(json);
        Assert.Equal(SidecarReadStatus.Ok, status);
        Assert.Equal(Trimmed.Video, back!.Edit!.Video);
        Assert.True(back.SameContent(data));
        Assert.False(back.SameContent(data with { Edit = Trimmed with { Video = Trimmed.Video with { Muted = false } } }));
    }

    // ---------------- 时间计算 ----------------

    [Fact]
    public void Range_ClampsToDuration()
    {
        Assert.Equal((0.0, 10000.0), VideoTrim.Range(VideoSettings.None, 10000));
        Assert.Equal((2000.0, 9500.0), VideoTrim.Range(Trimmed.Video, 10000));
        // 视频比记的结尾短（换了文件之类）：夹到时长
        Assert.Equal((2000.0, 6000.0), VideoTrim.Range(Trimmed.Video, 6000));
        // 开头超出：留最后 0.5 秒
        Assert.Equal((1500.0, 2000.0), VideoTrim.Range(Trimmed.Video, 2000));
        // 本来就不到 0.5 秒：整段
        Assert.Equal((0.0, 300.0), VideoTrim.Range(Trimmed.Video, 300));
        Assert.Equal(7500, VideoTrim.DurationMs(Trimmed.Video, 10000));
    }

    [Fact]
    public void Set_ClampsAndDropsUntrimmedEnds()
    {
        var v = VideoTrim.Set(VideoSettings.None with { Muted = true }, 1234.6, 8000.2, 10000);
        Assert.Equal(1235, v.TrimStartMs);
        Assert.Equal(8000, v.TrimEndMs);
        Assert.True(v.Muted);

        // 拖回到头和尾：两头都是 null，配方回到「没改」
        var back = VideoTrim.Set(v with { Muted = false }, 0.4, 9999.5, 10000);
        Assert.True(back.IsIdentity);

        // 两个把手挤在一起：至少隔 0.5 秒
        var tight = VideoTrim.Set(VideoSettings.None, 5000, 5100, 10000);
        Assert.Equal(5000, tight.TrimStartMs);
        Assert.Equal(5500, tight.TrimEndMs);

        // 开头拖到最后
        var late = VideoTrim.Set(VideoSettings.None, 20000, 30000, 10000);
        Assert.Equal(9500, late.TrimStartMs);
        Assert.Null(late.TrimEndMs);
    }

    [Fact]
    public void ToSource_AndToTrimmed_AreInverse()
    {
        Assert.Equal(2000, VideoTrim.ToSource(Trimmed.Video, 10000, 0));
        Assert.Equal(5000, VideoTrim.ToSource(Trimmed.Video, 10000, 3000));
        Assert.Equal(9500, VideoTrim.ToSource(Trimmed.Video, 10000, 99999));   // 夹到结尾
        Assert.Equal(3000, VideoTrim.ToTrimmed(Trimmed.Video, 10000, 5000));
        Assert.Equal(0, VideoTrim.ToTrimmed(Trimmed.Video, 10000, 100));       // 在剪掉的部分：夹到开头
        Assert.Equal(7500, VideoTrim.ToTrimmed(Trimmed.Video, 10000, 9900));
    }

    [Theory]
    [InlineData(1010, 30, 1000)]
    [InlineData(1020, 30, 1033.3333)]
    [InlineData(1010, 29.97, 1001.0010)]
    [InlineData(-5, 30, 0)]
    [InlineData(1234, 0, 1234)]
    public void SnapToFrame(double ms, double fps, double expected) =>
        Assert.Equal(expected, VideoTrim.SnapToFrame(ms, fps), 3);

    [Fact]
    public void Filmstrip_CountAndTimes()
    {
        Assert.Equal(10, VideoTrim.FilmstripCount(5000));
        Assert.Equal(15, VideoTrim.FilmstripCount(45000));
        Assert.Equal(20, VideoTrim.FilmstripCount(889000));
        Assert.Equal(500, VideoTrim.FilmstripTime(0, 10, 10000));
        Assert.Equal(9500, VideoTrim.FilmstripTime(9, 10, 10000));
    }

    // ---------------- 存这一帧为照片 ----------------

    [Theory]
    [InlineData(0, "0m00s")]
    [InlineData(12999, "0m12s")]
    [InlineData(754000, "12m34s")]
    [InlineData(3723000, "1h02m03s")]
    public void Stamp(double ms, string expected) => Assert.Equal(expected, VideoFramePhoto.Stamp(ms));

    [Fact]
    public void FileName_AddsNumberWhenTaken()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "IMG_0236_帧_0m12s.jpg", "IMG_0236_帧_0m12s_2.JPG" };
        Assert.Equal("IMG_0236_帧_0m05s.jpg", VideoFramePhoto.FileName("IMG_0236.MOV", 5200, taken.Contains));
        Assert.Equal("IMG_0236_帧_0m12s_3.jpg", VideoFramePhoto.FileName("IMG_0236.MOV", 12400, taken.Contains));
    }

    [Fact]
    public void TakenAt_AddsPosition()
    {
        var t = new DateTime(2026, 5, 1, 18, 30, 0);
        Assert.Equal(new DateTime(2026, 5, 1, 18, 30, 12, 500), VideoFramePhoto.TakenAt(t, 12500));
    }

    // ---------------- 粘贴（第 10 节第 7 条） ----------------

    private static readonly EditRecipe VideoLook = new()
    {
        Adjust = new Adjustments { Exposure = 0.5 },
        Filter = new FilterSettings { Name = "vivid", Intensity = 0.7 },
        Geometry = new GeometrySettings { QuarterTurns = 1, FlipHorizontal = true, Straighten = 4, Crop = new CropRect { X = 0.2, Y = 0.2, Width = 0.5, Height = 0.5 } },
        Video = new VideoSettings { TrimStartMs = 100, Muted = true },
    };

    [Fact]
    public void WithLookAndTurnOf_TakesTurnButNotCropStraightenOrTrim()
    {
        var mine = new EditRecipe
        {
            Geometry = new GeometrySettings { Straighten = -2, Crop = new CropRect { X = 0, Y = 0, Width = 0.8, Height = 0.8 } },
            Video = new VideoSettings { TrimEndMs = 7000 },
        };
        var r = mine.WithLookAndTurnOf(VideoLook);
        Assert.Equal(VideoLook.Adjust, r.Adjust);
        Assert.Equal(VideoLook.Filter, r.Filter);
        Assert.Equal(1, r.Geometry.QuarterTurns);
        Assert.True(r.Geometry.FlipHorizontal);
        Assert.Equal(-2, r.Geometry.Straighten);
        Assert.Equal(mine.Geometry.Crop, r.Geometry.Crop);
        Assert.Equal(mine.Video, r.Video);

        // 照片之间（以及照片和视频之间）还是只粘调节和滤镜
        var photo = mine.WithLookOf(VideoLook);
        Assert.Equal(0, photo.Geometry.QuarterTurns);
        Assert.Equal(mine.Video, photo.Video);
    }

    [Fact]
    public async Task Apply_VideoToVideo_TakesTurn_PhotoTargetsDoNot()
    {
        foreach (var n in new[] { "A", "B" }) _dir.Write($@"lib\{n}.JPG", JunkJpeg);
        var db = new LibraryDatabase(_dir.File("library.db"));
        db.AddFolder(_dir.File("lib"));
        await new LibraryScanner(db).ScanAsync();
        var s = db.LoadSidecarStates(db.GetFolders()[0].Id);
        long a = s["A.JPG"].Id, b = s["B.JPG"].Id;
        db.SaveEdit(a, new EditRecipe { Video = new VideoSettings { TrimEndMs = 3000 } });

        // 把 A 当作视频：拷的也是视频 → A 带上转 90° 和翻转，剪头尾留着；B 是照片 → 只有调色
        var result = EditPaste.Apply(db, [a, b], VideoLook, isVideo: id => id == a, fromVideo: true);
        Assert.Equal(2, result.Applied.Count);
        var ra = db.GetEdit(a)!;
        Assert.Equal(1, ra.Geometry.QuarterTurns);
        Assert.Equal(3000, ra.Video.TrimEndMs);
        Assert.Null(ra.Video.TrimStartMs);
        Assert.False(ra.Video.Muted);
        Assert.True(ra.Geometry.Crop.IsFull);
        var rb = db.GetEdit(b)!;
        Assert.Equal(0, rb.Geometry.QuarterTurns);
        Assert.Equal(0.5, rb.Adjust.Exposure);

        // 拷的是照片：视频也只粘调色
        EditPaste.Undo(db, result);
        EditPaste.Apply(db, [a], VideoLook, isVideo: _ => true, fromVideo: false);
        Assert.Equal(0, db.GetEdit(a)!.Geometry.QuarterTurns);

        // 撤销回到原来的剪头尾
        Assert.Equal(new VideoSettings { TrimEndMs = 3000 }, EditPaste.Apply(db, [a], EditRecipe.Identity, _ => true, true).Applied[0].Before!.Video);
    }

    // ---------------- 两轨的起点、写拍摄时间和位置（第 2 步） ----------------

    private static byte[] Track(string handler, uint mediaScale, int? mediaTime, uint emptyMovieUnits = 0, uint chunkOffset = 0)
    {
        var entries = new List<byte[]>();
        if (emptyMovieUnits > 0) entries.Add([.. U32(emptyMovieUnits), .. I32(-1), .. U32(0x10000)]);
        if (mediaTime is { } mt) entries.Add([.. U32(1000), .. I32(mt), .. U32(0x10000)]);
        var elst = Box("elst", [0, 0, 0, 0], U32((uint)entries.Count), [.. entries.SelectMany(e => e)]);
        var mdhd = Box("mdhd", new byte[12], U32(mediaScale), U32(1000), new byte[4]);
        var hdlr = Box("hdlr", new byte[8], Utf(handler), new byte[12], [0]);
        var stco = Box("stco", new byte[4], U32(1), U32(chunkOffset));
        return Box("trak", Box("tkhd", new byte[84]), Box("edts", elst),
            Box("mdia", mdhd, hdlr, Box("minf", Box("stbl", stco))));
    }

    /// <summary>ftyp、mdat（一段数据）、moov（画面轨从 0 开始、声音轨从 2112 / 48000 开始），moov 在后面（系统写的样子）。</summary>
    private static (byte[] File, int DataAt) IPhoneLikeFile()
    {
        var ftyp = Box("ftyp", Utf("isom"), new byte[4]);
        var mdat = Box("mdat", Utf("FRAMEDATA"));
        int dataAt = ftyp.Length + 8;
        var moov = Box("moov", Mvhd(0, 600, 600),
            Track("vide", 600, 0, chunkOffset: (uint)dataAt),
            Track("soun", 48000, 2112, chunkOffset: (uint)dataAt + 5));
        return ([.. ftyp, .. mdat, .. moov], dataAt);
    }

    [Fact]
    public void TrackStarts_ReadEditLists()
    {
        var (file, _) = IPhoneLikeFile();
        var (v, a) = QuickTimeMetadata.ReadTrackStarts(new MemoryStream(file));
        Assert.Equal(0, v);
        Assert.Equal(0.044, a, 6);
        Assert.Equal((0.0, 0.0), QuickTimeMetadata.ReadTrackStarts(new MemoryStream(Box("ftyp", Utf("isom")))));
    }

    [Fact]
    public void EditStart_SubtractsEmptyEdits()
    {
        var elst = Track("vide", 15360, 3840, emptyMovieUnits: 300);
        // 拿出 elst 的内容（盒子头后面）
        int at = elst.AsSpan().IndexOf("elst"u8) + 4;
        int size = BinaryPrimitives.ReadInt32BigEndian(elst.AsSpan(at - 8));
        var body = elst.AsSpan(at, size - 8).ToArray();
        Assert.Equal(3840 / 15360.0 - 300 / 600.0, QuickTimeMetadata.EditStart(body, 600, 15360), 6);
        Assert.Equal(0, QuickTimeMetadata.EditStart(body, 600, 0));
    }

    [Fact]
    public void FastStart_WritesCreationTimeAndLocation_OffsetsStillRight()
    {
        var (file, dataAt) = IPhoneLikeFile();
        var created = new DateTime(2026, 5, 1, 9, 30, 0, DateTimeKind.Utc);
        var output = new MemoryStream();
        Assert.True(Mp4FastStart.Rewrite(new MemoryStream(file), output, stamp: new MovieStamp(created, 35.6895, -139.6917)));
        var result = output.ToArray();
        Assert.True(Mp4FastStart.IsFastStart(new MemoryStream(result)));

        var info = QuickTimeMetadata.Read(new MemoryStream(result))!;
        Assert.Equal(created, info.MovieCreatedUtc);
        Assert.Equal(35.6895, info.Latitude!.Value, 4);
        Assert.Equal(-139.6917, info.Longitude!.Value, 4);
        Assert.Equal(0.044, QuickTimeMetadata.ReadTrackStarts(new MemoryStream(result)).Audio, 6);

        // 块偏移跟着挪了：还指向同一段数据
        int stco = result.AsSpan().IndexOf("stco"u8);
        uint off = BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(stco + 12));
        Assert.Equal("FRAMEDATA", System.Text.Encoding.ASCII.GetString(result, (int)off, 9));

        // 不写位置：只改时间，长度不变
        var plain = new MemoryStream();
        Mp4FastStart.Rewrite(new MemoryStream(file), plain, stamp: new MovieStamp(created));
        Assert.Equal(file.Length, plain.Length);
        Assert.Null(QuickTimeMetadata.Read(new MemoryStream(plain.ToArray()))!.Latitude);
    }

    // ---------------- 回忆片段只在剪后那一段里挑（第 8 节） ----------------

    [Fact]
    public void ClipQuality_StaysInsideTrim()
    {
        var map = SmartPhoto.Core.Memories.ClipQualityMap.Empty;
        var trim = new VideoSettings { TrimStartMs = 10_000, TrimEndMs = 20_000 };
        Assert.Equal(30, map.UsableSec(1, 30));
        Assert.Equal(10, map.UsableSec(1, 30, trim));
        double start = map.StartSec(1, 30, 4, trim);
        Assert.InRange(start, 10, 16);
        // 只剪了开头
        Assert.Equal(25, map.UsableSec(1, 30, new VideoSettings { TrimStartMs = 5000 }));
    }

    [Fact]
    public void TimelinePhoto_ShowsTrimmedDuration()
    {
        var p = new SmartPhoto.Core.Timeline.TimelinePhoto(1, 0, "a.mov", 1, 0, 0, 0, 0, 1, SmartPhoto.Core.MediaType.Video, DurationMs: 30_000);
        Assert.Equal(30_000, p.ShownDurationMs);
        Assert.Same(VideoSettings.None, p.Trim);
        var t = p with { TrimStartMs = 2000, TrimEndMs = 9500 };
        Assert.Equal(7500, t.ShownDurationMs);
        Assert.Equal(30_000, t.DurationMs);
        Assert.Equal(25_000, (p with { TrimEndMs = 25_000 }).ShownDurationMs);
    }

    [Fact]
    public async Task Timeline_ReadsTrimFromRecipe()
    {
        _dir.Write(@"lib\V.MOV", Mov(durMs: 12_000));
        var db = new LibraryDatabase(_dir.File("library.db"));
        db.AddFolder(_dir.File("lib"));
        await new LibraryScanner(db).ScanAsync();
        long id = db.LoadSidecarStates(db.GetFolders()[0].Id)["V.MOV"].Id;
        db.SaveEdit(id, new EditRecipe { Video = new VideoSettings { TrimStartMs = 1000, TrimEndMs = 4000 } });
        var (_, photos, _) = db.LoadTimeline();
        var v = Assert.Single(photos);
        Assert.Equal(1000, v.TrimStartMs);
        Assert.Equal(4000, v.TrimEndMs);
        Assert.Equal(3000, v.ShownDurationMs);
        Assert.Equal(new VideoSettings { TrimStartMs = 1000, TrimEndMs = 4000 }, db.GetVideoTrims()[id]);
    }
}
