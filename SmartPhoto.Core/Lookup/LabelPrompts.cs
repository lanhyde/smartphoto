namespace SmartPhoto.Core.Lookup;

/// <summary>
/// 做名字表时给文字模型的句子（docs/design/visual-lookup.md 第 13 节第 0 步）：每个名字中、日、英各一句，
/// 动植物多一句学名，特征取平均。大类也一样，每类三种语言各一句。只有做表的工具用（应用里不跑文字模型）。
/// </summary>
public static class LabelPrompts
{
    /// <summary>大类：键、类别（null = 别的）、中文、日文、英文。改了要重做名字表（<see cref="LabelTable.Version"/> 加一）。</summary>
    public static readonly IReadOnlyList<(string Key, LookupCategory? Category, string Zh, string Ja, string En)> Categories =
    [
        ("dog", LookupCategory.Dog, "狗", "犬", "dog"),
        ("cat", LookupCategory.Cat, "猫", "猫", "cat"),
        ("bird", LookupCategory.Bird, "鸟", "鳥", "bird"),
        ("animal", LookupCategory.Animal, "动物园里的动物", "動物園の動物", "an animal at the zoo"),
        ("fish", LookupCategory.Animal, "鱼", "魚", "fish"),
        ("flower", LookupCategory.Plant, "花", "花", "flower"),
        ("plant", LookupCategory.Plant, "植物", "植物", "plant"),
        ("landmark", LookupCategory.Landmark, "有名的建筑", "有名な建物", "famous landmark building"),
        ("food", LookupCategory.Food, "一道菜", "料理", "a dish of food"),
        ("person", null, "人", "人物", "a person"),
        ("people", null, "一群人", "人々", "a group of people"),
        ("selfie", null, "自拍", "自撮り", "a selfie"),
        ("landscape", null, "风景", "風景", "landscape scenery"),
        ("street", null, "街道", "街並み", "a city street"),
        ("room", null, "房间", "部屋", "a room interior"),
        ("document", null, "文件", "書類", "a document with text"),
        ("screenshot", null, "屏幕截图", "スクリーンショット", "a screenshot"),
        ("car", null, "汽车", "車", "a car"),
        ("sky", null, "天空", "空", "the sky"),
        ("child", null, "小孩", "子供", "a child"),
        ("toy", null, "玩具", "おもちゃ", "a toy"),
        ("illustration", null, "插画", "イラスト", "an illustration"),
        ("magazine", null, "杂志页面", "雑誌のページ", "a magazine page"),
        ("poster", null, "海报", "ポスター", "a poster with text"),
        ("drawing", null, "手绘", "手描きの絵", "a painting or drawing"),
        ("product", null, "商品包装", "商品パッケージ", "a product package"),
        ("statue", null, "雕像", "像", "a statue"),
    ];

    /// <summary>一个大类的三句。</summary>
    public static IEnumerable<string> ForCategory(string zh, string ja, string en)
    {
        yield return $"一张{zh}的照片";
        yield return $"{ja}の写真";
        yield return $"a photo of {en}";
    }

    private static (string Zh, string Ja, string En) Suffix(LookupCategory c) => c switch
    {
        LookupCategory.Dog => ("，一种狗", "、犬の品種", ", a type of dog"),
        LookupCategory.Cat => ("，一种猫", "、猫の品種", ", a type of cat"),
        LookupCategory.Bird => ("，一种鸟", "、鳥の一種", ", a type of bird"),
        LookupCategory.Animal => ("，一种动物", "、動物の一種", ", a type of animal"),
        LookupCategory.Plant => ("，一种植物", "、植物の一種", ", a type of plant"),
        LookupCategory.Landmark => ("", "", ", a landmark"),
        LookupCategory.Food => ("，一种食物", "、料理", ", a type of food"),
        _ => ("", "", ""),
    };

    /// <summary>一个名字的几句：有中文、日文的各一句，英文一句，学名和英文名不一样时多一句。</summary>
    public static IEnumerable<string> ForLabel(LookupCategory category, LocalizedText name, string? scientific)
    {
        var (sz, sj, se) = Suffix(category);
        if (name.Zh is not null) yield return $"一张{name.Zh}的照片{sz}";
        if (name.Ja is not null) yield return $"{name.Ja}の写真{sj}";
        if (name.En is not null) yield return $"a photo of {name.En}{se}";
        if (scientific is not null && !string.Equals(scientific, name.En, StringComparison.OrdinalIgnoreCase))
            yield return $"a photo of {scientific}{se}";
    }
}
