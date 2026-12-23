using System.Text.RegularExpressions;
using SmartPhoto.Core.Localization;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Core.Localization.Loc;

namespace SmartPhoto.Tests;

/// <summary>界面文字翻译（docs/design/i18n-setup-wizard.md 第 8 节）。换语言都用 Loc.Scope，不影响并行跑的其它测试。</summary>
public class LocalizationTests
{
    [Fact]
    public void Chinese_IsShownAsWritten()
    {
        using var _ = Scope(Source);
        var n = 8926;
        Assert.Equal("还没有照片", L("还没有照片"));
        Assert.Equal("已是最新 · 8,926 项", L($"已是最新 · {n:N0} 项"));
        Assert.Equal("打开", L("打开", "开关"));
    }

    [Fact]
    public void Table_TranslatesPlainAndInterpolated_KeepsFormats()
    {
        using var _ = Scope("en", """
            {
              "还没有照片": "No photos yet",
              "已是最新 · {0:N0} 项": "Up to date · {0:N0} items",
              "{0} 和 {1}": "{1} and {0}",
              "开关|打开": "On",
              "打开": "Open",
              "宽 {0,5} 高": "w {0,5} h"
            }
            """);
        int n = 8926, w = 12;
        string a = "a", b = "b";
        Assert.Equal("No photos yet", L("还没有照片"));
        Assert.Equal("Up to date · 8,926 items", L($"已是最新 · {n:N0} 项"));
        Assert.Equal("b and a", L($"{a} 和 {b}"));
        Assert.Equal("On", L("打开", "开关"));
        Assert.Equal("Open", L("打开"));
        Assert.Equal("w    12 h", L($"宽 {w,5} 高"));
    }

    [Fact]
    public void Missing_ShowsChinese_AndIsRecorded()
    {
        using var _ = Scope("en", "{}");
        var n = 3;
        Assert.Equal("没翻译的", L("没翻译的"));
        Assert.Equal("共 3 张", L($"共 {n} 张"));
        Assert.Contains("没翻译的", Missing);
        Assert.Contains("共 {0} 张", Missing);
    }

    [Fact]
    public void Braces_InChineseText_AreEscaped()
    {
        using var _ = Scope("en", """{ "大括号 {{x}} 和 {0}": "braces {{x}} and {0}" }""");
        var v = 1;
        Assert.Equal("braces {x} and 1", L($"大括号 {{x}} 和 {v}"));
    }

    [Fact]
    public void Plurals_PickByFirstInteger()
    {
        const string en = """{ "{0} 张照片": { "one": "{0} photo", "other": "{0} photos" } }""";
        using (Scope("en", en))
        {
            Assert.Equal("1 photo", L($"{1} 张照片"));
            Assert.Equal("2 photos", L($"{2} 张照片"));
            Assert.Equal("0 photos", L($"{0} 张照片"));
        }
        const string ru = """{ "{0} 张照片": { "one": "{0} фотография", "few": "{0} фотографии", "many": "{0} фотографий", "other": "{0} фотографии" } }""";
        using (Scope("ru", ru))
        {
            Assert.Equal("1 фотография", L($"{1} 张照片"));
            Assert.Equal("21 фотография", L($"{21} 张照片"));
            Assert.Equal("3 фотографии", L($"{3} 张照片"));
            Assert.Equal("11 фотографий", L($"{11} 张照片"));
            Assert.Equal("25 фотографий", L($"{25} 张照片"));
        }
        using (Scope("fr", """{ "{0} 张照片": { "one": "{0} photo", "other": "{0} photos" } }"""))
            Assert.Equal("0 photo", L($"{0} 张照片"));
        // 只写了 other 的、没有整数变量的：用 other
        using (Scope("en", """{ "{0} 张照片": { "other": "{0} photos" } }"""))
        {
            Assert.Equal("1 photos", L($"{1} 张照片"));
            var x = "x";
            Assert.Equal("x photos", L($"{x} 张照片"));
        }
    }

    [Theory]
    [InlineData("ja", 5, "other")]
    [InlineData("de", 1, "one")]
    [InlineData("ru", 112, "many")]
    [InlineData("ru", 102, "few")]
    [InlineData("fr", 2, "other")]
    public void PluralCategory_Rules(string lang, long n, string expected) => Assert.Equal(expected, PluralCategory(lang, n));

    [Fact]
    public void BadTranslation_FallsBackToChinese()
    {
        using var _ = Scope("en", """{ "共 {0} 张": "{0} of {1} photos" }""");
        var n = 3;
        Assert.Equal("共 3 张", L($"共 {n} 张"));
    }

