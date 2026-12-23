namespace SmartPhoto.Core.Localization;

/// <summary>日期写法（docs/design/i18n-setup-wizard.md 第 3.3 节）。</summary>
public enum DateStyle
{
    /// <summary>2026年11月 / November 2026</summary>
    YearMonth,
    /// <summary>11月30日 / November 30</summary>
    MonthDay,
    /// <summary>11月30日 星期一 / Monday, November 30</summary>
    MonthDayWeekday,
    /// <summary>2026年11月30日 / November 30, 2026</summary>
    Date,
    /// <summary>2026年11月30日 14:54 / Nov 30, 2026 2:54 PM</summary>
    DateTime,
    /// <summary>2026年11月30日 星期一 / Monday, November 30, 2026</summary>
    DateWeekday,
    /// <summary>2026年11月30日 星期一 14:54 / Monday, Nov 30, 2026 2:54 PM</summary>
    DateTimeWeekday,
}

/// <summary>
/// 按界面语言写日期。每种语言自己定写法（.NET 自带的长日期带星期、各语言不统一），
/// 月份名、星期名用这种语言的区域格式；开头字母大写（法、西、意、俄的月份名本来是小写）。
/// </summary>
public static class LocDate
{
    private static readonly Dictionary<string, string[]> Patterns = new()
    {
        //            YearMonth  MonthDay  MonthDayWeekday  Date  DateTime  DateWeekday  DateTimeWeekday
        ["zh-Hans"] = ["yyyy年M月", "M月d日", "M月d日 dddd", "yyyy年M月d日", "yyyy年M月d日 HH:mm", "yyyy年M月d日 dddd", "yyyy年M月d日 dddd HH:mm"],
        ["zh-Hant"] = ["yyyy年M月", "M月d日", "M月d日 dddd", "yyyy年M月d日", "yyyy年M月d日 HH:mm", "yyyy年M月d日 dddd", "yyyy年M月d日 dddd HH:mm"],
        ["ja"] = ["yyyy年M月", "M月d日", "M月d日 (ddd)", "yyyy年M月d日", "yyyy年M月d日 H:mm", "yyyy年M月d日 (ddd)", "yyyy年M月d日 (ddd) H:mm"],
        ["ko"] = ["yyyy년 M월", "M월 d일", "M월 d일 dddd", "yyyy년 M월 d일", "yyyy년 M월 d일 HH:mm", "yyyy년 M월 d일 dddd", "yyyy년 M월 d일 dddd HH:mm"],
        ["en"] = ["MMMM yyyy", "MMMM d", "dddd, MMMM d", "MMMM d, yyyy", "MMM d, yyyy h:mm tt", "dddd, MMMM d, yyyy", "dddd, MMM d, yyyy h:mm tt"],
        ["fr"] = ["MMMM yyyy", "d MMMM", "dddd d MMMM", "d MMMM yyyy", "d MMMM yyyy HH:mm", "dddd d MMMM yyyy", "dddd d MMMM yyyy HH:mm"],
        ["es"] = ["MMMM 'de' yyyy", "d 'de' MMMM", "dddd, d 'de' MMMM", "d 'de' MMMM 'de' yyyy", "d 'de' MMMM 'de' yyyy HH:mm", "dddd, d 'de' MMMM 'de' yyyy", "dddd, d 'de' MMMM 'de' yyyy HH:mm"],
        ["it"] = ["MMMM yyyy", "d MMMM", "dddd d MMMM", "d MMMM yyyy", "d MMMM yyyy HH:mm", "dddd d MMMM yyyy", "dddd d MMMM yyyy HH:mm"],
        ["de"] = ["MMMM yyyy", "d. MMMM", "dddd, d. MMMM", "d. MMMM yyyy", "d. MMMM yyyy HH:mm", "dddd, d. MMMM yyyy", "dddd, d. MMMM yyyy HH:mm"],
        ["ru"] = ["MMMM yyyy", "d MMMM", "dddd, d MMMM", "d MMMM yyyy", "d MMMM yyyy HH:mm", "dddd, d MMMM yyyy", "dddd, d MMMM yyyy HH:mm"],
        ["vi"] = ["'tháng' M 'năm' yyyy", "d 'tháng' M", "dddd, d 'tháng' M", "d 'tháng' M 'năm' yyyy", "d 'tháng' M 'năm' yyyy HH:mm", "dddd, d 'tháng' M 'năm' yyyy", "dddd, d 'tháng' M 'năm' yyyy HH:mm"],
    };

    /// <summary>当前界面语言的写法。</summary>
    public static string Format(DateTime d, DateStyle style) => Format(d, style, Loc.Language);

    public static string Format(DateTime d, DateStyle style, string language)
    {
        var key = language == Loc.PseudoLanguage ? Loc.Source : language;
        var patterns = Patterns.TryGetValue(key, out var p) ? p : Patterns["en"];
        var culture = Loc.CultureFor(key);
        var s = d.ToString(patterns[(int)style], culture);
        if (s.Length > 0 && char.IsLower(s[0])) s = culture.TextInfo.ToUpper(s[0]) + s[1..];
        return language == Loc.PseudoLanguage ? Loc.Pseudo(s) : s;
    }

    /// <summary>有表的语言（测试用）。</summary>
    public static IEnumerable<string> Languages => Patterns.Keys;
}
