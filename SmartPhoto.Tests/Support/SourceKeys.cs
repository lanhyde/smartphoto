using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartPhoto.Tests.Support;

/// <summary>
/// 列出源代码里全部要翻译的句子，钥匙和运行时 <c>Loc</c> 查表用的完全一样（docs/design/i18n-setup-wizard.md 第 6 节「导出脚本」）：
///   - <c>L("…")</c>：字符串本身（转义处理过）；
///   - <c>L($"共 {n:N0} 张")</c>：「共 {0:N0} 张」，洞按顺序编号，保留对齐和格式；字面的大括号写成 {{ }}；
///   - <c>L("打开", "开关")</c> / <c>{l:T Text='打开' Context='开关'}</c>：「开关|打开」。
/// 认不出的写法（拼接、变量）放进 <see cref="Result.Unsupported"/>。
/// </summary>
public static class SourceKeys
{
    /// <summary>用到的地方。<see cref="Start"/>–<see cref="End"/>：C# 是整个字符串字面量，XAML 是 Text='…' 引号里面。</summary>
    public sealed record Use(string File, int Line, string Snippet)
    {
        public int Start { get; init; }
        public int End { get; init; }
        public bool IsXaml => File.EndsWith(".xaml", StringComparison.Ordinal);
    }

    public sealed record Key(string Text, bool IsFormat, List<Use> Uses);

    public sealed class Result
    {
        public Dictionary<string, Key> Keys { get; } = new(StringComparer.Ordinal);
        public List<Use> Unsupported { get; } = [];

        internal void Add(string key, bool isFormat, Use use)
        {
            if (!Keys.TryGetValue(key, out var k)) Keys[key] = k = new Key(key, isFormat, []);
            k.Uses.Add(use);
        }
    }

    public static Result Collect(string root)
    {
        var result = new Result();
        foreach (var rel in SourceStrings.SourceFiles(root))
        {
            var text = File.ReadAllText(Path.Combine(root, rel));
            if (rel.EndsWith(".xaml", StringComparison.Ordinal)) CollectXaml(rel, text, result);
            else if (!rel.StartsWith("SmartPhoto.Core/Localization/", StringComparison.Ordinal)) CollectCs(rel, text, result);
        }
        return result;
    }

    // ---------------- C# ----------------

    private static readonly Regex Call = new(@"(?<![\w.])L\(\s*$", RegexOptions.Compiled);

