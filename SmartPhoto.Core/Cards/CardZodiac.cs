using System.Text;

namespace SmartPhoto.Core.Cards;

/// <summary>
/// 生肖和跟年份有关的文字（docs/design/greeting-cards.md 第 3 节）：模板里写「生肖图」「{year}」「{reiwa}」，
/// 做卡的时候按贺卡的年份换成那一年的（同一套模板每年都能用）。
/// </summary>
public static class CardZodiac
{
    /// <summary>生肖图的文件名（Assets/cards/zodiac/&lt;风格&gt;/&lt;名字&gt;.png），子鼠开始。</summary>
    public static readonly string[] Names = ["rat", "ox", "tiger", "rabbit", "dragon", "snake", "horse", "goat", "monkey", "rooster", "dog", "pig"];

    private const string EtoJa = "子丑寅卯辰巳午未申酉戌亥";
    private const string AnimalZh = "鼠牛虎兔龙蛇马羊猴鸡狗猪";

    /// <summary>这一年是第几个生肖（0 = 鼠）。2020 年是鼠年。</summary>
    public static int IndexOf(int year) => ((year - 2020) % 12 + 12) % 12;

    public static string NameOf(int year) => Names[IndexOf(year)];

    /// <summary>
    /// 现在做的贺卡是哪一年的：10–12 月做的是下一年的年賀状，1–9 月是今年的（过了元旦才寄的、或者别的贺卡）。
    /// </summary>
    public static int CardYear(DateTime today) => today.Month >= 10 ? today.Year + 1 : today.Year;

    /// <summary>
    /// 换掉文字里的年份占位：{year} → 2027，{eto} → 未（日文）/ 羊（中文），{reiwa} → 令和九年（令和元年 = 2019；中文也写令和）。
    /// </summary>
    public static string Expand(string text, int year, CardLanguage lang)
    {
        if (text.IndexOf('{') < 0) return text;
        int i = IndexOf(year);
        return text
            .Replace("{year}", year.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("{eto}", (lang == CardLanguage.Zh ? AnimalZh : EtoJa)[i].ToString())
            .Replace("{reiwa}", Reiwa(year));
    }

    /// <summary>令和几年，用汉字数字：2019 → 令和元年，2027 → 令和九年，2030 → 令和十二年。</summary>
    public static string Reiwa(int year)
    {
        int n = year - 2018;
        return n <= 1 ? "令和元年" : $"令和{KanjiNumber(n)}年";
    }

    /// <summary>1–99 的汉字数字（十、十一、二十三）。</summary>
    public static string KanjiNumber(int n)
    {
        const string digits = "〇一二三四五六七八九";
        if (n is < 1 or > 99) return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        int tens = n / 10, ones = n % 10;
        if (tens > 1) sb.Append(digits[tens]);
        if (tens > 0) sb.Append('十');
        if (ones > 0) sb.Append(digits[ones]);
        return sb.ToString();
    }
}
