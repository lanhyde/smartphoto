using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SmartPhoto.Core.Storage;

/// <summary>
/// 不打包运行时 settings.json 的格式（docs/design/release.md 第 13.1 节）。
/// 设置的值只有 string、int、long、bool 四种（和 LocalSettings 一样按类型取），每项写成 ["类型", 值]：
/// {"SetupDone": ["b", true], "SlideshowSeconds": ["i", 5]}。认不出的项跳过。
/// 不用反射序列化：Release 版裁剪过（PublishTrimmed）。
/// </summary>
public static class SettingsJson
{
    public static Dictionary<string, object> Parse(byte[] json)
    {
        var values = new Dictionary<string, object>();
        using var doc = JsonDocument.Parse(json);
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Array || p.Value.GetArrayLength() != 2) continue;
            var v = p.Value[1];
            object? value = p.Value[0].GetString() switch
            {
                "s" when v.ValueKind == JsonValueKind.String => v.GetString(),
                "i" when v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) => i,
                "l" when v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) => l,
                "b" when v.ValueKind is JsonValueKind.True or JsonValueKind.False => v.GetBoolean(),
                _ => null,
            };
            if (value is not null) values[p.Name] = value;
        }
        return values;
    }

    public static byte[] Serialize(Dictionary<string, object> values)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            foreach (var (key, value) in values)
            {
                w.WriteStartArray(key);
                switch (value)
                {
                    case string s: w.WriteStringValue("s"); w.WriteStringValue(s); break;
                    case int i: w.WriteStringValue("i"); w.WriteNumberValue(i); break;
                    case long l: w.WriteStringValue("l"); w.WriteNumberValue(l); break;
                    case bool b: w.WriteStringValue("b"); w.WriteBooleanValue(b); break;
                    default: throw new NotSupportedException($"setting {key}: unsupported type {value.GetType().Name}");
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

}
