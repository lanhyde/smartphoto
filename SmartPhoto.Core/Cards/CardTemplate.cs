using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Cards;

/// <summary>贺卡上的一块区域，单位毫米，原点在纸的左上角。</summary>
public readonly record struct CardRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>默认文字等按语言分的字符串：日文、中文两套（式样书第 10 节第 5 条）。</summary>
public enum CardLanguage { Ja, Zh }

public static class CardLanguages
{
    /// <summary>系统语言是中文时用中文，其他都用日文（年賀状是日本的习俗）。</summary>
    public static CardLanguage FromCulture(string cultureName) =>
        cultureName.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? CardLanguage.Zh : CardLanguage.Ja;
}

public sealed record CardText(string Ja, string Zh)
{
    public string Pick(CardLanguage lang) => lang == CardLanguage.Zh ? (Zh.Length > 0 ? Zh : Ja) : (Ja.Length > 0 ? Ja : Zh);
}

public enum CardPatternKind { None, Seigaiha, Asanoha, Dots, Stripes }

public enum CardTextAlign { Start, Center, End }

public enum CardDecorationKind { Line, Rect, Ellipse, Seal, Pattern, Zodiac }

/// <summary>背景：纯色，或从上到下的渐变（<see cref="Color2"/>）。颜色是 0xAARRGGBB。</summary>
public sealed record CardBackground(uint Color, uint? Color2);

/// <summary>照片框。</summary>
public sealed record CardPhotoFrame(string Id, CardRect Rect, double CornerMm, double BorderMm, uint BorderColor);

/// <summary>
/// 一段文字。字号单位是点（pt）：放得下时用 <see cref="MaxPt"/>，放不下往下缩，最小 <see cref="MinPt"/>。
/// <see cref="Vertical"/> 竖排（从上到下、从右往左）；<see cref="StackedDigits"/> 竖排时英文数字一个个立起来。
/// </summary>
public sealed record CardTextBox(
    string Id, CardText Label, CardRect Rect, string Font, double MinPt, double MaxPt,
    bool Vertical, bool StackedDigits, CardTextAlign Align, uint Color, bool Bold, CardText Default);

/// <summary>
/// 装饰：线（从 Rect 左上到右下）、矩形、椭圆（<see cref="StrokeMm"/> 为 0 时填满）、
/// 印章（圆角方框里一个字，如「未」）、花纹（在 Rect 里铺 <see cref="Pattern"/>）。
/// 生肖图（贺卡那一年的生肖，<see cref="Style"/> 是 ink 水墨 / papercut 剪纸，按比例放进 Rect 的正中）。
/// 一般画在照片下面；<see cref="Above"/> 的画在照片上面（比如压在照片角上的印章）。
/// </summary>
public sealed record CardDecoration(
    CardDecorationKind Kind, CardRect Rect, uint Color, double StrokeMm,
    string? Text, string? Font, CardPatternKind Pattern, double ScaleMm, bool Above = false, string? Style = null);

/// <summary>一个贺卡模板（docs/design/greeting-cards.md 第 3 节）：模板 JSON 读出来、检查过的样子。</summary>
public sealed record CardTemplate(
    string Id, CardText Name, string Category, bool Landscape,
    CardBackground Background,
    IReadOnlyList<CardDecoration> Decorations,
    IReadOnlyList<CardPhotoFrame> Photos,
    IReadOnlyList<CardTextBox> Texts)
{
    /// <summary>明信片 100×148 mm。</summary>
    public const double ShortMm = 100, LongMm = 148;

    public double WidthMm => Landscape ? LongMm : ShortMm;
    public double HeightMm => Landscape ? ShortMm : LongMm;
}

