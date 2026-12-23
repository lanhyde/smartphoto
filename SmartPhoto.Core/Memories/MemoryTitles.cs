namespace SmartPhoto.Core.Memories;

/// <summary>回忆的标题和日期写法（docs/design/memories.md 第 1 节第 3 条）。</summary>
public static class MemoryTitles
{
    /// <summary>「2018年11月3日」「2019年4月5日–7日」「2019年4月30日–5月2日」「2019年12月30日–2020年1月2日」。</summary>
    public static string DateRange(DateTime start, DateTime end)
    {
        var s = start.Date;
        var e = end.Date;
        if (e <= s) return LocDate.Format(s, DateStyle.Date);
        if (s.Year != e.Year) return L($"{s.Year}年{s.Month}月{s.Day}日–{e.Year}年{e.Month}月{e.Day}日");
        if (s.Month != e.Month) return L($"{s.Year}年{s.Month}月{s.Day}日–{e.Month}月{e.Day}日");
        return L($"{s.Year}年{s.Month}月{s.Day}日–{e.Day}日");
    }

    public static string Event(string? place, DateTime start, DateTime end) =>
        place is { Length: > 0 } ? $"{place} · {DateRange(start, end)}" : DateRange(start, end);

    public static string Trip(string? place, DateTime start, DateTime end) =>
        place is { Length: > 0 } ? L($"{place}之旅 · {DateRange(start, end)}") : L($"旅行 · {DateRange(start, end)}");

    public static string OnThisDay(int year, int month, int day) => L($"那年今天 · {LocDate.Format(new DateTime(year, month, day), DateStyle.Date)}");

    public static string Month(int year, int month) => LocDate.Format(new DateTime(year, month, 1), DateStyle.YearMonth);

    public static string Year(int year) => L($"{year}年回顾");

    /// <summary>人物回忆：「小明 · 2015–2026年」「豆豆 · 2026年」；没有年份（照片都没有真的拍摄时间）时只有名字。</summary>
    public static string Person(string name, int? firstYear, int? lastYear) => (firstYear, lastYear) switch
    {
        ({ } a, { } b) when a != b => L($"{name} · {a}–{b}年"),
        ({ } a, _) => L($"{name} · {a}年"),
        _ => name,
    };
}
