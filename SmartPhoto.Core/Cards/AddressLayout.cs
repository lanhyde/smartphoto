using System.Text;

namespace SmartPhoto.Core.Cards;

/// <summary>竖排的一段字：<see cref="TateChuYoko"/> 为 true 时这段（两位数字）横着放进一格（縦中横）。</summary>
public sealed record VerticalRun(string Text, bool TateChuYoko);

/// <summary>宛名的一个人：姓、名、敬称。<see cref="SameFamily"/>：连名里和本人同姓，姓不印（留出同样宽的空，名对齐）。</summary>
public sealed record NameLine(string Family, string Given, string Honorific, bool SameFamily);

/// <summary>宛名的姓名部分：几个人（第一个是本人），公司名、部门（有的话印在姓名右边），只有公司名时公司后面的敬称（御中）。</summary>
public sealed record NameLayout(IReadOnlyList<NameLine> People, string Company, string Department, string? OrgHonorific);

/// <summary>
/// 宛名面排版里不用画图的部分（docs/design/card-address.md 第 3 节）：竖排时数字怎么写、地址怎么分列、连名怎么排。
/// 字号和位置由渲染（Imaging/AddressRenderer）按模板算，这里不管。
/// </summary>
public static class AddressLayout
{
    /// <summary>竖排地址里数字之间的「-」换成的字（竖排时字体会把它转成竖线）。</summary>
    public const char VerticalDash = '―';

    private const string KanjiDigitChars = "〇一二三四五六七八九";

    private static readonly string[] Prefectures =
    [
        "北海道", "青森県", "岩手県", "宮城県", "秋田県", "山形県", "福島県", "茨城県", "栃木県", "群馬県", "埼玉県", "千葉県", "東京都", "神奈川県",
        "新潟県", "富山県", "石川県", "福井県", "山梨県", "長野県", "岐阜県", "静岡県", "愛知県", "三重県", "滋賀県", "京都府", "大阪府", "兵庫県",
        "奈良県", "和歌山県", "鳥取県", "島根県", "岡山県", "広島県", "山口県", "徳島県", "香川県", "愛媛県", "高知県", "福岡県", "佐賀県", "長崎県",
        "熊本県", "大分県", "宮崎県", "鹿児島県", "沖縄県",
    ];

    private static bool IsDigit(char c) => c is >= '0' and <= '9' or >= '０' and <= '９';
    private static int DigitValue(char c) => c <= '9' ? c - '0' : c - '０';
    private static bool IsKanjiDigit(char c) => KanjiDigitChars.Contains(c);
    private static bool IsDash(char c) => c is '-' or '－' or '‐' or '‑' or '−' or '–' or '—' or '―' or 'ｰ' or 'ー';

