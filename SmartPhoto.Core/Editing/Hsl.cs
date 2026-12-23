using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Editing;

/// <summary>分色调节的 8 段颜色（docs/design/hsl.md 第 3.2 节），顺序就是编辑器里色点的顺序。</summary>
public enum HslColor { Red, Orange, Yellow, Green, Aqua, Blue, Purple, Magenta }

/// <summary>一段颜色的调整：色相、饱和度、明度，都是 -1..1（编辑器里 -100..100）。</summary>
public sealed record HslBand
{
    /// <summary>色相：±1 = 往相邻颜色转 ±30°（负数往红那边，正数往品红那边）。</summary>
    public double H { get; init; }
    /// <summary>饱和度：-1 = 这段变灰，+1 = 约 × 2。</summary>
    public double S { get; init; }
    /// <summary>明度：-1 = 亮度（Lab 的 L）−30%；+1 = 中间调 +15，越亮加得越少（不会顶到白）。</summary>
    public double L { get; init; }

    [JsonIgnore]
    public bool IsIdentity => H == 0 && S == 0 && L == 0;

    public HslBand Normalized() => new() { H = N(H), S = N(S), L = N(L) };

    private static double N(double v) => Math.Round(Math.Clamp(v, -1, 1), 4);
}

/// <summary>
/// 分色调节（docs/design/hsl.md）：8 段，只存调过的段（JSON 里没调的段不写），全没调时整个是 null（见 <see cref="Adjustments.Hsl"/>）。
/// </summary>
public sealed record HslSettings
{
    public HslBand? Red { get; init; }
    public HslBand? Orange { get; init; }
    public HslBand? Yellow { get; init; }
    public HslBand? Green { get; init; }
    public HslBand? Aqua { get; init; }
    public HslBand? Blue { get; init; }
    public HslBand? Purple { get; init; }
    public HslBand? Magenta { get; init; }

    public static HslSettings None { get; } = new();

    public const int Count = 8;

    [JsonIgnore]
    public bool IsIdentity
    {
        get
        {
            for (int i = 0; i < Count; i++)
                if (Get((HslColor)i) is { IsIdentity: false }) return false;
            return true;
        }
    }

    /// <summary>这一段的调整（没调过 = 全 0）。</summary>
    public HslBand Get(HslColor c) => (c switch
    {
        HslColor.Red => Red,
        HslColor.Orange => Orange,
        HslColor.Yellow => Yellow,
        HslColor.Green => Green,
        HslColor.Aqua => Aqua,
        HslColor.Blue => Blue,
        HslColor.Purple => Purple,
        _ => Magenta,
    }) ?? Zero;

    public HslSettings With(HslColor c, HslBand band)
    {
        var b = band.IsIdentity ? null : band;
        return c switch
        {
            HslColor.Red => this with { Red = b },
            HslColor.Orange => this with { Orange = b },
            HslColor.Yellow => this with { Yellow = b },
            HslColor.Green => this with { Green = b },
            HslColor.Aqua => this with { Aqua = b },
            HslColor.Blue => this with { Blue = b },
            HslColor.Purple => this with { Purple = b },
            _ => this with { Magenta = b },
        };
    }

    /// <summary>数值取整、没调的段去掉；全没调时 null（配方里不写）。</summary>
    public static HslSettings? Normalize(HslSettings? s)
    {
        if (s is null) return null;
        var r = None;
        for (int i = 0; i < Count; i++)
            r = r.With((HslColor)i, s.Get((HslColor)i).Normalized());
        return r.IsIdentity ? null : r;
    }

    private static readonly HslBand Zero = new();
}
