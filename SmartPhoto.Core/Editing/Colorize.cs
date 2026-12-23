namespace SmartPhoto.Core.Editing;

/// <summary>上色出来的样子（docs/design/colorize.md 第 3 节）：同一次模型结果，颜色浓淡、冷暖不同。</summary>
public enum ColorizeLook
{
    /// <summary>自然：模型原样。</summary>
    Natural = 0,
    /// <summary>怀旧：颜色淡一些、中间调略暖。</summary>
    Vintage = 1,
    /// <summary>鲜艳：颜色浓一些。</summary>
    Vivid = 2,
}

/// <summary>样子在配方 JSON 里的名字（只能追加不能改名）。</summary>
public static class ColorizeLooks
{
    public static string Name(ColorizeLook look) => look switch
    {
        ColorizeLook.Vintage => "vintage",
        ColorizeLook.Vivid => "vivid",
        _ => "natural",
    };

    /// <summary>读名字；不认识的当自然。</summary>
    public static ColorizeLook Parse(string? name) => name switch
    {
        "vintage" => ColorizeLook.Vintage,
        "vivid" => ColorizeLook.Vivid,
        _ => ColorizeLook.Natural,
    };
}

/// <summary>
/// 老照片自动上色（docs/design/colorize.md 第 5.1 节）：<c>"colorize": { "model": "ddcolor-l", "v": 1, "look": "natural", "strength": 1 }</c>。
/// 模型只出颜色，明暗用原图的；样子和强度不重跑模型。<see cref="Model"/> 为 null = 没上色。
/// </summary>
public sealed record ColorizeSettings
{
    public static ColorizeSettings None { get; } = new();

    /// <summary>当时用的模型（<see cref="ColorizeModelIds"/>），null = 没上色。</summary>
    public string? Model { get; init; }

    /// <summary>那个模型那条路的版本（模型包或合成的算法变了就加一，缓存跟着换）。</summary>
    public int V { get; init; } = 1;

    /// <summary>样子的名字（<see cref="ColorizeLooks"/>）。</summary>
    public string Look { get; init; } = "natural";

    /// <summary>强度 0..1：0 = 原图的颜色，1 = 上色的颜色（在 Lab 的颜色上按比例混合，明暗不变）。</summary>
    public double Strength { get; init; } = 1;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsIdentity => Model is null;

    [System.Text.Json.Serialization.JsonIgnore]
    public ColorizeLook LookKind => ColorizeLooks.Parse(Look);

    public ColorizeSettings Normalized() =>
        string.IsNullOrWhiteSpace(Model)
            ? None
            : new ColorizeSettings
            {
                Model = Model.Trim(),
                V = Math.Max(1, V),
                Look = ColorizeLooks.Name(ColorizeLooks.Parse(Look)),
                Strength = Math.Round(Math.Clamp(double.IsFinite(Strength) ? Strength : 1, 0, 1), 4),
            };
}

/// <summary>上色模型在配方里的名字。</summary>
public static class ColorizeModelIds
{
    /// <summary>DDColor-L（ddcolor_modelscope），docs/design/colorize.md 第 11 节第 0 步。</summary>
    public const string DDColorL = "ddcolor-l";
    /// <summary>现在这个程序的 DDColor-L 那条路的版本。</summary>
    public const int DDColorLVersion = 1;

    /// <summary>新上色时写进配方的。</summary>
    public static ColorizeSettings Default { get; } = new() { Model = DDColorL, V = DDColorLVersion };
}