    private static void CollectCs(string rel, string s, Result result)
    {
        foreach (var (start, end) in SourceStrings.LiteralSpans(s))
        {
            var before = s[Math.Max(0, start - 40)..start];
            if (!Call.IsMatch(before)) continue;
            var use = new Use(rel, LineOf(s, start), SnippetAt(s, start)) { Start = start, End = end };
            var after = s[end..Math.Min(s.Length, end + 400)];
            string? context = null;
            var m = Regex.Match(after, @"^\s*,\s*(@?""(?:[^""\\]|\\.|"""")*"")\s*\)");
            if (m.Success) context = KeyOf(m.Groups[1].Value, out _);
            else if (!Regex.IsMatch(after, @"^\s*\)")) { result.Unsupported.Add(use); continue; }
            var key = KeyOf(s[start..end], out var isFormat);
            if (key is null || context is null && m.Success) { result.Unsupported.Add(use); continue; }
            result.Add(context is null ? key : context + "|" + key, isFormat, use);
        }
    }

    /// <summary>一个字符串字面量（源代码原样）→ 钥匙。带变量的：isFormat = true（钥匙是 string.Format 的格式）。</summary>
    public static string? KeyOf(string lit, out bool isFormat) => KeyOf(lit, out isFormat, null);

    private static string? KeyOf(string lit, out bool isFormat, List<string>? holes)
    {
        var i = 0; var dollars = 0; var verbatim = false;
        while (i < lit.Length && lit[i] is '$' or '@') { if (lit[i] == '$') dollars++; else verbatim = true; i++; }
        isFormat = dollars > 0;
        var quotes = 0;
        while (i + quotes < lit.Length && lit[i + quotes] == '"') quotes++;
        var sb = new StringBuilder();
        int n = 0;
        if (quotes >= 3)
        {
            var body = lit[(i + quotes)..^quotes];
            if (body.Contains('\n')) body = RawMultiline(body);
            for (int j = 0; j < body.Length;)
            {
                if (dollars > 0 && body[j] == '{' && CountRun(body, j, '{') >= dollars)
                {
                    var run = CountRun(body, j, '{');
                    for (int k = 0; k < run - dollars; k++) sb.Append("{{");
                    var open = j + run;
                    var close = HoleEnd(body, open);
                    holes?.Add(body[open..close]);
                    AppendHole(sb, body[open..close], n++);
                    j = close + dollars;
                    continue;
                }
                var c = body[j++];
                if (dollars > 0 && c is '{' or '}') sb.Append(c).Append(c); else sb.Append(c);
            }
            return sb.ToString();
        }
        i++; // 开头的 "
        var endQuote = lit.Length - 1;
        while (i < endQuote)
        {
            var c = lit[i];
            if (verbatim && c == '"' && lit[i + 1] == '"') { sb.Append('"'); i += 2; continue; }
            if (!verbatim && c == '\\') { i = Unescape(lit, i, sb); continue; }
            if (dollars > 0 && c == '{')
            {
                if (lit[i + 1] == '{') { sb.Append("{{"); i += 2; continue; }
                var close = HoleEnd(lit, i + 1);
                holes?.Add(lit[(i + 1)..close]);
                AppendHole(sb, lit[(i + 1)..close], n++);
                i = close + 1;
                continue;
            }
            if (dollars > 0 && c == '}') { sb.Append("}}"); i += lit[i + 1] == '}' ? 2 : 1; continue; }
            sb.Append(c); i++;
        }
        return sb.ToString();
    }

    private static int CountRun(string s, int i, char c) { var j = i; while (j < s.Length && s[j] == c) j++; return j - i; }

    /// <summary>多行原始字符串：去掉第一行、最后一行和结尾那行的缩进。</summary>
    private static string RawMultiline(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var indent = lines[^1];
        return string.Join("\n", lines[1..^1].Select(l => l.StartsWith(indent, StringComparison.Ordinal) ? l[indent.Length..] : l));
    }

    /// <summary>洞的结尾（对应的右大括号）：跳过里面的括号、字符串、字符。</summary>
    private static int HoleEnd(string s, int i)
    {
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c is '"' or '$' or '@' && (c == '"' || i + 1 < s.Length && s[i + 1] is '"' or '$' or '@'))
            {
                var spans = new List<(int, int)>();
                SourceStrings.ReadLiteral(s, i, spans);
                i = spans.Count > 0 ? spans[^1].Item2 : i + 1;
                // ReadLiteral 把里面套着的也记下来了，最外面那个是最后一个
                continue;
            }
            if (c == '\'') { i = s.IndexOf('\'', i + (s[i + 1] == '\\' ? 3 : 2)) + 1; continue; }
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == '}') { if (depth == 0) return i; depth--; }
            i++;
        }
        return s.Length;
    }

    /// <summary>洞 <c>expr[,align][:format]</c> → <c>{n[,align][:format]}</c>。</summary>
    private static void AppendHole(StringBuilder sb, string hole, int n)
    {
        int depth = 0, comma = -1, colon = -1;
        for (int i = 0; i < hole.Length && colon < 0; i++)
        {
            var c = hole[i];
            if (c == '"' || c == '\'')
            {
                var q = c; i++;
                while (i < hole.Length && hole[i] != q) { if (hole[i] == '\\') i++; i++; }
                continue;
            }
            // 尖括号不算（「a > 0 ? … : …」里的 > 是比较）；泛型里的逗号在洞里几乎没有
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth--;
            else if (depth == 0 && c == ',' && comma < 0) comma = i;
            else if (depth == 0 && c == ':' && !(i + 1 < hole.Length && hole[i + 1] == ':') && !(i > 0 && hole[i - 1] == ':')) colon = i;
        }
        sb.Append('{').Append(n.ToString(CultureInfo.InvariantCulture));
        if (comma >= 0) sb.Append(',').Append(hole[(comma + 1)..(colon >= 0 ? colon : hole.Length)].Trim());
        if (colon >= 0) sb.Append(':').Append(hole[(colon + 1)..]);
        sb.Append('}');
    }

    private static int Unescape(string s, int i, StringBuilder sb)
    {
        var e = s[i + 1];
        switch (e)
        {
            case 'n': sb.Append('\n'); return i + 2;
            case 'r': sb.Append('\r'); return i + 2;
            case 't': sb.Append('\t'); return i + 2;
            case '0': sb.Append('\0'); return i + 2;
            case 'u':
                sb.Append((char)int.Parse(s.AsSpan(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                return i + 6;
            case 'x':
            {
                var j = i + 2;
                while (j < s.Length && j < i + 6 && Uri.IsHexDigit(s[j])) j++;
                sb.Append((char)int.Parse(s.AsSpan(i + 2, j - i - 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                return j;
            }
            default: sb.Append(e); return i + 2;
        }
    }

    // ---------------- XAML ----------------

    private static readonly Regex Xaml = new(
        @"(?<attr>[\w:.]+)\s*=\s*""\{l:T\s+(?<args>(?:[^'}]|'(?:[^'\\]|\\.)*')*)\}""", RegexOptions.Compiled);
    private static readonly Regex XamlArg = new(@"(?<name>Text|Context)\s*=\s*'(?<v>(?:[^'\\]|\\.)*)'", RegexOptions.Compiled);
    private static readonly Regex XamlComment = new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);

    private static void CollectXaml(string rel, string s, Result result)
    {
        // 注释换成等长的空白（位置不变）
        s = XamlComment.Replace(s, m => new string(m.Value.Select(c => c is '\n' or '\r' ? c : ' ').ToArray()));
        foreach (Match m in Xaml.Matches(s))
        {
            string? text = null, context = null;
            int start = 0, end = 0;
            foreach (Match a in XamlArg.Matches(m.Groups["args"].Value))
            {
                var v = Regex.Replace(System.Net.WebUtility.HtmlDecode(a.Groups["v"].Value), @"\\(.)", "$1");
                if (a.Groups["name"].Value == "Text")
                {
                    text = v;
                    start = m.Groups["args"].Index + a.Groups["v"].Index;
                    end = start + a.Groups["v"].Length;
                }
                else context = v;
            }
            var use = new Use(rel, LineOf(s, m.Index), XamlSnippet(s, m.Index, m.Groups["attr"].Value)) { Start = start, End = end };
            if (text is null) { result.Unsupported.Add(use); continue; }
            result.Add(context is { Length: > 0 } ? context + "|" + text : text, false, use);
        }
    }

    private static string XamlSnippet(string s, int index, string attr)
    {
        var tag = s.LastIndexOf('<', index);
        var name = tag >= 0 ? Regex.Match(s[(tag + 1)..], @"^[\w:.]+").Value : "";
        return $"<{name} {attr}=…>";
    }

    // ---------------- 改写原文 ----------------

    private static readonly Regex Placeholder = new(@"\{\{|\}\}|\{\d+(?:,[^:}]*)?(?::[^}]*)?\}", RegexOptions.Compiled);

    /// <summary>
    /// 把源代码里的句子改成新的说法（钥匙 → 新钥匙，「提示|」部分不能变）。变量按编号放回原来的表达式（新钥匙里每个变量
    /// 和原来写法一样、只出现一次、顺序不变——顺序变了编号就变，译文对不上）。返回做不了的（原始字符串等，要手改）。
    /// </summary>
    public static List<string> Rewrite(string root, IReadOnlyDictionary<string, string> map)
    {
        var problems = new List<string>();
        var result = Collect(root);
        var edits = new Dictionary<string, List<(int Start, int End, string Text)>>(StringComparer.Ordinal);
        foreach (var (oldKey, newKey) in map)
        {
            if (oldKey == newKey) continue;
            if (!result.Keys.TryGetValue(oldKey, out var key)) { problems.Add($"源代码里没有：{oldKey}"); continue; }
            var bar = oldKey.IndexOf('|');
            var prefix = bar >= 0 ? oldKey[..(bar + 1)] : "";
            if (!newKey.StartsWith(prefix, StringComparison.Ordinal) || bar < 0 && newKey.Contains('|') && oldKey.Contains('|'))
            { problems.Add($"提示不能变：{oldKey} → {newKey}"); continue; }
            var text = newKey[prefix.Length..];
            foreach (var use in key.Uses)
            {
                var source = File.ReadAllText(Path.Combine(root, use.File));
                var lit = source[use.Start..use.End];
                var why = "";
                var replaced = use.IsXaml ? XamlValue(text) : CsLiteral(lit, key.IsFormat, oldKey[prefix.Length..], text, out why);
                if (replaced is null) { problems.Add($"{use.File}:{use.Line} 要手改（{why}）：{oldKey} → {newKey}"); continue; }
                if (!edits.TryGetValue(use.File, out var list)) edits[use.File] = list = [];
                list.Add((use.Start, use.End, replaced));
            }
        }
        foreach (var (file, list) in edits)
        {
            // 套在另一句里的（L($"…{L("…")}…")）：外面那句整个换掉时会盖掉里面的改动
            var nested = list.Where(i => list.Any(o => o != i && o.Start <= i.Start && i.End <= o.End)).ToList();
            foreach (var i in nested) problems.Add($"{file}: 套在另一句里，这个文件没改，要手改：{i.Text}");
            if (nested.Count > 0) continue;
            var path = Path.Combine(root, file);
            var bytes = File.ReadAllBytes(path);
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var s = File.ReadAllText(path);
            foreach (var (start, end, text) in list.OrderByDescending(e => e.Start)) s = s[..start] + text + s[end..];
            File.WriteAllText(path, s, new UTF8Encoding(bom));
        }
        return problems;
    }

    /// <summary>XAML 的 Text='…' 里面的写法。</summary>
    private static string XamlValue(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
            sb.Append(c switch
            {
                '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\\' => "\\\\", '\'' => "\\'",
                '\n' => "&#10;", _ => c.ToString(),
            });
        return sb.ToString();
    }

    /// <summary>按原来字面量的写法（$ / @ / 普通）写出新的字面量；原始字符串（\"\"\"）返回 null。</summary>
    private static string? CsLiteral(string lit, bool isFormat, string oldText, string newText, out string why)
    {
        why = "";
        var holes = new List<string>();
        KeyOf(lit, out _, holes);
        int i = 0; bool verbatim = false;
        while (i < lit.Length && lit[i] is '$' or '@') { if (lit[i] == '@') verbatim = true; i++; }
        if (lit.Length > i + 2 && lit[i + 1] == '"' && lit[i + 2] == '"') { why = "原始字符串"; return null; }
        var old = isFormat
            ? Placeholder.Matches(oldText).Select(m => m.Value).Where(v => v is not ("{{" or "}}")).ToList()
            : [];
        var used = new HashSet<int>();
        var sb = new StringBuilder(lit[..i]).Append('"');
        for (int j = 0; j < newText.Length;)
        {
            if (isFormat)
            {
                var m = Placeholder.Match(newText, j);
                if (m.Success && m.Index == j)
                {
                    if (m.Value is "{{" or "}}") sb.Append(m.Value);
                    else
                    {
                        var n = old.IndexOf(m.Value);
                        if (n != used.Count) { why = "变量要和原来一样、顺序不变"; return null; }
                        used.Add(n);
                        sb.Append('{').Append(holes[n]).Append('}');
                    }
                    j += m.Length;
                    continue;
                }
                if (newText[j] is '{' or '}') { why = "大括号"; return null; }
            }
            var c = newText[j++];
            if (verbatim) sb.Append(c == '"' ? "\"\"" : c.ToString());
            else sb.Append(c switch { '\\' => "\\\\", '"' => "\\\"", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", _ => c.ToString() });
        }
        if (used.Count != old.Count) { why = "少了变量"; return null; }
        return sb.Append('"').ToString();
    }

    // ---------------- 共用 ----------------

    private static int LineOf(string s, int index)
    {
        var n = 1;
        for (int i = 0; i < index; i++) if (s[i] == '\n') n++;
        return n;
    }

    private static string SnippetAt(string s, int index)
    {
        var a = s.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var b = s.IndexOf('\n', index); if (b < 0) b = s.Length;
        var line = s[a..b].Trim();
        return line.Length > 200 ? line[..200] + "…" : line;
    }
}
