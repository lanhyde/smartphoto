using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace SmartPhoto.Core.Localization;

/// <summary>
/// 界面文字翻译（docs/design/i18n-setup-wizard.md 第 3 节）。中文原文就是钥匙：<c>L("还没有照片")</c>、
/// <c>L($"共 {n:N0} 张")</c>（用「共 {0:N0} 张」查表）。找不到翻译时显示中文原文。
/// 每种语言一个表 <c>Assets/i18n/{语言}.json</c>：<c>{ "共 {0:N0} 张": "{0:N0} photos" }</c>，
/// 单复数写成 <c>{ "one": "{0} photo", "other": "{0} photos" }</c>，按第一个整数变量挑。
/// 同一个中文两个意思时用 <c>L("打开", "开关")</c>，表里的钥匙是「开关|打开」。
/// </summary>
public static class Loc
{
    /// <summary>源语言：简体中文，不需要表。</summary>
    public const string Source = "zh-Hans";

    /// <summary>调试用的假语言：每个汉字换成三个带重音的字母，看出漏的和挤的（第 3.6 节）。</summary>
    public const string PseudoLanguage = "qps";

    /// <summary>支持的界面语言（第 10 节第 2 条）：标签 + 用它自己的文字写的名字。</summary>
    public static readonly IReadOnlyList<(string Tag, string NativeName)> Supported =
    [
        ("zh-Hans", "简体中文"),
        ("zh-Hant", "繁體中文"),
        ("ja", "日本語"),
        ("en", "English"),
        ("ko", "한국어"),
        ("fr", "Français"),
        ("es", "Español"),
        ("it", "Italiano"),
        ("de", "Deutsch"),
        ("ru", "Русский"),
        ("vi", "Tiếng Việt"),
    ];

    private sealed record State(string Language, CultureInfo Culture, Dictionary<string, Entry> Table)
    {
        public readonly ConcurrentDictionary<string, byte> Missing = new(StringComparer.Ordinal);
    }

    private static State s_global = new(Source, CultureFor(Source), new(StringComparer.Ordinal));
    private static readonly AsyncLocal<State?> s_scoped = new();
    private static State Current => s_scoped.Value ?? s_global;

    /// <summary>当前界面语言（<see cref="Supported"/> 里的标签，或 <see cref="PseudoLanguage"/>）。</summary>
    public static string Language => Current.Language;

    /// <summary>当前语言的数字、日期格式。</summary>
    public static CultureInfo Culture => Current.Culture;

    /// <summary>翻译表里有几句。</summary>
    public static int Count => Current.Table.Count;

    /// <summary>
    /// 用某种语言：读 <paramref name="tableDirectory"/>/{语言}.json。表不在或读不了时照样切换（全部显示中文原文），
    /// 返回出错说明（没有错 = null）。
    /// </summary>
    public static string? Use(string language, string? tableDirectory)
    {
        var table = Load(language, tableDirectory, out var problem);
        s_global = new State(language, CultureFor(language), table);
        return problem;
    }

    /// <summary>只读表、不切换：有几句、出了什么错（测试和「诊断」用）。</summary>
    public static (int Entries, string? Problem) Probe(string language, string? tableDirectory)
    {
        var table = Load(language, tableDirectory, out var problem);
        return (table.Count, problem);
    }

