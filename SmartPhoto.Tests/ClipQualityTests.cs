using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>回忆片段挑掉误拍和太暗的（docs/design/clip-quality.md）。</summary>
public sealed class ClipQualityTests
{
    private const byte O = (byte)ClipSecond.Ok, D = (byte)ClipSecond.Dark, M = (byte)ClipSecond.Misshot;

    // ---------------- 一帧 ----------------

    [Theory]
    [InlineData(5, 30, true)]      // 塔里几乎全黑
    [InlineData(14, 51, false)]    // 城市夜景：暗但有亮点
    [InlineData(9, 60, false)]     // 平均暗，但有亮的地方
    [InlineData(30, 20, false)]
    public void IsDark_OnlyNearlyBlack(double mean, double p95, bool dark) => Assert.Equal(dark, ClipQuality.IsDark(mean, p95));

    [Fact]
    public void Luma_MeanAndP95()
    {
        // 100 个像素：95 个黑、5 个白 → 平均 12.75，95% 分位还是 0
        var px = new byte[100 * 4];
        for (int i = 95; i < 100; i++) { px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = 255; }
        var (mean, p95) = ClipQuality.Luma(px, 10, 10);
        Assert.Equal(12.75, mean, 2);
        Assert.Equal(0, p95);
        // 再多一个白的 → 95% 分位变成 255
        px[94 * 4] = px[94 * 4 + 1] = px[94 * 4 + 2] = 255;
        Assert.Equal(255, ClipQuality.Luma(px, 10, 10).P95);
        // 纯绿（Rec.601）
        var green = new byte[] { 0, 255, 0, 255 };
        Assert.Equal(150, ClipQuality.Luma(green, 1, 1).Mean, 0);
    }

    [Fact]
    public void MisshotProbability_SumsTheMisshotPromptsOfTheSoftmax()
    {
        int n = ClipQuality.AllPrompts.Count;
        Assert.Equal(9 + 37, n);
        // 每个词一个方向（单位向量）
        var prompts = Enumerable.Range(0, n).Select(i => { var v = new float[n]; v[i] = 1; return v; }).ToList();
        float[] Image(int toward, float strength = 0.3f)
        {
            var v = Enumerable.Repeat(0.01f, n).ToArray();
            v[toward] = strength;
            return v;
        }
        Assert.True(ClipQuality.MisshotProbability(Image(0), prompts) > 0.99);          // 像「feet」
        Assert.True(ClipQuality.MisshotProbability(Image(n - 1), prompts) < 0.01);      // 像最后一个普通的词
        // 特征没归一化也一样（按余弦算）
        var big = Image(0).Select(x => x * 7).ToArray();
        Assert.Equal(ClipQuality.MisshotProbability(Image(0), prompts), ClipQuality.MisshotProbability(big, prompts), 6);
        // 一样像所有词：误拍的占 9/46
        Assert.Equal(9.0 / 46, ClipQuality.MisshotProbability(Enumerable.Repeat(0.1f, n).ToArray(), prompts), 6);
    }

    [Fact]
    public void Classify_DarkFirst_ThenModel_NoModelMeansOk()
    {
        Assert.Equal(ClipSecond.Dark, ClipQuality.Classify(5, 20, 0.9));
        Assert.Equal(ClipSecond.Misshot, ClipQuality.Classify(80, 200, 0.6));
        Assert.Equal(ClipSecond.Ok, ClipQuality.Classify(80, 200, 0.5));
        Assert.Equal(ClipSecond.Ok, ClipQuality.Classify(80, 200, null));
    }

    // ---------------- 取帧、摊到每秒 ----------------

    [Fact]
    public void SampleTimes_EverySecondOrMaxFrames()
    {
        Assert.Equal([0.5, 1.5, 2.5], ClipQuality.SampleTimes(3));
        Assert.Equal([0.5, 1.5, 2.45], ClipQuality.SampleTimes(2.5));   // 最后一秒不满：取在结尾前
        // 长视频：平均取 120 帧，1/3 处（200 秒）前后 30 秒每秒一帧
        var longOne = ClipQuality.SampleTimes(600);
        Assert.Equal(2.5, longOne[0], 6);
        Assert.True(longOne[^1] < 600);
        Assert.Equal(longOne.Order(), longOne);
        Assert.Equal(60, longOne.Count(t => t >= 170 && t < 230));
        Assert.Equal(ClipQuality.MaxFrames - 12 + 60, longOne.Count);   // 那 60 秒里原来有 12 帧
        // 玻璃栈道那段（386 秒）：124–129 秒每秒都有
        var bridge = ClipQuality.SampleTimes(386.2);
        Assert.All(Enumerable.Range(124, 6), s => Assert.Contains(s + 0.5, bridge));
        Assert.Empty(ClipQuality.SampleTimes(0));
    }

