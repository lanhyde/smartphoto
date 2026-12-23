using System.Text.Encodings.Web;
using System.Text.Json;
using SmartPhoto.Core.Localization;
using SmartPhoto.Tests.Support;
using static SmartPhoto.Core.Localization.Loc;

namespace SmartPhoto.Tests;

/// <summary>源代码里的钥匙（docs/design/i18n-setup-wizard.md 第 6 节「导出脚本」、第 8 节）。</summary>
public class LocalizationKeysTests
{
    [Theory]
    [InlineData("\"还没有照片\"", "还没有照片", false)]
    [InlineData("\"第一行\\n第二行 \\\"引号\\\"\"", "第一行\n第二行 \"引号\"", false)]
    [InlineData("@\"C:\\照片 \"\"x\"\"\"", "C:\\照片 \"x\"", false)]
    [InlineData("$\"共 {n:N0} 张\"", "共 {0:N0} 张", true)]
    [InlineData("$\"{a,5}：{b} 个 {{括号}}\"", "{0,5}：{1} 个 {{括号}}", true)]
    [InlineData("$\"{(x ? \"是\" : \"否\")} · {Fmt(a, b):F1}\"", "{0} · {1:F1}", true)]
    [InlineData("$\"\"\"{n} 张 {x}\"\"\"", "{0} 张 {1}", true)]
    [InlineData("$\"{a}{(h.Length > 0 ? $\" ({h})\" : \"\")} · {b}\"", "{0}{1} · {2}", true)]
    [InlineData("$$\"\"\"{{n}} 张 {x}\"\"\"", "{0} 张 {{x}}", true)]
    public void KeyOf_MatchesRuntime(string literal, string expected, bool isFormat)
    {
        Assert.Equal(expected, SourceKeys.KeyOf(literal, out var f));
        Assert.Equal(isFormat, f);
    }

    [Fact]
    public void KeyOf_IsWhatTheRuntimeLooksUp()
    {
        // 导出的钥匙放进表里，运行时真的能查到
        int n = 3; string x = "A"; bool yes = true; double d = 1.2;
        var json = Json(w =>
        {
            w.WriteString(SourceKeys.KeyOf("$\"共 {n:N0} 张\"", out _)!, "{0:N0} photos");
            w.WriteString(SourceKeys.KeyOf("$\"{x}：{(yes ? \"是\" : \"否\")} {{括号}} {d:F1}\"", out _)!, "{0}: {1} {{b}} {2:F1}");
        });
        using var scope = Scope("en", json);
        Assert.Equal("3 photos", L($"共 {n:N0} 张"));
        Assert.Equal("A: 是 {b} 1.2", L($"{x}：{(yes ? "是" : "否")} {{括号}} {d:F1}"));
        Assert.Empty(Missing);
    }

    /// <summary>已经翻完的语言：每句都要有（第 4 步：英、日、繁中）。别的语言的表可以不全，没翻的显示中文。</summary>
    private static readonly string[] Complete = ["en", "ja", "zh-Hant", "ko", "fr", "es", "it", "de", "ru", "vi"];

