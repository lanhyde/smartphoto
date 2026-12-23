using System.Collections.Generic;
using System.Text;
using SmartPhoto.Core.Storage;
using Xunit;

namespace SmartPhoto.Tests;

/// <summary>不打包运行时的 settings.json（docs/design/release.md 第 13.1 节）。</summary>
public class SettingsJsonTests
{
    [Fact]
    public void RoundTripsAllFourTypes()
    {
        var values = new Dictionary<string, object>
        {
            ["UiLanguage"] = "ja",
            ["SlideshowSeconds"] = 5,
            ["ThumbCleanupAt"] = 639_000_000_000_000_000L,
            ["SetupDone"] = true,
            ["Empty"] = "",
            ["Multi"] = "a\nb\t\"c\"",
        };
        var back = SettingsJson.Parse(SettingsJson.Serialize(values));
        Assert.Equal(values.Count, back.Count);
        foreach (var (k, v) in values)
        {
            Assert.Equal(v, back[k]);
            Assert.Equal(v.GetType(), back[k].GetType());
        }
    }

    [Fact]
    public void SmallLongStaysLong()
    {
        var back = SettingsJson.Parse(SettingsJson.Serialize(new() { ["Bytes"] = 12L }));
        Assert.IsType<long>(back["Bytes"]);
    }

    [Fact]
    public void SkipsUnknownOrMalformedEntries()
    {
        var json = """{"a": ["i", 1], "b": ["x", 2], "c": 3, "d": ["i", "nope"], "e": ["b", true, 1], "f": ["s", "ok"]}""";
        var back = SettingsJson.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(2, back.Count);
        Assert.Equal(1, back["a"]);
        Assert.Equal("ok", back["f"]);
    }

    [Fact]
    public void RejectsUnsupportedType()
    {
        Assert.Throws<System.NotSupportedException>(() => SettingsJson.Serialize(new() { ["d"] = 1.5 }));
    }
}