    [Fact]
    public void ToSeconds_NearestSample()
    {
        Assert.Equal([O, D, M], ClipQuality.ToSeconds(3, [(0.5, ClipSecond.Ok), (1.5, ClipSecond.Dark), (2.5, ClipSecond.Misshot)]));
        // 长视频每 5 秒一帧：每秒用最近的一帧
        var s = ClipQuality.ToSeconds(10, [(2.5, ClipSecond.Misshot), (7.5, ClipSecond.Ok)]);
        Assert.Equal([M, M, M, M, M, O, O, O, O, O], s);
        Assert.Equal(new byte[4], ClipQuality.ToSeconds(3.2, []));
    }

    // ---------------- 一段视频 ----------------

    [Fact]
    public void Usable_UpTo80PercentBad()
    {
        Assert.True(ClipQuality.Usable([M, M, M, M, O]));          // 80%：还能用
        Assert.False(ClipQuality.Usable([M, M, M, M, M, M, M, M, M, O]));   // 90%
        Assert.True(ClipQuality.Usable([]));
    }

    [Fact]
    public void CleanRuns_AndUsableDuration()
    {
        byte[] s = [M, O, O, D, O, O, O, O];
        Assert.Equal([(1.0, 3.0), (4.0, 7.5)], ClipQuality.CleanRuns(7.5, s));
        Assert.Equal(3.5, ClipQuality.UsableDuration(7.5, s));
        Assert.Equal(7.5, ClipQuality.UsableDuration(7.5, null));            // 没看过：照旧
        Assert.Equal(0, ClipQuality.UsableDuration(3, [M, M, M]));            // 整段不能用
    }

    [Fact]
    public void StartSec_UnchangedWhenCleanOrNotAnalyzed()
    {
        double original = MemoryClips.StartSec(30, 6.45);
        Assert.Equal(original, ClipQuality.StartSec(30, 6.45, null));
        Assert.Equal(original, ClipQuality.StartSec(30, 6.45, new byte[30]));
    }

    [Fact]
    public void StartSec_NightTower_MovesPastTheBlackPart()
    {
        // IMG_1075（28.3 秒）：7、9–11、15–17 秒几乎全黑，原来从 9.4 秒开始
        var s = new byte[29];
        foreach (int i in new[] { 7, 9, 10, 11, 15, 16, 17 }) s[i] = D;
        Assert.Equal(18.0, ClipQuality.StartSec(28.3, 6.45, s)!.Value, 6);
    }

    [Fact]
    public void StartSec_GlassBridgeFeet_MovesToTheMountains()
    {
        // DSC_0297（386 秒）：124–129 秒是脚，原来从 128.7 秒开始 → 130 秒
        var s = new byte[387];
        for (int i = 124; i <= 129; i++) s[i] = M;
        Assert.Equal(130.0, ClipQuality.StartSec(386.2, 6.45, s)!.Value, 6);
    }

    [Fact]
    public void StartSec_NearestRun_TieGoesLater()
    {
        // 30 秒、片段 6.45 秒，原来从 10 秒；10–14 秒不能用：前面那段最晚 3.55（差 6.45），后面从 15（差 5）→ 15；
        // 后面那段放到结尾时还让开最后 0.5 秒
        var s = new byte[30];
        for (int i = 10; i < 15; i++) s[i] = M;
        Assert.Equal(15.0, ClipQuality.StartSec(30, 6.45, s)!.Value, 6);
        // 一样近：30 秒、片段 6 秒，原来从 10 秒；8–17 秒不能用：前面最晚 2（差 8），后面从 18（差 8）→ 挑后面的
        var t = new byte[30];
        for (int i = 8; i < 18; i++) t[i] = M;
        Assert.Equal(18.0, ClipQuality.StartSec(30, 6, t)!.Value, 6);
    }

