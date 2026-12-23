using System.Text.Json;
using SmartPhoto.Core.Lookup;
using SmartPhoto.Core.Scene;

namespace SmartPhoto.Tests;

/// <summary>
/// 做名字表（docs/design/visual-lookup.md 第 4 节，tools/lookup/README.md）：tools/lookup/items.json → Assets/lookup/labels.bin.gz。
/// 平时跳过；设了 SMARTPHOTO_LOOKUP_BUILD=1 和 SMARTPHOTO_SCENE_MODELS（模型包文件夹）才跑（CPU 上约 10 分钟）。
/// </summary>
public sealed class LookupTableBuild
{
    /// <summary>名字表的版本：items.json、句子（<see cref="LabelPrompts"/>）、模型变了都加一。</summary>
    public const int TableVersion = 1;

    [Fact]
    public void Build()
    {
        var models = Environment.GetEnvironmentVariable("SMARTPHOTO_SCENE_MODELS");
        if (Environment.GetEnvironmentVariable("SMARTPHOTO_LOOKUP_BUILD") != "1" || string.IsNullOrEmpty(models)) return;
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var items = JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(Path.Combine(root, "tools", "lookup", "items.json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        using var enc = SceneTextEncoder.Load(models, cpuThreads: 4);
        float[] Mean(IEnumerable<string> sentences)
        {
            var list = sentences.ToList();
            var vs = new float[list.Count][];
            Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i => vs[i] = enc.Encode(list[i]));
            var m = new float[vs[0].Length];
            foreach (var v in vs) for (int k = 0; k < m.Length; k++) m[k] += v[k];
            return SceneVectors.Normalize(m);
        }

        var cats = LabelPrompts.Categories.Select(c => new CategoryPrompt(c.Key, c.Category, Mean(LabelPrompts.ForCategory(c.Zh, c.Ja, c.En)))).ToList();
        var labels = new List<LabelEntry>();
        foreach (var it in items)
        {
            var cat = it.Cat switch
            {
                "dog" => LookupCategory.Dog, "cat" => LookupCategory.Cat, "bird" => LookupCategory.Bird, "animal" => LookupCategory.Animal,
                "plant" => LookupCategory.Plant, "landmark" => LookupCategory.Landmark, "food" => LookupCategory.Food,
                _ => throw new InvalidDataException("不认识的类别 " + it.Cat),
            };
            var name = new LocalizedText(it.Zh, it.Ja, it.En);
            var aliases = it.Alias?.Values.SelectMany(a => a).Distinct().ToArray() ?? [];
            labels.Add(new LabelEntry
            {
                Id = it.Id, Category = cat, Name = name, Scientific = it.Sci, Aliases = aliases,
                City = it.City is null ? LocalizedText.Empty : new LocalizedText(it.City.GetValueOrDefault("zh"), it.City.GetValueOrDefault("ja"), it.City.GetValueOrDefault("en")),
                Wikipedia = it.Wiki is null ? LocalizedText.Empty : new LocalizedText(it.Wiki.GetValueOrDefault("zh"), it.Wiki.GetValueOrDefault("ja"), it.Wiki.GetValueOrDefault("en")),
                Latitude = it.Lat, Longitude = it.Lon,
                Vector = Mean(LabelPrompts.ForLabel(cat, name, it.Sci)),
            });
        }
        var table = new LabelTable(TableVersion, enc.Version, cats, labels);
        var outPath = Path.Combine(root, "Assets", "lookup", "labels.bin.gz");
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        using (var f = File.Create(outPath)) table.Write(f);
        var back = LabelTable.Load(outPath);
        Assert.Equal(labels.Count, back.Labels.Count);
    }

    private sealed class Item
    {
        public string Id { get; set; } = "";
        public string Cat { get; set; } = "";
        public string? Zh { get; set; }
        public string? Ja { get; set; }
        public string? En { get; set; }
        public string? Sci { get; set; }
        public double? Lat { get; set; }
        public double? Lon { get; set; }
        public Dictionary<string, List<string>>? Alias { get; set; }
        public Dictionary<string, string?>? City { get; set; }
        public Dictionary<string, string>? Wiki { get; set; }
    }
}
