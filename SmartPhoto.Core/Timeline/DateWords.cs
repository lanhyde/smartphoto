using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Timeline;

/// <summary>
/// 搜索框里按界面语言写的日期（docs/design/i18n-setup-wizard.md 第 10 节第 5 条）：
/// 「May 2024」「3 mai 2024」「3. Mai 2024」「3 мая」「2024년 5월 3일」「tháng 5 năm 2024」「Mai」「5월」，
/// 也认数字写法「03.05.2024」「3/5/2024」（日月顺序按这种语言）。中文写法另外认（<see cref="PhotoSearch"/>）。
/// 月份名、星期名用这种语言的区域格式；星期名忽略（时间线标题「Montag, 30. November」整句贴进来也能搜）。
/// </summary>
public static partial class DateWords
{
    /// <summary>解析出的日期：年、月、日都可能没有（至少有月或年）。</summary>
    public readonly record struct Parts(int? Year, int? Month, int? Day)
    {
        public bool Matches(DateTime t) =>
            (Year is not { } y || t.Year == y) && (Month is not { } m || t.Month == m) && (Day is not { } d || t.Day == d);
    }

    private sealed record Words(Dictionary<string, int> FullMonths, Dictionary<string, int> ShortMonths, HashSet<string> Skip, bool DayFirst);

    private static readonly Dictionary<string, Words> s_cache = new(StringComparer.Ordinal);

    /// <summary>
    /// 一个词或几个连着的词是不是这种语言的日期。只有月份缩写、没有数字的（西班牙语「mar」= 海）不算；
    /// 只有一个数字的不算（「2024」由中文规则处理，「3」不是日期）。
    /// </summary>
    public static Parts? TryParse(string phrase, CultureInfo culture)
    {
        phrase = phrase.Trim();
        if (phrase.Length == 0) return null;
        var words = WordsFor(culture);

        // 纯数字的完整日期：日月顺序按这种语言（年在前的「2024/5/3」由中文规则处理）
        if (NumericRx().Match(phrase) is { Success: true } n)
        {
            int a = int.Parse(n.Groups[1].ValueSpan), b = int.Parse(n.Groups[2].ValueSpan), y = int.Parse(n.Groups[3].ValueSpan);
            var (mo, d) = words.DayFirst ? (b, a) : (a, b);
            return Valid(y, mo, d) ? new Parts(y, mo, d) : null;
        }

        int? year = null, month = null, day = null;
        bool named = false, numbers = false;
        string? pending = null;   // 「tháng」「năm」「ngày」：下一个数字是月 / 年 / 日
        var pieces = PieceRx().Matches(phrase).Select(m => m.Value).ToList();
        if (pieces.Count == 0) return null;
        for (int i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            if (char.IsAsciiDigit(p[0]))
            {
                if (p.Length > 4) return null;
                int v = int.Parse(p);
                numbers = true;
                // 韩语：数字后面紧跟「년 / 월 / 일」
                var marker = pending ?? (i + 1 < pieces.Count ? KoreanMarker(pieces[i + 1]) : null);
                if (pending is null && marker is not null) i++;
                pending = null;
                switch (marker)
                {
                    case "y": if (year is not null) return null; year = v; named = true; continue;
                    case "m": if (month is not null) return null; month = v; named = true; continue;
                    case "d": if (day is not null) return null; day = v; continue;
                }
                if (p.Length == 4) { if (year is not null) return null; year = v; }
                else if (p.Length <= 2 && day is null) day = v;
                else return null;
                continue;
            }
            var w = Fold(p);
            if (pending is not null) return null;
            switch (w)
            {
                case "thang" or "thg": pending = "m"; continue;
                case "nam": pending = "y"; continue;
                case "ngay": pending = "d"; continue;
            }
            if (words.Skip.Contains(w)) continue;
            if (words.FullMonths.TryGetValue(w, out var fm) || words.ShortMonths.TryGetValue(w, out fm))
            {
                if (month is not null) return null;
                month = fm;
                named = true;
                continue;
            }
            return null;
        }
        if (pending is not null || !named) return null;
        // 只有缩写、没有数字：不当日期（「mar」「jun」可能是别的词）
        if (month is not null && !numbers && !pieces.Any(p => words.FullMonths.ContainsKey(Fold(p)))) return null;
        if (day is not null && month is null) return null;
        if (month is { } mm && mm is < 1 or > 12) return null;
        if (year is { } yy && yy is < 1900 or > 2100) return null;
        if (day is { } dd && (dd < 1 || dd > DateTime.DaysInMonth(year ?? 2000, month!.Value))) return null;
        if (year is null && month is null) return null;
        return new Parts(year, month, day);
    }

    private static string? KoreanMarker(string next) => next switch { "년" => "y", "월" => "m", "일" => "d", _ => null };

    private static bool Valid(int y, int mo, int d) =>
        y is >= 1900 and <= 2100 && mo is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, mo);

    private static Words WordsFor(CultureInfo culture)
    {
        lock (s_cache)
        {
            if (s_cache.TryGetValue(culture.Name, out var cached)) return cached;
            var f = culture.DateTimeFormat;
            var full = new Dictionary<string, int>(StringComparer.Ordinal);
            var shortNames = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < 12; i++)
            {
                foreach (var n in new[] { f.MonthNames[i], f.MonthGenitiveNames[i] }) AddName(full, n, i + 1);
                foreach (var n in new[] { f.AbbreviatedMonthNames[i], f.AbbreviatedMonthGenitiveNames[i] }) AddName(shortNames, n, i + 1);
            }
            foreach (var k in full.Keys) shortNames.Remove(k);
            var skip = new HashSet<string>(StringComparer.Ordinal) { "de", "del", "di", "du", "le", "la", "el", "il", "of", "the", "г", "er", "st", "nd", "rd", "th" };
            foreach (var n in f.DayNames.Concat(f.AbbreviatedDayNames))
                foreach (Match m in PieceRx().Matches(n)) skip.Add(Fold(m.Value));
            // 越南语星期「Thứ Hai」「Chủ Nhật」拆开后的字：hai / ba… 也是数词，只有跟在 thứ 后面才是星期，这里简单都跳过
            var pattern = f.ShortDatePattern.TrimStart();
            var words = new Words(full, shortNames, skip, pattern.Length > 0 && pattern[0] == 'd');
            s_cache[culture.Name] = words;
            return words;
        }
    }

    private static void AddName(Dictionary<string, int> map, string name, int month)
    {
        foreach (Match m in PieceRx().Matches(name))
        {
            if (char.IsAsciiDigit(m.Value[0])) return;   // 韩语「5월」、越南语「Tháng 5」：月份名本身是数字，不用查表
        }
        var key = Fold(name.Trim().TrimEnd('.'));
        if (key.Length > 0) map.TryAdd(key, month);
    }

    /// <summary>小写、去掉重音（「février」「fevrier」一样），去掉结尾的点。</summary>
    internal static string Fold(string s)
    {
        var d = s.Trim().TrimEnd('.').ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Replace('đ', 'd').Normalize(NormalizationForm.FormC);
    }

    [GeneratedRegex(@"^(\d{1,2})[./-](\d{1,2})[./-](\d{4})$")]
    private static partial Regex NumericRx();

    // 数字一段、字母一段（各种文字），标点、空格分开
    [GeneratedRegex(@"\d+|[\p{L}\p{M}]+")]
    private static partial Regex PieceRx();
}