    [Fact]
    public void Pseudo_LengthensChinese_KeepsPlaceholders()
    {
        using var _ = Scope(PseudoLanguage);
        var n = 5;
        var s = L($"共 {n} 张");
        Assert.StartsWith("⟦", s);
        Assert.EndsWith("⟧", s);
        Assert.Contains(" 5 ", s);
        Assert.DoesNotContain(s, IsCjk);
        Assert.Equal("Pictures", L("Pictures"));
    }

    [Fact]
    public void Use_ReadsTableFile_ReportsMissingOrBroken()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "en.json"), """{ "设置": "Settings" }""");
        File.WriteAllText(Path.Combine(dir.Path, "de.json"), "{ kaputt");
        // 只读不切换（Use 改的是全局的，会影响并行跑的其它测试）
        Assert.Equal((1, (string?)null), Probe("en", dir.Path));
        Assert.Contains("no table", Probe("fr", dir.Path).Problem);
        var bad = Probe("de", dir.Path);
        Assert.Contains("bad table", bad.Problem);
        Assert.Equal(0, bad.Entries);
    }

    [Theory]
    [InlineData(null, true, new[] { "ja-JP" }, "zh-Hans")]     // 已经在用的人：不变
    [InlineData(null, false, new[] { "ja-JP", "en-US" }, "ja")]
    [InlineData(null, false, new[] { "pt-BR", "de-DE" }, "de")]
    [InlineData(null, false, new[] { "pt-BR" }, "en")]          // 都不支持：英语
    [InlineData(null, false, new[] { "zh-Hant-TW" }, "zh-Hant")]
    [InlineData(null, false, new[] { "zh-HK" }, "zh-Hant")]
    [InlineData(null, false, new[] { "zh-Hans-CN" }, "zh-Hans")]
    [InlineData("fr", true, new[] { "ja-JP" }, "fr")]           // 选过的
    [InlineData("xx", false, new[] { "ko-KR" }, "ko")]          // 选过但不认识
    public void Resolve_Rules(string? stored, bool existing, string[] system, string expected) =>
        Assert.Equal(expected, Resolve(stored, existing, system));

    [Fact]
    public void Dates_Chinese_MatchTodaysFormats()
    {
        var d = new DateTime(2026, 11, 30, 14, 54, 0);
        Assert.Equal("2026年11月", LocDate.Format(d, DateStyle.YearMonth, Source));
        Assert.Equal("11月30日", LocDate.Format(d, DateStyle.MonthDay, Source));
        Assert.Equal("11月30日 星期一", LocDate.Format(d, DateStyle.MonthDayWeekday, Source));
        Assert.Equal("2026年11月30日", LocDate.Format(d, DateStyle.Date, Source));
        Assert.Equal("2026年11月30日 14:54", LocDate.Format(d, DateStyle.DateTime, Source));
    }

    [Theory]
    [InlineData("en", DateStyle.MonthDayWeekday, "Monday, November 30")]
    [InlineData("en", DateStyle.Date, "November 30, 2026")]
    [InlineData("en", DateStyle.DateTimeWeekday, "Monday, Nov 30, 2026 2:54 PM")]
    [InlineData("ja", DateStyle.DateTimeWeekday, "2026年11月30日 (月) 14:54")]
    [InlineData("zh-Hans", DateStyle.DateTimeWeekday, "2026年11月30日 星期一 14:54")]
    [InlineData("ja", DateStyle.MonthDayWeekday, "11月30日 (月)")]
    [InlineData("zh-Hant", DateStyle.MonthDayWeekday, "11月30日 星期一")]
    [InlineData("ko", DateStyle.YearMonth, "2026년 11월")]
    [InlineData("de", DateStyle.Date, "30. November 2026")]
    [InlineData("fr", DateStyle.YearMonth, "Novembre 2026")]
    [InlineData("es", DateStyle.Date, "30 de noviembre de 2026")]
    [InlineData("ru", DateStyle.MonthDay, "30 ноября")]
    [InlineData("ru", DateStyle.YearMonth, "Ноябрь 2026")]
    [InlineData("vi", DateStyle.YearMonth, "Tháng 11 năm 2026")]
    public void Dates_OtherLanguages(string lang, DateStyle style, string expected) =>
        Assert.Equal(expected, LocDate.Format(new DateTime(2026, 11, 30, 14, 54, 0), style, lang));

    [Fact]
    public void Dates_EveryLanguageHasPatterns()
    {
        foreach (var (tag, _) in Supported) Assert.Contains(tag, LocDate.Languages);
    }

    // ---------------- 源代码、翻译表的检查 ----------------

    /// <summary>
    /// 还没包装的中文界面文字只能越来越少（第 2 步包装完以后是 0）。
    /// 失败时列出新加的：要么包装成 L("…") / {l:T Text='…'}，要么写进 tools/i18n/allow.txt 说明为什么不翻译。
    /// </summary>
    [Fact]
    public void UnwrappedChineseInSource_DoesNotGrow()
    {
        const int Baseline = 0;   // 第 2 步（2026-12-12）包装完了：新写的界面文字都要包装
        var root = SourceStrings.RepoRoot;
        var hits = SourceStrings.Unwrapped(root, SourceStrings.Allow.Read(Path.Combine(root, "tools", "i18n", "allow.txt")));
        Assert.True(hits.Count <= Baseline,
            $"没包装的中文 {hits.Count} 处，比上次 {Baseline} 多。最后几处：\n" +
            string.Join("\n", hits.TakeLast(200).Select(h => $"{h.File}:{h.Line} {h.Text}")));
    }

    [Fact]
    public void Scanner_FindsNestedAndRawStrings_SkipsWrappedAndComments()
    {
        const string src = """"
            // 注释里的中文不算
            var a = L("包装了");
            var b = "没包装";
            var c = L($"{(x ? L("里面包装了") : "里面没包装")} 外面");
            var d = L("打开", "开关");
            var e = $@"逐字 {n}";
            var f = '中';
            var g = $$"""
                原始 {{n}}
                """;
            App.LogCrash("日志", ex);
            /* 块注释
               中文 */
            """";
        var allow = new SourceStrings.Allow();
        allow.Before.Add(new Regex(@"LogCrash\(\s*$"));
        var hits = SourceStrings.ScanCs("x.cs", src.Replace("\r\n", "\n"), allow).Select(h => h.Text).ToList();
        Assert.Equal(["没包装", "里面没包装", "逐字 {…}", "\n    原始 {{n}}\n    "], hits);
    }

    [Fact]
    public void Scanner_Xaml_AttributesAndText()
    {
        const string xaml = """
            <!-- 注释 <TextBlock Text="不算" /> -->
            <TextBlock Text="没包装" />
            <TextBlock Text="{l:T Text='包装了'}" x:Uid="中" />
            <ComboBoxItem>元素里的</ComboBoxItem>
            """;
        var hits = SourceStrings.ScanXaml("x.xaml", xaml).Select(h => (h.Line, h.Text)).ToList();
        Assert.Equal([(2, "没包装"), (4, "元素里的")], hits);
    }

    /// <summary>
    /// 每种语言的表：能读、占位符的编号和中文原文一样（格式可以换：「{0:yyyy年M月}」可以译成「{0:MMMM yyyy}」）。
    /// </summary>
    [Fact]
    public void Tables_PlaceholdersMatchSource()
    {
        var dir = Path.Combine(SourceStrings.RepoRoot, "Assets", "i18n");
        var problems = new List<string>();
        foreach (var file in Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.json") : [])
            problems.AddRange(CheckTable(Path.GetFileNameWithoutExtension(file), File.ReadAllText(file)));
        Assert.Empty(problems);
    }

    [Fact]
    public void TableCheck_CatchesWrongPlaceholders()
    {
        var problems = CheckTable("en", """{ "共 {0:N0} 张": "{0} photos", "{0} 和 {1}": "{1} and {0}", "第 {0} 个": { "one": "{0}st", "other": "{1}th" }, "少了 {0} {1}": "{0}" }""");
        Assert.Equal(["en: 第 {0} 个 → {1}th", "en: 少了 {0} {1} → {0}"], problems);
    }

    private static readonly Regex Placeholder = new(@"(?<!\{)\{(\d+)(,-?\d+)?(:[^}]*)?\}(?!\})");

    private static List<string> CheckTable(string lang, string json)
    {
        var problems = new List<string>();
        if (!Supported.Any(s => s.Tag == lang)) problems.Add($"{lang}: not a supported language");
        foreach (var (key, values) in ReadTable(json))
        {
            var zh = key.Contains('|') ? key[(key.IndexOf('|') + 1)..] : key;
            var want = Placeholder.Matches(zh).Select(m => m.Groups[1].Value).Distinct().Order().ToList();
            foreach (var v in values)
                if (!Placeholder.Matches(v).Select(m => m.Groups[1].Value).Distinct().Order().SequenceEqual(want))
                    problems.Add($"{lang}: {key} → {v}");
        }
        return problems;
    }
}
