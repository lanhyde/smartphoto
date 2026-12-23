using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Editing;

/// <summary>
/// 去污点 / 去路人（docs/design/retouch.md 第 4 节）：一笔画笔。坐标是源图（按 EXIF 转正后、裁剪旋转之前）上的
/// 0..1 相对坐标，<see cref="Points"/> 依次是 x0, y0, x1, y1…；半径 <see cref="Radius"/> 是照片长边的比例。
/// 所以缩略图、大图、导出用同一份。
/// <see cref="Fill"/> 时这一笔不是画笔，而是一个填满的多边形（修补页「点选」，docs/design/subject-cutout.md 第 4 节）：
/// <see cref="Points"/> 是轮廓（自动闭合），半径不用（规范化成 <see cref="MinRadius"/>）。
/// </summary>
public sealed record RetouchStroke
{
    public const double MinRadius = 0.002;
    public const double MaxRadius = 0.15;
    /// <summary>一笔最多几个点（太多时均匀抽掉一些）。</summary>
    public const int MaxPoints = 2000;

    public const string HowModel = "model";
    public const string HowClassic = "classic";

    [JsonPropertyName("r")] public double Radius { get; init; } = 0.03;
    [JsonPropertyName("pts")] public double[] Points { get; init; } = [];
    /// <summary>这一笔涂的时候用的补法（<see cref="HowModel"/> / <see cref="HowClassic"/>）：换电脑没有模型时知道该怎么办。</summary>
    [JsonPropertyName("how")] public string How { get; init; } = HowClassic;
    /// <summary>填满的多边形（点选）。false 时不写进 JSON，老配方一个字都不变。</summary>
    [JsonPropertyName("fill")] public bool Fill { get; init; }

    [JsonIgnore] public int PointCount => Points.Length / 2;
    [JsonIgnore] public bool IsModel => How == HowModel;

    /// <summary>
    /// 规范化：半径夹到范围，点夹到 0..1、4 位小数，连着的重复点去掉，超过 <see cref="MaxPoints"/> 均匀抽掉；
    /// 补法不认识的当作自带的。一个点都没有（多边形不到 3 个点）时返回 null（这一笔不要）。
    /// </summary>
    public RetouchStroke? Normalized()
    {
        int n = Points.Length / 2;
        if (n == 0) return null;
        var pts = new List<double>(Points.Length);
        for (int i = 0; i < n; i++)
        {
            double x = R(Math.Clamp(Points[2 * i], 0, 1)), y = R(Math.Clamp(Points[2 * i + 1], 0, 1));
            if (double.IsNaN(x) || double.IsNaN(y)) continue;
            if (pts.Count >= 2 && pts[^2] == x && pts[^1] == y) continue;
            pts.Add(x);
            pts.Add(y);
        }
        if (Fill && pts.Count >= 4 && pts[0] == pts[^2] && pts[1] == pts[^1]) pts.RemoveRange(pts.Count - 2, 2);   // 闭合点重复了
        if (pts.Count == 0 || Fill && pts.Count < 6) return null;
        int m = pts.Count / 2;
        if (m > MaxPoints)
        {
            var kept = new List<double>(MaxPoints * 2);
            for (int k = 0; k < MaxPoints; k++)
            {
                int i = (int)Math.Round((double)k * (m - 1) / (MaxPoints - 1));
                kept.Add(pts[2 * i]);
                kept.Add(pts[2 * i + 1]);
            }
            pts = kept;
        }
        double r = double.IsNaN(Radius) ? 0.03 : Radius;
        return new RetouchStroke
        {
            Radius = Fill ? MinRadius : Math.Round(Math.Clamp(r, MinRadius, MaxRadius), 4),
            Points = pts.ToArray(),
            How = How == HowModel ? HowModel : HowClassic,
            Fill = Fill,
        };
    }

    public bool Equals(RetouchStroke? other) =>
        other is not null && Radius == other.Radius && How == other.How && Fill == other.Fill && Points.AsSpan().SequenceEqual(other.Points);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Radius);
        h.Add(How);
        h.Add(Fill);
        foreach (var p in Points) h.Add(p);
        return h.ToHashCode();
    }

    private static double R(double v) => Math.Round(v, 4);
}

/// <summary>修补的全部笔画（按涂的顺序，后面的在前面补好的结果上再补）。</summary>
public sealed record RetouchSettings
{
    /// <summary>一张照片最多几笔（超过的丢掉；编辑器在 200 笔时就提示）。</summary>
    public const int MaxStrokes = 1000;

    public static RetouchSettings None { get; } = new();

    public IReadOnlyList<RetouchStroke> Strokes { get; init; } = [];

    [JsonIgnore] public bool IsIdentity => Strokes.Count == 0;

    public RetouchSettings Add(RetouchStroke stroke) => new() { Strokes = [.. Strokes, stroke] };

    public RetouchSettings Normalized()
    {
        var list = Strokes.Select(s => s.Normalized()).OfType<RetouchStroke>().Take(MaxStrokes).ToList();
        return list.Count == 0 ? None : new RetouchSettings { Strokes = list };
    }

    public bool Equals(RetouchSettings? other) => other is not null && Strokes.SequenceEqual(other.Strokes);

    public override int GetHashCode()
    {
        var h = new HashCode();
        foreach (var s in Strokes) h.Add(s);
        return h.ToHashCode();
    }
}