    [Fact]
    public void StartSec_EdgesAndNoRoom()
    {
        // 能用的只有开头 [0, 8)：放在这一段里最晚的地方（8 − 6.45）
        var s = new byte[24];
        for (int i = 8; i < 24; i++) s[i] = M;
        Assert.Equal(1.55, ClipQuality.StartSec(24, 6.45, s)!.Value, 6);
        // 短的能用的一段 [0, 3)：放 2 秒 → 最晚的 1（原来在 3.x）
        var u = new byte[10];
        for (int i = 3; i < 10; i++) u[i] = M;   // 70% 不能用，还算能用
        Assert.Equal(1.0, ClipQuality.StartSec(10, 2, u)!.Value, 6);
        Assert.Equal(0.0, ClipQuality.StartSec(10, 3, u)!.Value, 6);   // 放不下让开的 0.5 秒：从 0 开始
        Assert.Null(ClipQuality.StartSec(10, 4, u));                     // 放不下 4 秒
        Assert.Null(ClipQuality.StartSec(5, 2, [M, M, M, M, M]));        // 整段不能用
    }
}

/// <summary>clip_frames 表（docs/design/clip-quality.md 第 5 节）。</summary>
public sealed class ClipFramesTableTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly byte[] s_content = "video"u8.ToArray();

    public ClipFramesTableTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    private long Add(string name, DateTime mtime)
    {
        var path = _dir.Write(@"lib\" + name, s_content);
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, s_content.Length, mtime, "mov",
            new PhotoMetadata { TakenAt = new DateTime(2025, 3, 10), TakenAtSource = TakenAtSource.ExifOriginal, DurationMs = 10_000 }, 1)]);
        return _db.IdOfPath(path) ?? throw new InvalidOperationException(path);
    }

    private object? Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    [Fact]
    public void SaveAndRead()
    {
        long id = Add("A.mov", s_mtime);
        Assert.Empty(_db.GetClipFrames());
        byte[] s = [0, 1, 2, 0];
        Assert.True(_db.SaveClipFrames(id, s_content.Length, s_mtime.Ticks, 1, false, s, DateTime.UtcNow));
        var row = _db.GetClipFrames()[id];
        Assert.Equal(1, row.Version);
        Assert.False(row.WithModel);
        Assert.Equal(s, row.Seconds);
        // 再看一次（模型下载了）：覆盖
        Assert.True(_db.SaveClipFrames(id, s_content.Length, s_mtime.Ticks, 1, true, null, DateTime.UtcNow));
        row = _db.GetClipFrames()[id];
        Assert.True(row.WithModel);
        Assert.Null(row.Seconds);
    }

    [Fact]
    public void FileChangedDuringAnalysis_NotSaved()
    {
        long id = Add("A.mov", s_mtime);
        Assert.False(_db.SaveClipFrames(id, s_content.Length, s_mtime.AddHours(1).Ticks, 1, true, [0], DateTime.UtcNow));
        Assert.False(_db.SaveClipFrames(id, s_content.Length + 1, s_mtime.Ticks, 1, true, [0], DateTime.UtcNow));
        Assert.False(_db.SaveClipFrames(id + 100, s_content.Length, s_mtime.Ticks, 1, true, [0], DateTime.UtcNow));
        Assert.Empty(_db.GetClipFrames());
    }

    [Fact]
    public void FileChangedLater_OrDeleted_RowGoes()
    {
        long a = Add("A.mov", s_mtime), b = Add("B.mov", s_mtime);
        Assert.True(_db.SaveClipFrames(a, s_content.Length, s_mtime.Ticks, 1, true, [0], DateTime.UtcNow));
        Assert.True(_db.SaveClipFrames(b, s_content.Length, s_mtime.Ticks, 1, true, [0], DateTime.UtcNow));
        Add("A.mov", s_mtime);                                  // 再扫一遍、没变：留着
        Assert.Equal(2, _db.GetClipFrames().Count);
        Add("A.mov", s_mtime.AddHours(1));                      // 文件变了：重看
        Assert.False(_db.GetClipFrames().ContainsKey(a));
        _db.DeletePhotoRecords([b]);                            // 删掉：跟着删
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM clip_frames;"));
    }
}
