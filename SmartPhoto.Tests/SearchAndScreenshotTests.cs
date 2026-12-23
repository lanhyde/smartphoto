using SmartPhoto.Core;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.Tests;

public sealed class ScreenshotDetectorTests
{
    [Theory]
    [InlineData("2024\\IMG_7390.PNG", "png", false, false, 750, 1334, true)]      // iPhone 截屏：没有关键词，靠尺寸
    [InlineData("IMG_7390.PNG", "png", false, false, 1334, 750, true)]             // 横屏截屏
    [InlineData("Screenshot_20240501-101010.jpg", "jpg", false, false, 1080, 2400, true)]  // Android：靠文件名
    [InlineData("屏幕截图 2024-05-01 101010.png", "png", false, false, 1234, 567, true)]     // Windows：靠文件名
    [InlineData("photo_2025-12-24_19-43-08.jpg", "jpg", false, false, 1080, 1920, false)]   // 聊天软件存的图：JPG 不按尺寸猜
    [InlineData("新对话.png", "png", false, false, 1024, 1024, false)]             // 不是屏幕尺寸的 PNG
    [InlineData("IMG_0001.PNG", "png", true, false, 750, 1334, false)]             // 有相机信息就绝不是截屏
    [InlineData("RPReplay_Final1690000000.MP4", "mp4", false, true, 886, 1920, true)]       // iPhone 录屏
    [InlineData("video_2025-12-24_19-43-15.mp4", "mp4", false, true, 1080, 1920, false)]    // 普通视频
    public void Detects(string path, string format, bool hasCamera, bool isVideo, int w, int h, bool expected) =>
        Assert.Equal(expected, ScreenshotDetector.IsScreenshot(path, format, hasCamera, isVideo, w, h));
}

public sealed class PhotoSearchTests
{
    private static TimelinePhoto P(string path, int y, int mo, int d, bool video = false, bool fav = false) =>
        new(1, 0, path, 1, 1, new DateTime(y, mo, d, 12, 0, 0).Ticks, 100, 100, 1,
            video ? MediaType.Video : MediaType.Photo, IsFavorite: fav);

    private static bool Match(string q, TimelinePhoto p) => PhotoSearch.Parse(q)!(p);

    [Fact]
    public void EmptyQuery_IsNull()
    {
        Assert.Null(PhotoSearch.Parse(null));
        Assert.Null(PhotoSearch.Parse("   "));
    }

    [Theory]
    [InlineData("2024", true)]
    [InlineData("2023", false)]
    [InlineData("2024-05", true)]
    [InlineData("2024年5月", true)]
    [InlineData("2024/5/3", true)]
    [InlineData("2024年5月3日", true)]
    [InlineData("2024-05-04", false)]
    [InlineData("5月", true)]
    [InlineData("5月3日", true)]
    [InlineData("6月", false)]
    public void Dates(string q, bool expected) => Assert.Equal(expected, Match(q, P("x.jpg", 2024, 5, 3)));

    [Fact]
    public void Text_MatchesFileAndFolderName_CaseInsensitive()
    {
        var p = P("京都旅行\\IMG_1234.HEIC", 2024, 5, 3);
        Assert.True(Match("京都", p));
        Assert.True(Match("img_1234", p));
        Assert.False(Match("大阪", p));
    }

    [Fact]
    public void Terms_AreAnded_AndKeywordsWork()
    {
        var video = P("trip\\a.mov", 2024, 5, 3, video: true);
        var fav = P("trip\\b.jpg", 2024, 5, 3, fav: true);
        Assert.True(Match("视频 2024", video));
        Assert.False(Match("视频 2024", fav));
        Assert.True(Match("收藏 trip", fav));
        Assert.False(Match("收藏 trip 2023", fav));
    }

    [Fact]
    public void InvalidDates_FallBackToText()
    {
        // 「2024-13」不是合法月份，当成文件名片段
        Assert.True(Match("2024-13", P("scan_2024-13.jpg", 2020, 1, 1)));
        Assert.False(Match("2月30日", P("a.jpg", 2024, 2, 29)));
    }
}

