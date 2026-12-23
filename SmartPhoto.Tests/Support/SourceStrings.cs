using System.Text.RegularExpressions;
using SmartPhoto.Core.Localization;

namespace SmartPhoto.Tests.Support;

/// <summary>
/// 找源代码里还没有包装的中文界面文字（docs/design/i18n-setup-wizard.md 第 3.6 节）。
/// C#：认得注释、字符、普通 / 逐字 / 带变量 / 原始字符串，带变量的字符串里面套着的字符串也单独看。
/// 一个字符串算「包装了」：紧跟在 <c>L(</c> 后面，或者是 <c>L("…", "说明")</c> 的第二个参数。
/// XAML：属性值和元素里的文字，<c>{l:T …}</c> 算包装了；注释不看。
/// 不用翻译的（日志、搜索词、贺卡内容…）写在 tools/i18n/allow.txt。
/// </summary>
public static class SourceStrings
{
    public sealed record Hit(string File, int Line, string Text);

    public static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SmartPhoto.slnx"))) dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("SmartPhoto.slnx");
        }
    }

    /// <summary>应用和 Core 的源文件（不含测试、工具、生成的）。</summary>
    public static IEnumerable<string> SourceFiles(string root)
    {
        foreach (var f in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
        {
            if (!f.EndsWith(".cs", StringComparison.Ordinal) && !f.EndsWith(".xaml", StringComparison.Ordinal)) continue;
            var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
            if (rel.StartsWith("SmartPhoto.Tests/") || rel.StartsWith("tools/") || rel.StartsWith(".") || rel.StartsWith("docs/")
                || rel.Contains("/bin/") || rel.Contains("/obj/") || rel.StartsWith("bin/") || rel.StartsWith("obj/")) continue;
            yield return rel;
        }
    }

    /// <summary>不用翻译的：<c>file:</c> 整个文件（路径前缀），<c>before:</c> 字符串前面紧挨着的代码（正则）。</summary>
    public sealed class Allow
    {
        public List<string> Files { get; } = [];
        public List<Regex> Before { get; } = [];

        public static Allow Read(string path)
        {
            var a = new Allow();
            foreach (var raw in System.IO.File.ReadAllLines(path))
            {
                var line = raw.Split(" #", 2)[0].Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (line.StartsWith("file:")) a.Files.Add(line[5..].Trim());
                else if (line.StartsWith("before:")) a.Before.Add(new Regex(line[7..].Trim() + @"\s*$", RegexOptions.Compiled));
                else throw new InvalidDataException($"allow.txt: {raw}");
            }
            return a;
        }

        public bool CoversFile(string rel) => Files.Any(f => rel.StartsWith(f, StringComparison.Ordinal));
    }

    public static List<Hit> Unwrapped(string root, Allow allow)
    {
        var hits = new List<Hit>();
        foreach (var rel in SourceFiles(root))
        {
            if (allow.CoversFile(rel)) continue;
            var text = File.ReadAllText(Path.Combine(root, rel));
            hits.AddRange(rel.EndsWith(".xaml") ? ScanXaml(rel, text) : ScanCs(rel, text, allow));
        }
        return hits;
    }

    /// <summary>汉字、假名、谚文，或者中文标点、全角符号（「、」「（」这些分隔符英文里也要换）。</summary>
    public static bool HasChinese(string s) =>
        s.Any(c => Loc.IsCjk(c) || c is >= '\u3000' and <= '\u303f' or >= '\uff00' and <= '\uffef');

    // ---------------- C# ----------------

    private sealed record Lit(int Start, int End, string Body);

    /// <summary>全部字符串字面量的位置 [Start, End)（源代码原样，包括 $ @ 和引号；洞里套着的也算）。</summary>
    public static List<(int Start, int End)> LiteralSpans(string s)
    {
        var lits = new List<Lit>();
        Lex(s, 0, s.Length, lits, top: true);
        return lits.OrderBy(l => l.Start).Select(l => (l.Start, l.End)).ToList();
    }

    /// <summary>从 i 开始读一个字符串字面量；最外面那个是 spans 的最后一项。</summary>
    public static void ReadLiteral(string s, int i, List<(int Start, int End)> spans)
    {
        var lits = new List<Lit>();
        ReadString(s, i, lits);
        spans.AddRange(lits.Select(l => (l.Start, l.End)));
    }

    public static List<Hit> ScanCs(string rel, string s, Allow allow)
    {
        var lits = new List<Lit>();
        Lex(s, 0, s.Length, lits, top: true);
        var hits = new List<Hit>();
        Lit? prevWrapped = null;
        foreach (var lit in lits.OrderBy(l => l.Start))
        {
            if (!HasChinese(lit.Body)) continue;
            var lineStart = s.LastIndexOf('\n', Math.Max(0, lit.Start - 1)) + 1;
            var before = s[Math.Max(0, lit.Start - 200)..lit.Start];
            var wrapped = Regex.IsMatch(before, @"(?<![\w.])L\(\s*$")
                          || (prevWrapped is not null && Regex.IsMatch(s[prevWrapped.End..lit.Start], @"^\s*,\s*$"));
            if (wrapped) { prevWrapped = lit; continue; }
            prevWrapped = null;
            if (allow.Before.Any(r => r.IsMatch(before))) continue;
            var line = s.Take(lit.Start).Count(c => c == '\n') + 1;
            hits.Add(new Hit(rel, line, lit.Body.Length > 60 ? lit.Body[..60] : lit.Body));
        }
        return hits;
    }

    /// <summary>扫 [from, to)，把字符串记下来；带变量的字符串里的洞（{…}）递归扫。</summary>
    private static int Lex(string s, int i, int to, List<Lit> lits, bool top, bool stopAtBrace = false)
    {
        var depth = 0;
        while (i < to)
        {
            var c = s[i];
            if (c == '/' && i + 1 < to && s[i + 1] == '/') { i = s.IndexOf('\n', i) is var n and >= 0 ? n : to; continue; }
            if (c == '/' && i + 1 < to && s[i + 1] == '*') { i = s.IndexOf("*/", i + 2, StringComparison.Ordinal) is var n and >= 0 ? n + 2 : to; continue; }
            if (c == '\'') { i = SkipChar(s, i); continue; }
            if (stopAtBrace)
            {
                if (c == '{') depth++;
                else if (c == '}') { if (depth == 0) return i; depth--; }
            }
            if (c == '"' || ((c == '$' || c == '@') && i + 1 < to && (s[i + 1] == '"' || s[i + 1] == '$' || s[i + 1] == '@')))
            {
                i = ReadString(s, i, lits);
                continue;
            }
            i++;
        }
        return i;
    }

    private static int SkipChar(string s, int i)
    {
        // 'x'、'\n'、'\''；泛型 / 其它用途的单引号在 C# 里没有
        var j = i + 1;
        if (j < s.Length && s[j] == '\\') j += 2; else j++;
        while (j < s.Length && s[j] != '\'' && s[j] != '\n') j++;
        return j + 1;
    }

    private static int ReadString(string s, int start, List<Lit> lits)
    {
        var i = start;
        var dollars = 0; var verbatim = false;
        while (s[i] is '$' or '@') { if (s[i] == '$') dollars++; else verbatim = true; i++; }
        // 原始字符串 """…"""
        var quotes = 0;
        while (i + quotes < s.Length && s[i + quotes] == '"') quotes++;
        if (quotes >= 3)
        {
            var close = new string('"', quotes);
            var end = s.IndexOf(close, i + quotes, StringComparison.Ordinal);
            if (end < 0) end = s.Length - quotes;
            var body = s[(i + quotes)..end];
            if (dollars > 0) LexHoles(s, i + quotes, end, dollars, lits);
            lits.Add(new Lit(start, end + quotes, body));
            return end + quotes;
        }
        i++; // 开头的 "
        var sb = new System.Text.StringBuilder();
        while (i < s.Length)
        {
            var c = s[i];
            if (verbatim && c == '"' && i + 1 < s.Length && s[i + 1] == '"') { sb.Append('"'); i += 2; continue; }
            if (!verbatim && c == '\\') { sb.Append(c).Append(s[i + 1]); i += 2; continue; }
            if (c == '"') { i++; break; }
            if (!verbatim && c == '\n') break;
            if (dollars > 0 && c == '{')
            {
                if (i + 1 < s.Length && s[i + 1] == '{') { sb.Append("{{"); i += 2; continue; }
                // 洞：里面是代码，可能还有字符串
                var holeEnd = Lex(s, i + 1, s.Length, lits, top: false, stopAtBrace: true);
                sb.Append("{…}");
                i = holeEnd + 1;
                continue;
            }
            sb.Append(c); i++;
        }
        lits.Add(new Lit(start, i, sb.ToString()));
        return i;
    }

    private static void LexHoles(string s, int from, int to, int dollars, List<Lit> lits)
    {
        var open = new string('{', dollars);
        var i = from;
        while ((i = s.IndexOf(open, i, StringComparison.Ordinal)) >= 0 && i < to)
        {
            var end = Lex(s, i + dollars, to, lits, top: false, stopAtBrace: true);
            i = end + 1;
        }
    }

    // ---------------- XAML ----------------

    private static readonly Regex XamlComment = new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex XamlAttr = new(@"([\w:.]+)\s*=\s*""([^""]*)""", RegexOptions.Compiled);
    private static readonly Regex XamlText = new(@">([^<>]*)<", RegexOptions.Compiled);

    public static List<Hit> ScanXaml(string rel, string s)
    {
        // 注释换成同样多的空行，行号不变
        s = XamlComment.Replace(s, m => new string(m.Value.Where(c => c == '\n').ToArray()));
        var hits = new List<Hit>();
        foreach (Match m in XamlAttr.Matches(s))
        {
            var v = m.Groups[2].Value;
            if (!HasChinese(v) || v.TrimStart().StartsWith("{l:T", StringComparison.Ordinal)) continue;
            if (m.Groups[1].Value.StartsWith("x:")) continue;
            hits.Add(new Hit(rel, LineOf(s, m.Index), v.Length > 60 ? v[..60] : v));
        }
        foreach (Match m in XamlText.Matches(s))
        {
            var v = m.Groups[1].Value.Trim();
            if (HasChinese(v) && !v.StartsWith('{')) hits.Add(new Hit(rel, LineOf(s, m.Index), v.Length > 60 ? v[..60] : v));
        }
        return hits;
    }

    private static int LineOf(string s, int index) => s.Take(index).Count(c => c == '\n') + 1;
}