    /// <summary>
    /// 竖排用的字。<paramref name="kanjiDigits"/> 开：数字一个一个换成汉数字（1-2-3 → 一―二―三，10 → 一〇）。
    /// 关：两位数用縦中横，一位和三位以上换成全角一个字一格。两种都把数字之间的「-」「ー」换成 <see cref="VerticalDash"/>，
    /// 其它半角字母符号换成全角（竖排时立着），半角空格换成全角空格。相邻的普通字合成一段。
    /// </summary>
    public static IReadOnlyList<VerticalRun> ToVertical(string? text, bool kanjiDigits)
    {
        var runs = new List<VerticalRun>();
        if (string.IsNullOrEmpty(text)) return runs;
        var sb = new StringBuilder();
        void Flush()
        {
            if (sb.Length > 0) runs.Add(new VerticalRun(sb.ToString(), false));
            sb.Clear();
        }
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (IsDigit(c))
            {
                int j = i;
                while (j < text.Length && IsDigit(text[j])) j++;
                var digits = text[i..j];
                if (kanjiDigits)
                    foreach (var d in digits) sb.Append(KanjiDigitChars[DigitValue(d)]);
                else if (digits.Length == 2)
                {
                    Flush();
                    runs.Add(new VerticalRun(new string(digits.Select(d => (char)('0' + DigitValue(d))).ToArray()), true));
                }
                else
                    foreach (var d in digits) sb.Append((char)('０' + DigitValue(d)));
                i = j - 1;
                continue;
            }
            if (IsDash(c) && i > 0 && i + 1 < text.Length && (IsDigit(text[i - 1]) || IsKanjiDigit(text[i - 1])) && (IsDigit(text[i + 1]) || IsKanjiDigit(text[i + 1])))
            {
                sb.Append(VerticalDash);
                continue;
            }
            if (c == ' ') sb.Append('　');
            else if (c is > ' ' and <= '~') sb.Append((char)(c - 0x21 + 0xFF01));
            else sb.Append(c);
        }
        Flush();
        return runs;
    }

    /// <summary><see cref="ToVertical"/> 连成一个字符串（縦中横的段照原样连上），测试和估长度用。</summary>
    public static string ToVerticalString(string? text, bool kanjiDigits) => string.Concat(ToVertical(text, kanjiDigits).Select(r => r.Text));

    /// <summary>
    /// 地址一列放不下时分成几列。<paramref name="fits"/>：这段字一列放得下吗（渲染按字号量；测试用字数）。
    /// 分的地方先挑：都道府県后面、番地（第一个数字）前面；不在数字中间、不拆代理对；都不行时放得下多少就放多少。
    /// </summary>
    public static IReadOnlyList<string> BreakColumns(string? text, Func<string, bool> fits)
    {
        var s = (text ?? "").Trim();
        var cols = new List<string>();
        if (s.Length == 0) return cols;
        var preferred = PreferredBreaks(s);
        int start = 0;
        while (start < s.Length)
        {
            var rest = s[start..];
            if (fits(rest)) { cols.Add(rest); break; }
            // 放得下的最长一段
            int max = start;
            for (int i = start + 1; i < s.Length; i++)
            {
                if (!CanBreak(s, i)) continue;
                if (fits(s[start..i])) max = i;
                else break;
            }
            if (max == start)
            {
                // 一个字都放不下（字号太大）：至少放一个字，免得死循环
                max = start + 1;
                while (max < s.Length && !CanBreak(s, max)) max++;
            }
            else
            {
                int half = start + (max - start + 1) / 2;
                int best = preferred.Where(p => p > start && p <= max && p >= half).DefaultIfEmpty(-1).Max();
                if (best > 0) max = best;
            }
            cols.Add(s[start..max].TrimEnd());
            start = max;
            while (start < s.Length && char.IsWhiteSpace(s[start])) start++;
        }
        return cols;
    }

    private static bool CanBreak(string s, int i)
    {
        if (i <= 0 || i >= s.Length) return false;
        if (char.IsLowSurrogate(s[i])) return false;
        bool NumLike(char c) => IsDigit(c) || IsKanjiDigit(c) || c == VerticalDash;
        // 数字中间、「1-2」的「-」两边都不分
        if (NumLike(s[i - 1]) && (NumLike(s[i]) || IsDash(s[i]))) return false;
        if (IsDash(s[i - 1]) && NumLike(s[i])) return false;
        return true;
    }

    private static List<int> PreferredBreaks(string s)
    {
        var list = new List<int>();
        var pref = Prefectures.FirstOrDefault(s.StartsWith);
        if (pref is not null && pref.Length < s.Length) list.Add(pref.Length);
        for (int i = 1; i < s.Length; i++)
            if (IsDigit(s[i]) && !IsDigit(s[i - 1]) && !IsDash(s[i - 1])) { list.Add(i); break; }
        return list;
    }

    /// <summary>
    /// 姓名怎么排：本人在前，连名在后；连名的姓空着或和本人一样 → <see cref="NameLine.SameFamily"/>（姓不印，名对齐本人的名）。
    /// 没有姓名只有公司名时 People 是空的，敬称（默认御中）跟在公司 / 部门后面。
    /// </summary>
    public static NameLayout ArrangeNames(AddressEntry e)
    {
        var people = new List<NameLine>();
        string? orgHonorific = null;
        if (!e.Name.IsEmpty)
        {
            people.Add(new NameLine(e.Name.Family, e.Name.Given, e.Name.Honorific, false));
            foreach (var j in e.Joint.Take(AddressBook.MaxJoint))
            {
                if (j.IsEmpty) continue;
                bool same = j.Family.Length == 0 || j.Family == e.Name.Family;
                people.Add(new NameLine(same ? e.Name.Family : j.Family, j.Given, j.Honorific, same));
            }
        }
        else if (e.Company.Length > 0 || e.Department.Length > 0)
            orgHonorific = string.IsNullOrWhiteSpace(e.Name.Honorific) || e.Name.Honorific == AddressBook.DefaultHonorific ? "御中" : e.Name.Honorific;
        return new NameLayout(people, e.Company, e.Department, orgHonorific);
    }

    /// <summary>邮编格子里的 7 个数字；不是 7 位数字时 null（格子空着）。</summary>
    public static string? ZipDigits(string? zip) => PostalCodes.Normalize(zip);
}