/// <summary>界面语言写的日期和关键词（docs/design/i18n-setup-wizard.md 第 10 节第 5 条）。</summary>
public sealed class LocalizedSearchTests
{
    // 2024-05-03 拍的视频，收藏了
    private static readonly TimelinePhoto Photo = new(1, 0, "x\\IMG_1.MOV", 1, 1, new DateTime(2024, 5, 3, 12, 0, 0).Ticks, 100, 100, 1,
        MediaType.Video, IsFavorite: true);

    // 往上找仓库里的 Assets/i18n（输出文件夹的深度随平台变：bin/Debug/… 或 bin/x64/Debug/…）
    private static string Tables
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (Directory.Exists(Path.Combine(dir.FullName, "Assets", "i18n"))) return Path.Combine(dir.FullName, "Assets", "i18n");
            throw new DirectoryNotFoundException("Assets/i18n");
        }
    }

    private static bool? Match(string lang, string q)
    {
        var path = Path.Combine(Tables, lang + ".json");
        using var _ = SmartPhoto.Core.Localization.Loc.Scope(lang, File.Exists(path) ? File.ReadAllText(path) : null);
        return PhotoSearch.Parse(q)?.Invoke(Photo);
    }

    [Theory]
    [InlineData("en", "May 2024", true)]
    [InlineData("en", "may 3, 2024", true)]
    [InlineData("en", "May 3rd", true)]
    [InlineData("en", "June 2024", false)]
    [InlineData("en", "May", true)]
    [InlineData("en", "5/3/2024", true)]          // 英语：月/日/年
    [InlineData("en", "Friday, May 3, 2024", true)]
    [InlineData("fr", "3 mai 2024", true)]
    [InlineData("fr", "mai", true)]
    [InlineData("fr", "1er mai", false)]
    [InlineData("fr", "03/05/2024", true)]        // 法语：日/月/年
    [InlineData("fr", "fevrier 2024", false)]     // 不带重音也认，只是月份不对
    [InlineData("es", "3 de mayo de 2024", true)]
    [InlineData("es", "mayo", true)]
    [InlineData("it", "3 maggio 2024", true)]
    [InlineData("de", "3. Mai 2024", true)]
    [InlineData("de", "Freitag, 3. Mai", true)]
    [InlineData("de", "03.05.2024", true)]
    [InlineData("de", "Mai 2023", false)]
    [InlineData("ru", "3 мая 2024", true)]
    [InlineData("ru", "май 2024", true)]
    [InlineData("ru", "мая", true)]
    [InlineData("ko", "2024년 5월 3일", true)]
    [InlineData("ko", "2024년5월", true)]
    [InlineData("ko", "5월", true)]
    [InlineData("ko", "6월", false)]
    [InlineData("vi", "tháng 5 năm 2024", true)]
    [InlineData("vi", "3 tháng 5", true)]
    [InlineData("vi", "thang 5", true)]
    [InlineData("ja", "2024年5月3日", true)]       // 日语和中文一样的写法
    [InlineData("zh-Hans", "2024年5月", true)]
    public void Dates(string lang, string q, bool expected) => Assert.Equal(expected, Match(lang, q));

    [Theory]
    [InlineData("es", "mar")]       // 「海」，不是 3 月的缩写
    [InlineData("en", "jun")]
    [InlineData("fr", "le")]
    public void AbbreviationsAlone_AreNotDates(string lang, string q)
    {
        using var _ = SmartPhoto.Core.Localization.Loc.Scope(lang);
        Assert.Null(DateWords.TryParse(q, SmartPhoto.Core.Localization.Loc.Culture));
    }

    [Fact]
    public void DateWithOtherWords_StillFilters()
    {
        Assert.True(Match("en", "May 2024 IMG"));      // 日期 + 文件名
        Assert.False(Match("en", "May 2024 tokyo"));
    }

    [Theory]
    [InlineData("fr", "Vidéos", true)]
    [InlineData("fr", "favoris", true)]
    [InlineData("de", "Favoriten", true)]
    [InlineData("ko", "동영상", true)]
    [InlineData("ru", "Избранное", true)]
    [InlineData("ja", "ビデオ", true)]
    [InlineData("fr", "Screenshots", false)]       // 不是法语的叫法，也不是中英文关键词：按文件名找
    [InlineData("fr", "视频", true)]               // 中文一直认
    [InlineData("de", "video", true)]              // 英文一直认
    public void Keywords(string lang, string q, bool expected) => Assert.Equal(expected, Match(lang, q));
}