/// <summary>模板 JSON 有问题：<see cref="Problems"/> 是每一条问题。</summary>
public sealed class CardTemplateException(string templateName, IReadOnlyList<string> problems)
    : Exception(L($"贺卡模板「{templateName}」有问题：{string.Join(L("；"), problems)}"))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>读模板 JSON（格式见 Assets/cards/*.json），检查框在纸里、字号合理、id 不重复。</summary>
public static class CardTemplates
{
    /// <summary>照片框、文字框可以超出纸边这么多（毫米）：出血。装饰不限（花纹本来就会画到纸外再裁掉）。</summary>
    public const double BleedMm = 3;

    /// <summary>
    /// 打开编辑器时先挑的模板：11–1 月年賀状优先，其他月份年賀状靠后；照片框的个数和张数最接近的；一样时按列表顺序。
    /// </summary>
    public static CardTemplate PickFor(IReadOnlyList<CardTemplate> templates, int photoCount, DateTime today)
    {
        if (templates.Count == 0) throw new ArgumentException(L("缺少模板"), nameof(templates));
        bool newYear = today.Month is 11 or 12 or 1;
        return templates
            .Select((t, i) => (t, i, score: (newYear == (t.Category == "newyear") ? 0 : 10) + Math.Abs(t.Photos.Count - photoCount)))
            .OrderBy(x => x.score).ThenBy(x => x.i).First().t;
    }

    public static CardTemplate Parse(string json, string sourceName = "")
    {
        CardTemplateDto? dto;
        try { dto = JsonSerializer.Deserialize(json, CardJsonContext.Default.CardTemplateDto); }
        catch (JsonException ex) { throw new CardTemplateException(sourceName, [L($"无法读取 JSON：{ex.Message}")]); }
        if (dto is null) throw new CardTemplateException(sourceName, [L("为空")]);

        var problems = new List<string>();
        var name = string.IsNullOrEmpty(dto.Id) ? sourceName : dto.Id;
        if (string.IsNullOrWhiteSpace(dto.Id)) problems.Add(L("缺少 id"));
        bool landscape = dto.Orientation switch
        {
            "landscape" => true,
            "portrait" or null => false,
            _ => Problem(problems, L($"orientation 只能为 portrait 或 landscape，不能为「{dto.Orientation}」"), false),
        };
        double paperW = landscape ? CardTemplate.LongMm : CardTemplate.ShortMm, paperH = landscape ? CardTemplate.ShortMm : CardTemplate.LongMm;

        var background = new CardBackground(
            Color(dto.Background?.Color ?? "#FFFFFF", "background.color", problems),
            dto.Background?.Color2 is { } c2 ? Color(c2, "background.color2", problems) : null);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var photos = new List<CardPhotoFrame>();
        foreach (var (p, i) in (dto.Photos ?? []).Select((p, i) => (p, i)))
        {
            var where = $"photos[{i}]";
            var id = Id(p.Id, where, ids, problems);
            var rect = Rect(p.Rect, where, problems);
            InPaper(rect, paperW, paperH, where, problems);
            if (p.CornerMm < 0 || p.BorderMm < 0) problems.Add(L($"{where}：圆角、白边不能为负数"));
            photos.Add(new CardPhotoFrame(id, rect, p.CornerMm, p.BorderMm, Color(p.BorderColor ?? "#FFFFFF", where + ".borderColor", problems)));
        }

        var texts = new List<CardTextBox>();
        foreach (var (t, i) in (dto.Texts ?? []).Select((t, i) => (t, i)))
        {
            var where = $"texts[{i}]";
            var id = Id(t.Id, where, ids, problems);
            var rect = Rect(t.Rect, where, problems);
            InPaper(rect, paperW, paperH, where, problems);
            if (string.IsNullOrWhiteSpace(t.Font)) problems.Add(L($"{where}：缺少 font"));
            double max = t.MaxPt, min = t.MinPt <= 0 ? max : t.MinPt;
            if (max <= 0) problems.Add(L($"{where}：maxPt 须大于 0"));
            else if (min > max) problems.Add(L($"{where}：minPt（{min}）大于 maxPt（{max}）"));
            var align = t.Align switch
            {
                "start" or null => CardTextAlign.Start,
                "center" => CardTextAlign.Center,
                "end" => CardTextAlign.End,
                _ => Problem(problems, L($"{where}：align 只能为 start、center、end"), CardTextAlign.Start),
            };
            texts.Add(new CardTextBox(id, Text(t.Label), rect, t.Font ?? "", min, max, t.Vertical, t.StackedDigits, align,
                Color(t.Color ?? "#000000", where + ".color", problems), t.Bold, Text(t.Default)));
        }

        var decorations = new List<CardDecoration>();
        foreach (var (d, i) in (dto.Decorations ?? []).Select((d, i) => (d, i)))
        {
            var where = $"decorations[{i}]";
            var kind = d.Kind switch
            {
                "line" => CardDecorationKind.Line,
                "rect" => CardDecorationKind.Rect,
                "ellipse" => CardDecorationKind.Ellipse,
                "seal" => CardDecorationKind.Seal,
                "pattern" => CardDecorationKind.Pattern,
                "zodiac" => CardDecorationKind.Zodiac,
                _ => Problem(problems, L($"{where}：无法识别的 kind「{d.Kind}」"), CardDecorationKind.Rect),
            };
            var rect = Rect(d.Rect, where, problems, allowZeroSize: kind == CardDecorationKind.Line);
            var pattern = Pattern(d.Pattern, where, problems);
            if (kind == CardDecorationKind.Pattern && pattern == CardPatternKind.None) problems.Add(L($"{where}：花纹须指定 pattern"));
            if (kind == CardDecorationKind.Seal && string.IsNullOrEmpty(d.Text)) problems.Add(L($"{where}：印章须指定 text"));
            if (kind == CardDecorationKind.Line && d.StrokeMm <= 0) problems.Add(L($"{where}：线条须指定 strokeMm"));
            if (kind == CardDecorationKind.Pattern && d.ScaleMm <= 0) problems.Add(L($"{where}：花纹须指定 scaleMm"));
            if (kind == CardDecorationKind.Zodiac && d.Style is not ("ink" or "papercut")) problems.Add(L($"{where}：生肖图的 style 只能为 ink 或 papercut"));
            decorations.Add(new CardDecoration(kind, rect, Color(d.Color ?? "#000000", where + ".color", problems), d.StrokeMm,
                d.Text, d.Font, pattern, d.ScaleMm, d.Above, d.Style));
        }

        if (photos.Count == 0 && texts.Count == 0) problems.Add(L("既无照片框也无文字"));
        if (problems.Count > 0) throw new CardTemplateException(name, problems);
        return new CardTemplate(dto.Id!, Text(dto.Name), dto.Category ?? "", landscape, background, decorations, photos, texts);
    }

    private static T Problem<T>(List<string> problems, string message, T fallback)
    {
        problems.Add(message);
        return fallback;
    }

    private static string Id(string? id, string where, HashSet<string> ids, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(id)) { problems.Add(L($"{where}：缺少 id")); return where; }
        if (!ids.Add(id)) problems.Add(L($"{where}：id「{id}」重复"));
        return id;
    }

    private static CardRect Rect(double[]? r, string where, List<string> problems, bool allowZeroSize = false)
    {
        if (r is not { Length: 4 }) { problems.Add(L($"{where}：rect 须写为 [x, y, 宽, 高]（毫米）")); return default; }
        var rect = new CardRect(r[0], r[1], r[2], r[3]);
        if (r.Any(v => double.IsNaN(v) || double.IsInfinity(v))) problems.Add(L($"{where}：rect 中含有非数字的值"));
        else if (allowZeroSize ? rect.Width < 0 || rect.Height < 0 : rect.Width <= 0 || rect.Height <= 0)
            problems.Add(L($"{where}：宽和高须大于 0"));
        return rect;
    }

    private static void InPaper(CardRect r, double paperW, double paperH, string where, List<string> problems)
    {
        if (r.X < -BleedMm || r.Y < -BleedMm || r.Right > paperW + BleedMm || r.Bottom > paperH + BleedMm)
            problems.Add(L($"{where}：超出纸张范围（{paperW}×{paperH} mm）"));
    }

    private static CardPatternKind Pattern(string? p, string where, List<string> problems) => p switch
    {
        null or "none" => CardPatternKind.None,
        "seigaiha" => CardPatternKind.Seigaiha,
        "asanoha" => CardPatternKind.Asanoha,
        "dots" => CardPatternKind.Dots,
        "stripes" => CardPatternKind.Stripes,
        _ => Problem(problems, L($"{where}：无法识别的 pattern「{p}」"), CardPatternKind.None),
    };

    private static CardText Text(CardTextDto? t) => new(t?.Ja ?? "", t?.Zh ?? "");

    /// <summary>"#RRGGBB" 或 "#AARRGGBB" → 0xAARRGGBB。</summary>
    public static uint Color(string s, string where, List<string> problems)
    {
        if (TryParseColor(s, out var c)) return c;
        problems.Add(L($"{where}：颜色「{s}」须写为 #RRGGBB 或 #AARRGGBB"));
        return 0xFF000000;
    }

    public static bool TryParseColor(string s, out uint color)
    {
        color = 0;
        if (s.Length is not (7 or 9) || s[0] != '#') return false;
        if (!uint.TryParse(s.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return false;
        color = s.Length == 7 ? 0xFF000000 | v : v;
        return true;
    }
}

// ---------------- JSON ----------------

internal sealed class CardTemplateDto
{
    public string? Id { get; set; }
    public CardTextDto? Name { get; set; }
    public string? Category { get; set; }
    public string? Orientation { get; set; }
    public CardBackgroundDto? Background { get; set; }
    public List<CardDecorationDto>? Decorations { get; set; }
    public List<CardPhotoDto>? Photos { get; set; }
    public List<CardTextBoxDto>? Texts { get; set; }
}

internal sealed class CardTextDto
{
    public string? Ja { get; set; }
    public string? Zh { get; set; }
}

internal sealed class CardBackgroundDto
{
    public string? Color { get; set; }
    public string? Color2 { get; set; }
}

internal sealed class CardPhotoDto
{
    public string? Id { get; set; }
    public double[]? Rect { get; set; }
    public double CornerMm { get; set; }
    public double BorderMm { get; set; }
    public string? BorderColor { get; set; }
}

internal sealed class CardTextBoxDto
{
    public string? Id { get; set; }
    public CardTextDto? Label { get; set; }
    public double[]? Rect { get; set; }
    public string? Font { get; set; }
    public double MinPt { get; set; }
    public double MaxPt { get; set; }
    public bool Vertical { get; set; }
    public bool StackedDigits { get; set; }
    public string? Align { get; set; }
    public string? Color { get; set; }
    public bool Bold { get; set; }
    public CardTextDto? Default { get; set; }
}

internal sealed class CardDecorationDto
{
    public string? Kind { get; set; }
    public double[]? Rect { get; set; }
    public string? Color { get; set; }
    public double StrokeMm { get; set; }
    public string? Text { get; set; }
    public string? Font { get; set; }
    public string? Pattern { get; set; }
    public double ScaleMm { get; set; }
    public bool Above { get; set; }
    public string? Style { get; set; }
}

// 源生成：发布版开了裁剪（trimming），不能靠反射序列化
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(CardTemplateDto))]
internal sealed partial class CardJsonContext : JsonSerializerContext;