    /// <summary>表里没有多余的句子（源代码里已经改掉、删掉的）；翻完的语言一句不缺。</summary>
    [Fact]
    public void Tables_MatchSourceKeys()
    {
        var keys = SourceKeys.Collect(SourceStrings.RepoRoot).Keys;
        var dir = Path.Combine(SourceStrings.RepoRoot, "Assets", "i18n");
        var problems = new List<string>();
        foreach (var file in Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.json") : [])
        {
            var lang = Path.GetFileNameWithoutExtension(file);
            var table = ReadTable(File.ReadAllText(file)).Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
            problems.AddRange(table.Where(k => !keys.ContainsKey(k)).Order(StringComparer.Ordinal).Select(k => $"{lang} 多余：{k}"));
            if (Complete.Contains(lang))
                problems.AddRange(keys.Keys.Where(k => !table.Contains(k)).Order(StringComparer.Ordinal)
                    .Select(k => $"{lang} 缺：{k}  ({keys[k].Uses[0].File}:{keys[k].Uses[0].Line})"));
        }
        Assert.True(problems.Count == 0, $"{problems.Count} 处：\n" + string.Join("\n", problems.Take(200)));
    }

    private static string Json(Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) { w.WriteStartObject(); body(w); w.WriteEndObject(); }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public void Source_KeysAreReadable()
    {
        var r = SourceKeys.Collect(SourceStrings.RepoRoot);
        Assert.True(r.Keys.Count > 2000, $"只找到 {r.Keys.Count} 句");
        Assert.True(r.Unsupported.Count == 0,
            "认不出的写法（拼接、变量；改成一个字符串）：\n" + string.Join("\n", r.Unsupported.Select(u => $"{u.File}:{u.Line}  {u.Snippet}")));

        // SMARTPHOTO_I18N_EXPORT=路径：把全部句子写出来给翻译用（tools/i18n/README）
        if (Environment.GetEnvironmentVariable("SMARTPHOTO_I18N_EXPORT") is { Length: > 0 } path)
        {
            using var stream = File.Create(path);
            using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            w.WriteStartArray();
            foreach (var k in r.Keys.Values.OrderBy(k => k.Uses[0].File, StringComparer.Ordinal).ThenBy(k => k.Uses[0].Line))
            {
                w.WriteStartObject();
                w.WriteString("key", k.Text);
                w.WriteBoolean("format", k.IsFormat);
                w.WriteStartArray("uses");
                foreach (var u in k.Uses.Take(3)) w.WriteStringValue($"{u.File}:{u.Line}  {u.Snippet}");
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
    }

    /// <summary>改写原文：变量放回原来的表达式、转义、XAML 的写法；改完再读出来就是新钥匙。</summary>
    [Fact]
    public void Rewrite_RoundTrips()
    {
        var root = Path.Combine(Path.GetTempPath(), "sp-rewrite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "A.cs"),
                "class A { void F(int n, string s) {\n" +
                "  var a = L($\"共 {n:N0} 张，{s}\");\n" +
                "  var b = L(\"打不开\");\n" +
                "  var c = L(@\"关掉\");\n" +
                "  var d = L(\"打开\", \"开关\");\n" +
                "  var e = L($\"{(n > 0 ? $\" ({s})\" : \"\")} 加进来\");\n" +
                "} }\n");
            File.WriteAllText(Path.Combine(root, "B.xaml"), "<Page>\n  <TextBlock Text=\"{l:T Text='关掉它'}\" />\n</Page>\n");
            var map = new Dictionary<string, string>
            {
                ["共 {0:N0} 张，{1}"] = "共 {0:N0} 张\"照片\"：{1}",
                ["打不开"] = "无法打开\n路径\\",
                ["关掉"] = "关闭\"",
                ["开关|打开"] = "开关|开启",
                ["{0} 加进来"] = "{0} 已添加",
                ["关掉它"] = "关闭 'A' & <B>",
            };
            Assert.Empty(SourceKeys.Rewrite(root, map));
            var keys = SourceKeys.Collect(root).Keys.Keys.Order(StringComparer.Ordinal).ToList();
            Assert.Equal(map.Values.Order(StringComparer.Ordinal).ToList(), keys);
            Assert.Contains("L($\"共 {n:N0} 张\\\"照片\\\"：{s}\")", File.ReadAllText(Path.Combine(root, "A.cs")));
            // 套在另一句里的：报出来，不改
            File.WriteAllText(Path.Combine(root, "C.cs"), "class C { string F(bool b) => L($\"从{(b ? L(\"这组\") : \"\")}拿掉\"); }\n");
            Assert.Single(SourceKeys.Rewrite(root, new Dictionary<string, string> { ["这组"] = "此组", ["从{0}拿掉"] = "从{0}移除" }));
            Assert.Contains("这组", File.ReadAllText(Path.Combine(root, "C.cs")));
            // 变量换了顺序，编号会变，译文就对不上了：不改
            Assert.Single(SourceKeys.Rewrite(root, new Dictionary<string, string> { ["共 {0:N0} 张\"照片\"：{1}"] = "{1}：{0:N0} 张" }));
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>SMARTPHOTO_I18N_REWRITE=映射.json（{"旧": "新"}）：把源代码里的句子改成新的说法。</summary>
    [Fact]
    public void Rewrite_FromEnvironment()
    {
        if (Environment.GetEnvironmentVariable("SMARTPHOTO_I18N_REWRITE") is not { Length: > 0 } path) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var map = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        var problems = SourceKeys.Rewrite(SourceStrings.RepoRoot, map);
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
