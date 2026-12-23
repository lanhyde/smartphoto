using System.Globalization;
using System.Text;

namespace SmartPhoto.Core.Ocr;

/// <summary>
/// 识别结果的整理（式样书 docs/design/ocr.md 3.2、3.4）：
///   · Windows OCR 在每个中日文字之间插一个空格（「白 描 是 一 款」），直接存会搜不到：
///     去掉 CJK 字符之间、以及 CJK 字符和标点之间的空格；拉丁字母、数字之间的空格保留。
///   · Unicode NFKC：全角字母数字 → 半角，半角片假名 → 全角。
///   · 多种语言的结果都存（搜到哪个都算），大图里按假名比例选一份显示。
/// </summary>
public static class OcrText
{
    /// <summary>
    /// 日文结果里假名（不计「ー」「・」）占全部文字的比例达到这个值、并且至少有 <see cref="MinKanaForJapanese"/> 个假名，
    /// 大图里就显示日文那份。第 2 步真库实测：真正的日文一般 25% 以上；日文引擎认中文时会冒出 5–20% 的假名
    ///（很多是把汉字「一」认成长音符「ー」），原来的 5% 会把一半中文截屏判成日文。
    /// </summary>
    public const double KanaRatioForJapanese = 0.20;

    public const int MinKanaForJapanese = 3;

    /// <summary>整理一段文字（一行，或者搜索词）。</summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(s.Length);
        // 先把各种空白收成一个普通空格
        bool space = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch)) { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(ch);
        }
        // 再去掉 CJK 旁边的空格：两边都是 CJK，或者一边是 CJK、另一边是标点
        var t = sb.ToString();
        var o = new StringBuilder(t.Length);
        for (int i = 0; i < t.Length; i++)
        {
            if (t[i] == ' ' && i > 0 && i + 1 < t.Length)
            {
                char l = t[i - 1], r = t[i + 1];
                bool lc = IsCjk(l), rc = IsCjk(r);
                if ((lc && (rc || IsPunct(r))) || (rc && IsPunct(l))) continue;
            }
            o.Append(t[i]);
        }
        return o.ToString();
    }

    /// <summary>
    /// 把几种语言的结果合成一条记录：搜索用的文字（每种语言一段，段内一行一行，段之间空一行）、
    /// 显示用的语言和它的行（行里的文字已整理，空行去掉）。
    /// </summary>
    public static (string Text, string? DisplayLanguage, IReadOnlyList<OcrLine> Lines) Combine(IReadOnlyList<OcrLanguageResult> results)
    {
        var cleaned = results
            .Select(r => (r.Language, Lines: DropJunk(r.Lines.Select(l => l with { Text = Normalize(l.Text) }).ToList())))
            .ToList();
        var text = string.Join("\n\n", cleaned.Where(c => c.Lines.Count > 0).Select(c => string.Join("\n", c.Lines.Select(l => l.Text))));
        var display = ChooseDisplay(cleaned.Select(c => (c.Language, (IReadOnlyList<OcrLine>)c.Lines)).ToList());
        var lines = display is null ? [] : cleaned.First(c => c.Language == display).Lines;
        return (text, display, lines);
    }

    /// <summary>
    /// 选一份在大图里显示：日文那份假名占 5% 以上就用日文，否则用中文那份；都没有就用字最多的那份。
    /// 所有结果都没字时返回 null。
    /// </summary>
    public static string? ChooseDisplay(IReadOnlyList<(string Language, IReadOnlyList<OcrLine> Lines)> results)
    {
        var withText = results.Where(r => r.Lines.Count > 0).ToList();
        if (withText.Count == 0) return null;
        foreach (var r in withText.Where(r => IsJapanese(r.Language)))
        {
            var all = string.Concat(r.Lines.Select(l => l.Text));
            if (KanaRatio(all) >= KanaRatioForJapanese && KanaCount(all) >= MinKanaForJapanese) return r.Language;
        }
        var chinese = withText.FirstOrDefault(r => r.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        if (chinese.Language is not null) return chinese.Language;
        return withText.MaxBy(r => r.Lines.Sum(l => l.Text.Length)).Language;
    }

    /// <summary>一行里有效字符（字母、数字、汉字、假名，不算标点和「ー」「・」）少于这个数就丢掉。</summary>
    public const int MinCharsPerLine = 2;

    /// <summary>一种语言的结果里有效字符加起来少于这个数，就当作没认出文字。</summary>
    public const int MinCharsPerResult = 4;

    /// <summary>
    /// 去掉乱码（第 5 步真库实测）：相机照片里的纹理、树叶常被认成零星的字（「→ 物さ」「彡这」「地ト・ル・ドを・」）。
    /// Windows OCR 不给置信度，只能按字数过滤：每行至少 2 个有效字符，整份至少 4 个。
    /// </summary>
    internal static List<OcrLine> DropJunk(List<OcrLine> lines)
    {
        var kept = lines.Where(l => MeaningfulChars(l.Text) >= MinCharsPerLine).ToList();
        return kept.Sum(l => MeaningfulChars(l.Text)) >= MinCharsPerResult ? kept : [];
    }

    /// <summary>有效字符数：字母、数字、汉字、假名（不算标点、符号、「ー」「・」）。</summary>
    public static int MeaningfulChars(string text) =>
        text.Count(ch => char.IsLetterOrDigit(ch) && ch is not ('ー' or '・'));

    /// <summary>平假名 + 片假名（不计长音符「ー」和中点「・」）占全部非空白字符的比例。</summary>
    public static double KanaRatio(string text)
    {
        int all = text.Count(ch => !char.IsWhiteSpace(ch));
        return all == 0 ? 0 : (double)KanaCount(text) / all;
    }

    /// <summary>平假名 + 片假名的个数（不计「ー」「・」：日文引擎常把汉字「一」认成「ー」）。</summary>
    public static int KanaCount(string text) =>
        text.Count(ch => ch is (>= 'ぁ' and <= 'ゟ') or (>= '゠' and <= 'ヿ') && ch is not ('ー' or '・'));

    private static bool IsJapanese(string lang) => lang.StartsWith("ja", StringComparison.OrdinalIgnoreCase);

    /// <summary>汉字、假名、CJK 符号和标点、全角形式、韩文。</summary>
    internal static bool IsCjk(char c) =>
        c is >= '⺀' and <= '鿿'     // 部首、CJK 符号标点、假名、注音、汉字……
          or >= '가' and <= '힯'     // 韩文
          or >= '豈' and <= '﫿'     // 兼容汉字
          or >= '＀' and <= '￯';    // 全角形式（NFKC 后剩下的，如 ｡）

    private static bool IsPunct(char c) =>
        char.GetUnicodeCategory(c) is UnicodeCategory.OtherPunctuation or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.DashPunctuation;

    /// <summary>字数（按 Unicode 码点算，trigram 按码点切）。</summary>
    internal static int CodePoints(string s) => s.EnumerateRunes().Count();
}