    private static Dictionary<string, Entry> Load(string language, string? tableDirectory, out string? problem)
    {
        problem = null;
        if (language is Source or PseudoLanguage || tableDirectory is null) return new(StringComparer.Ordinal);
        var path = Path.Combine(tableDirectory, language + ".json");
        if (!File.Exists(path)) { problem = $"no table {path}"; return new(StringComparer.Ordinal); }
        try { return ParseTable(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            problem = $"bad table {path}: {ex.Message}";
            return new(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// 只在当前这段异步流程里换语言和表（测试用，测试是并行跑的，不能改全局的）。Dispose 后恢复。
    /// </summary>
    public static IDisposable Scope(string language, string? json = null)
    {
        var previous = s_scoped.Value;
        s_scoped.Value = new State(language, CultureFor(language), json is null ? new(StringComparer.Ordinal) : ParseTable(json));
        return new Restore(previous);
    }

    private sealed class Restore(State? previous) : IDisposable
    {
        public void Dispose() => s_scoped.Value = previous;
    }

    /// <summary>不带变量的界面文字。</summary>
    public static string L(string zh) => Translate(zh, zh, null);

    /// <summary>同一个中文有两个意思时，加一个说明区分：<c>L("打开", "开关")</c>。</summary>
    public static string L(string zh, string context) => Translate(context + "|" + zh, zh, null);

    /// <summary>带变量的：<c>L($"共 {n} 张")</c>。</summary>
    public static string L(LocString s) => s.Finish(null);

    /// <summary>带变量、要区分意思的。</summary>
    public static string L(LocString s, string context) => s.Finish(context);

    /// <summary>这次运行中查不到翻译的句子（「诊断」里列出来）。</summary>
    public static IReadOnlyCollection<string> Missing => Current.Missing.Keys.ToList();

    internal static string Translate(string key, string zh, long? count)
    {
        var st = Current;
        if (st.Language == Source) return zh;
        if (st.Language == PseudoLanguage) return Pseudo(zh);
        if (st.Table.TryGetValue(key, out var e)) return e.Pick(st.Language, count);
        st.Missing.TryAdd(key, 0);
        return zh;
    }

    /// <summary>界面语言对应的区域格式（日期、数字）。</summary>
    public static CultureInfo CultureFor(string language) => language switch
    {
        Source or PseudoLanguage => CultureInfo.GetCultureInfo("zh-CN"),
        "zh-Hant" => CultureInfo.GetCultureInfo("zh-TW"),
        _ => TryCulture(language) ?? CultureInfo.InvariantCulture,
    };

    private static CultureInfo? TryCulture(string name)
    {
        try { return CultureInfo.GetCultureInfo(name); }
        catch (CultureNotFoundException) { return null; }
    }

    /// <summary>
    /// 定下界面语言（第 5 节）：设过的用设过的；没设过时，已经在用的人（有图库数据）= 简体中文，
    /// 新用户按系统语言的顺序挑第一个支持的，都不支持 = 英语。
    /// </summary>
    public static string Resolve(string? stored, bool existingUser, IEnumerable<string> systemLanguages)
    {
        if (stored is { Length: > 0 } && (stored == PseudoLanguage || Supported.Any(s => s.Tag == stored))) return stored;
        if (existingUser) return Source;
        foreach (var lang in systemLanguages)
            if (Match(lang) is { } tag) return tag;
        return "en";
    }

    /// <summary>系统语言标签（zh-Hans-CN、zh-TW、ja-JP、pt-BR…）对应哪种界面语言；不支持 = null。</summary>
    public static string? Match(string systemTag)
    {
        var t = systemTag.Trim();
        if (t.Length == 0) return null;
        var lower = t.ToLowerInvariant();
        if (lower.StartsWith("zh"))
            return lower.Contains("hant") || lower.EndsWith("-tw") || lower.EndsWith("-hk") || lower.EndsWith("-mo") ? "zh-Hant" : Source;
        var primary = lower.Split('-')[0];
        return Supported.FirstOrDefault(s => s.Tag == primary).Tag;
    }

    /// <summary>假语言：每个汉字换成三个带重音的字母（德语、俄语大约这么长），前后加 ⟦ ⟧。占位符 {0} 不动。</summary>
    public static string Pseudo(string zh)
    {
        const string pool = "ÀéîöüÑçÅøÉ";
        var sb = new StringBuilder(zh.Length * 3 + 2).Append('⟦');
        var any = false;
        foreach (var ch in zh)
        {
            if (IsCjk(ch))
            {
                any = true;
                sb.Append(pool[ch % 10]).Append(pool[ch / 10 % 10]).Append(pool[ch / 100 % 10]);
            }
            else sb.Append(ch);
        }
        return any ? sb.Append('⟧').ToString() : zh;
    }

    /// <summary>汉字、假名、谚文（检查「没包装的中文」用的也是这个）。</summary>
    public static bool IsCjk(char c) => c is >= '぀' and <= 'ヿ' or >= '㐀' and <= '鿿' or >= '가' and <= '힯';

    // ---- 单复数（CLDR 整数规则，只写用得到的语言） ----

    /// <summary>这个数在这种语言里用哪种形式：one / few / many / other。</summary>
    public static string PluralCategory(string language, long n)
    {
        var a = Math.Abs(n);
        switch (language)
        {
            case "en" or "de" or "it" or "es":
                return a == 1 ? "one" : "other";
            case "fr":
                return a is 0 or 1 ? "one" : "other";
            case "ru":
                var m10 = a % 10; var m100 = a % 100;
                if (m10 == 1 && m100 != 11) return "one";
                if (m10 is >= 2 and <= 4 && m100 is < 12 or > 14) return "few";
                return "many";
            default: // 中、日、韩、越：不分
                return "other";
        }
    }

    // ---- 表 ----

    internal static Dictionary<string, Entry> ParseTable(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("table must be an object");
        var table = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.String)
            {
                var v = p.Value.GetString()!;
                if (v.Length > 0) table[p.Name] = new Entry(v, null);
            }
            else if (p.Value.ValueKind == JsonValueKind.Object)
            {
                var forms = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var f in p.Value.EnumerateObject())
                    if (f.Value.ValueKind == JsonValueKind.String && f.Value.GetString() is { Length: > 0 } fv) forms[f.Name] = fv;
                if (forms.TryGetValue("other", out var other)) table[p.Name] = new Entry(other, forms);
            }
        }
        return table;
    }

    internal sealed record Entry(string Other, Dictionary<string, string>? Forms)
    {
        public string Pick(string language, long? count) =>
            Forms is not null && count is { } n && Forms.TryGetValue(PluralCategory(language, n), out var f) ? f : Other;

        public IEnumerable<string> All => Forms is null ? [Other] : Forms.Values;
    }

    /// <summary>某个表里每句的所有译文（检查占位符用）。</summary>
    public static IReadOnlyList<(string Key, IReadOnlyList<string> Values)> ReadTable(string json) =>
        ParseTable(json).Select(kv => (kv.Key, (IReadOnlyList<string>)kv.Value.All.ToList())).ToList();
}

/// <summary><c>L($"共 {n} 张")</c> 的拼接器：把字符串变成「共 {0} 张」+ 变量，查完表再按当前语言的格式填进去。</summary>
[InterpolatedStringHandler]
public ref struct LocString
{
    private readonly StringBuilder _format;
    private readonly object?[] _args;
    private int _n;
    private long? _count;

    public LocString(int literalLength, int formattedCount)
    {
        _format = new StringBuilder(literalLength + formattedCount * 4);
        _args = new object?[formattedCount];
    }

    public void AppendLiteral(string s) => _format.Append(s.Replace("{", "{{").Replace("}", "}}"));
    public void AppendFormatted<T>(T value) => Add(value, null, null);
    public void AppendFormatted<T>(T value, string? format) => Add(value, null, format);
    public void AppendFormatted<T>(T value, int alignment) => Add(value, alignment, null);
    public void AppendFormatted<T>(T value, int alignment, string? format) => Add(value, alignment, format);

    private void Add(object? value, int? alignment, string? format)
    {
        _format.Append('{').Append(_n);
        if (alignment is { } a) _format.Append(',').Append(a);
        if (format is not null) _format.Append(':').Append(format);
        _format.Append('}');
        _args[_n++] = value;
        // 单复数按第一个整数变量
        _count ??= value switch
        {
            int i => i, long l => l, short s => s, byte b => b, uint u => u, ulong ul => (long)Math.Min(ul, long.MaxValue), ushort us => us,
            _ => null,
        };
    }

    internal readonly string Finish(string? context)
    {
        var zh = _format.ToString();
        var fmt = Loc.Translate(context is null ? zh : context + "|" + zh, zh, _count);
        try { return string.Format(Loc.Culture, fmt, _args); }
        catch (FormatException)
        {
            // 译文的占位符写错了：退回中文原文，不崩溃
            return string.Format(Loc.Culture, zh, _args);
        }
    }
}
