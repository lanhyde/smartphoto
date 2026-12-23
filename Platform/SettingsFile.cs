using System;
using System.Collections.Generic;
using System.IO;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Platform;

/// <summary>
/// 不打包运行时的设置（MSI 版，docs/design/release.md 第 13.1 节）：数据文件夹里的 settings.json。
/// 文件格式见 <see cref="SettingsJson"/>。
/// 每次改都整个写一遍（先写临时文件再替换）；读坏了就当没有设置，旧文件留成 settings.json.bad。
/// </summary>
internal static class SettingsFile
{
    private static readonly object s_lock = new();
    private static Dictionary<string, object>? s_values;

    private static string FilePath => Path.Combine(App.GetDataDirectory(), "settings.json");

    public static object? Get(string key)
    {
        lock (s_lock) return Load().TryGetValue(key, out var v) ? v : null;
    }

    public static void Set(string key, object value)
    {
        lock (s_lock)
        {
            var values = Load();
            if (values.TryGetValue(key, out var old) && old.Equals(value)) return;
            values[key] = value;
            try { Save(values); }
            catch (Exception ex) { App.LogCrash("保存设置", ex); }
        }
    }

    private static Dictionary<string, object> Load()
    {
        if (s_values is { } cached) return cached;
        var values = new Dictionary<string, object>();
        var path = FilePath;
        try
        {
            if (File.Exists(path)) values = SettingsJson.Parse(File.ReadAllBytes(path));
        }
        catch (Exception ex)
        {
            App.LogCrash("读取设置", ex);
            try { File.Copy(path, path + ".bad", overwrite: true); } catch (Exception) { }
            values = new Dictionary<string, object>();
        }
        return s_values = values;
    }

    private static void Save(Dictionary<string, object> values)
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, SettingsJson.Serialize(values));
        File.Move(tmp, path, overwrite: true);
    }
}
