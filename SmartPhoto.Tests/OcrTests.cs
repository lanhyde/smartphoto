using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Ocr;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>文字识别第 1 步：文字整理、显示语言、数据库 v10（识别结果、全文索引、作废）。不需要真 OCR。</summary>
public sealed class OcrTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private const string Langs = "zh-Hans-CN,ja";

    public OcrTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    private long Add(string rel, long size = 100, string format = "jpg", string? make = null, int secondsAgo = 0)
    {
        _db.UpsertPhotos([new PhotoFileRecord(_folder, rel, size, s_mtime, format,
            new PhotoMetadata
            {
                TakenAt = new DateTime(2026, 5, 31, 12, 0, 0).AddSeconds(-secondsAgo),
                TakenAtSource = TakenAtSource.ExifOriginal, CameraMake = make,
                DurationMs = format == "mov" ? 60_000 : null,
            }, 1)]);
        using var c = new SqliteConnection($"Data Source={_db.DatabasePath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM photos WHERE rel_path = $r";
        cmd.Parameters.AddWithValue("$r", rel);
        return (long)cmd.ExecuteScalar()!;
    }

    private bool Save(long id, string text, OcrState state = OcrState.Done, long size = 100, string langs = Langs) =>
        _db.SaveOcr(id, size, s_mtime.Ticks, langs, state, text, text.Length > 0 ? "zh-Hans-CN" : null,
            text.Length > 0 ? [new OcrLine(text, 0.1f, 0.2f, 0.5f, 0.05f)] : [], DateTime.UtcNow);

    // ---------------- 文字整理 ----------------

    [Theory]
    [InlineData("白 描 是 一 款 准 确 高 效 的", "白描是一款准确高效的")]
    [InlineData("K2 シ ロ ッ プ と 母 乳", "K2 シロップと母乳")]                     // 拉丁字母和 CJK 之间的空格保留
    [InlineData("I can't  see why", "I can't see why")]                              // 拉丁之间保留、多个空白收成一个
    [InlineData("识 别 准 确 度 高 ， 速 度 快 ，", "识别准确度高,速度快,")]             // 全角逗号 NFKC 后成半角，前后的空格去掉
    [InlineData("ＡＢＣ１２３ ｶﾀｶﾅ", "ABC123 カタカナ")]                              // 全角字母数字 → 半角，半角片假名 → 全角
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void Normalize(string? raw, string expected) => Assert.Equal(expected, OcrText.Normalize(raw));

    [Fact]
    public void KanaRatio_CountsHiraganaAndKatakana()
    {
        Assert.Equal(0, OcrText.KanaRatio("白描是一款软件"));
        Assert.Equal(0.5, OcrText.KanaRatio("母乳やミ"), 3);
        Assert.Equal(0, OcrText.KanaRatio(""));
        Assert.Equal(0, OcrText.KanaCount("第一ー二・三"));   // 长音符、中点不算（日文引擎常把「一」认成「ー」）
    }

    [Fact]
    public void ChineseMisreadByJapaneseEngine_StaysChinese()
    {
        // 第 2 步真库里的例子：中文截屏被日文引擎认出零星假名，不该显示日文那份
        Assert.Equal("zh-Hans-CN", OcrText.Combine([
            R("zh-Hans-CN", "眼 袋 的 类 型", "眼 袋 会 让 人 显 得 疲 惫"),
            R("ja", "眼 袋 的 類 型", "眼 袋 会 让 人 の 形 次 刁 所 扣 ー 一"),
        ]).DisplayLanguage);
        // 只有一两个假名（「00 ね Al」）也不算日文
        Assert.Equal("zh-Hans-CN", OcrText.Combine([R("zh-Hans-CN", "00 A1"), R("ja", "00 ね Al")]).DisplayLanguage);
    }

    private static OcrLanguageResult R(string lang, params string[] lines) =>
        new(lang, lines.Select((t, i) => new OcrLine(t, 0, i * 0.1f, 1, 0.1f)).ToList());

    [Fact]
    public void Combine_StoresAllLanguages_DisplaysJapaneseOnlyWhenKana()
    {
        // 日文截屏：日文那份假名多 → 显示日文
        var (text, display, lines) = OcrText.Combine([
            R("zh-Hans-CN", "K2 冫 囗 丿 母 乳"),
            R("ja", "K2 シ ロ ッ プ と 母 乳", "ミ ル ク"),
        ]);
        Assert.Equal("ja", display);
        Assert.Equal(["K2 シロップと母乳", "ミルク"], lines.Select(l => l.Text));
        Assert.Equal("K2 冫囗丿母乳\n\nK2 シロップと母乳\nミルク", text);   // 两份都存，搜到哪个都算

        // 中文截屏：日文那份没有假名 → 显示中文
        Assert.Equal("zh-Hans-CN", OcrText.Combine([R("zh-Hans-CN", "白 描 OCR"), R("ja", "白 描 OCR")]).DisplayLanguage);

        // 都没字
        var empty = OcrText.Combine([R("zh-Hans-CN"), R("ja", "  ")]);
        Assert.Equal("", empty.Text);
        Assert.Null(empty.DisplayLanguage);
        Assert.Empty(empty.Lines);

        // 只有英文：用字最多的那份
        Assert.Equal("en-US", OcrText.Combine([R("en-US", "hello world")]).DisplayLanguage);
    }

    [Fact]
    public void Junk_IsDropped()
    {
        // 第 5 步真库里相机照片的乱码：每行有效字符太少，或者整份太少
        Assert.Equal("", OcrText.Combine([R("zh-Hans-CN", "→ 物 さ"), R("ja", "彡 这")]).Text);
        Assert.Equal("", OcrText.Combine([R("ja", "ト ・ ル", "を ・")]).Text);   // 第二行只有 1 个有效字符被丢掉，剩下 2 个 < 4
        Assert.Equal(1, OcrText.MeaningfulChars("。い ー ・"));

        // 真文字里夹着零星的一两个字：只丢那几行
        var (text, _, lines) = OcrText.Combine([R("zh-Hans-CN", "WiFi 密 码", "0", "、 ・", "abc123")]);
        Assert.Equal(["WiFi 密码", "abc123"], lines.Select(l => l.Text));
        Assert.Equal(2, text.Split('\n').Length);
        Assert.Equal(2, OcrText.MeaningfulChars("密码"));   // 两个字的行保留
    }

    [Fact]
    public void LinesJson_RoundTrips()
    {
        IReadOnlyList<OcrLine> lines = [new("領収書", 0.1f, 0.2f, 0.3f, 0.04f), new("¥1,280", 0.5f, 0.6f, 0.2f, 0.03f)];
        Assert.Equal(lines, OcrLinesJson.Parse(OcrLinesJson.Serialize(lines)));
        Assert.Empty(OcrLinesJson.Parse(null));
    }

    // ---------------- 数据库 ----------------

    [Fact]
    public void SaveAndGet_RoundTrip()
    {
        long id = Add("a.jpg");
        Assert.Null(_db.GetOcr(id));
        Assert.True(Save(id, "领收书 合计 1280"));
        var r = _db.GetOcr(id)!;
        Assert.Equal(Langs, r.Languages);
        Assert.Equal("领收书 合计 1280", r.Text);
        Assert.Equal("zh-Hans-CN", r.DisplayLanguage);
        Assert.Single(r.Lines);
        Assert.Equal(OcrState.Done, r.State);
        Assert.True(r.HasText);

        Assert.True(Save(id, ""));   // 再识别一次，覆盖
        Assert.False(_db.GetOcr(id)!.HasText);
        Assert.Empty(_db.GetOcr(id)!.Lines);
    }

    [Fact]
    public void Save_IgnoredWhenFileChangedMeanwhile()
    {
        long id = Add("a.jpg", size: 100);
        Assert.False(Save(id, "旧文件的字", size: 999));   // 识别的时候文件已经变了
        Assert.Null(_db.GetOcr(id));
    }

    [Fact]
    public void Search_LongTermsUseFts_ShortTermsUseLike_SameRules()
    {
        long a = Add("a.jpg"), b = Add("b.jpg"), c = Add("c.jpg");
        Save(a, "白描是一款准确高效的OCR文字识别软件");
        Save(b, "母乳やミルクとの間隔について\n电费 2026年5月");
        Save(c, "");

        Assert.Equal([a], _db.SearchOcr("识别软件"));
        Assert.Equal([a], _db.SearchOcr("ocr"));          // 不分大小写
        Assert.Equal([a], _db.SearchOcr("ＯＣＲ文字"));    // 搜索词也整理（全角 → 半角）
        Assert.Equal([b], _db.SearchOcr("ミルク"));
        Assert.Equal([b], _db.SearchOcr("电费"));          // 2 个字：LIKE
        Assert.Equal([a], _db.SearchOcr("白"));            // 1 个字：LIKE
        Assert.Empty(_db.SearchOcr("间隔"));              // 简繁不互通（第 9 节第 4 条）
        Assert.Empty(_db.SearchOcr("   "));
        Assert.Empty(_db.SearchOcr("100%"));               // LIKE 的通配符要转义
        Assert.Empty(_db.SearchOcr("\"引号"));             // FTS 的引号要转义，不报错
    }

    [Fact]
    public void Search_FollowsUpdatesAndDeletes()
    {
        long a = Add("a.jpg");
        Save(a, "旧的文字内容");
        Assert.Equal([a], _db.SearchOcr("旧的文字"));
        Save(a, "新的文字内容");
        Assert.Empty(_db.SearchOcr("旧的文字"));
        Assert.Equal([a], _db.SearchOcr("新的文字"));

        // 照片记录删掉：识别结果跟着删（外键级联），全文索引也跟着删
        _db.DeletePhotoRecords([a]);
        Assert.Null(_db.GetOcr(a));
        Assert.Empty(_db.SearchOcr("新的文字"));
    }

    [Fact]
    public void Rescan_ChangedFile_DropsResult_UnchangedKeeps()
    {
        long a = Add("a.jpg", size: 100), b = Add("b.jpg", size: 100);
        Save(a, "文字一号");
        Save(b, "文字二号");
        Add("a.jpg", size: 100);   // 没变（比如重读元数据）
        Add("b.jpg", size: 101);   // 文件变了
        Assert.NotNull(_db.GetOcr(a));
        Assert.Null(_db.GetOcr(b));
        Assert.Empty(_db.SearchOcr("文字二号"));
    }

    [Fact]
    public void Pending_OrderAndFilters()
    {
        long cam = Add("cam.jpg", make: "Apple", secondsAgo: 0);
        long shotOld = Add("shot_old.png", format: "png", secondsAgo: 100);
        long shotNew = Add("shot_new.png", format: "png", secondsAgo: 10);
        Add("v.mov", format: "mov");                 // 视频不识别
        long trashed = Add("t.jpg");
        _db.TrashPhotos([trashed], DateTime.UtcNow); // 最近删除里的不识别

        // 没有相机信息的先来，然后新的先来
        Assert.Equal([shotNew, shotOld, cam], _db.GetOcrPending(Langs, 10).Select(p => p.Id));

        Save(shotNew, "x");
        Save(shotOld, "", OcrState.Failed);          // 失败的不再自动重试
        Assert.Equal([cam], _db.GetOcrPending(Langs, 10).Select(p => p.Id));

        // 改了识别语言：成功识别过的要重新识别，失败的不动
        Assert.Equal([shotNew, cam], _db.GetOcrPending("zh-Hans-CN", 10).Select(p => p.Id));
    }

    [Fact]
    public void PhotoLocations_OnlyTimelinePhotosWithValidGps()
    {
        // 地图用（docs/design/map.md）：放在这里是因为这个类已经有现成的造照片的办法
        void Gps(string rel, double? lat, double? lon, string format = "jpg") =>
            _db.UpsertPhotos([new PhotoFileRecord(_folder, rel, 100, s_mtime, format,
                new PhotoMetadata { TakenAt = new DateTime(2026, 5, 1), TakenAtSource = TakenAtSource.ExifOriginal,
                    Latitude = lat, Longitude = lon, DurationMs = format == "mov" ? 60_000 : null }, 1)]);
        Gps("tokyo.jpg", 35.71, 139.81);
        Gps("video.mov", 35.0, 139.0, "mov");    // 视频也在地图上
        Gps("nogps.jpg", null, null);
        Gps("zero.jpg", 0, 0);                    // 0,0 当作没有位置
        Gps("trashed.jpg", 39.9, 116.4);
        long trashed = _db.GetDuplicateCandidates().Single(c => c.RelativePath == "trashed.jpg").Id;
        _db.TrashPhotos([trashed], DateTime.UtcNow);

        var locs = _db.GetPhotoLocations();
        Assert.Equal(2, locs.Count);
        var tokyo = Assert.Single(locs, l => l.Latitude > 35.5);
        Assert.Equal(139.81, tokyo.Longitude, 6);
        Assert.Equal(new DateTime(2026, 5, 1).Ticks, tokyo.TakenAtTicks);
    }

    [Fact]
    public void Stats_AndReset()
    {
        long a = Add("a.jpg"), b = Add("b.jpg"), c = Add("c.jpg");
        Add("v.mov", format: "mov");
        Save(a, "有字");
        Save(b, "");
        Save(c, "", OcrState.Failed);
        Assert.Equal(new OcrStats(3, 2, 1, 1), _db.GetOcrStats());
        Assert.Equal(0, _db.GetOcrStats().Pending);

        _db.ResetOcr();
        Assert.Equal(new OcrStats(3, 0, 0, 0), _db.GetOcrStats());
        Assert.Empty(_db.SearchOcr("有字"));
    }
}
