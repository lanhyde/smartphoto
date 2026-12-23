using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Editing;

/// <summary>
/// 非破坏性编辑的"配方"：原图永远不动，只记下要做哪些处理，显示和导出时按配方现场渲染。
///
/// 渲染顺序固定（见 App 里的 EditPipeline）：
///   源图（原照片按 EXIF 转正；或实况照片选的视频帧） → 修补（Retouch，只在原照片上） → 上色（Colorize） → 裁剪/旋转（Geometry） → 调节（Adjust，含分色调节） → 滤镜（Filter）
///
/// 存库时是 JSON，带版本号 "v"。以后加字段时：
///   - 新字段有默认值、默认值等于"不处理"的，不用升版本（旧配方读出来就是默认值）；
///   - 含义变了（比如某个滑块的映射改了）才升版本，并在 <see cref="EditRecipeJson.Parse"/> 里把旧版本换算过来。
/// 所有数值都是"与分辨率无关"的（裁剪用 0..1 的相对坐标），所以同一份配方可以用于缩略图、屏幕预览和原尺寸导出。
/// </summary>
public sealed record EditRecipe
{
    /// <summary>
    /// 程序认识的最高版本。2 = 滤镜可以是导入的 LUT（「lut:&lt;id&gt;」，docs/design/lut-histogram.md）。
    /// 只有用了 LUT 的配方才写 2（<see cref="EditRecipeJson.VersionOf"/>）：别的还是 1，哈希不变，缩略图不用重做；
    /// 旧版本程序读到 2 会当作「新版本的编辑」，显示原图、不覆盖，LUT 不会被悄悄丢掉。
    /// 3 = 有修补（去污点 / 去路人，docs/design/retouch.md 第 4 节），同样只有用了修补的配方写 3。
    /// 4 = 有实况效果（循环、来回、长曝光，docs/design/live-effects.md 第 3 节），只有用了效果的配方写 4：
    /// 旧版本程序不认识效果，显示原照片、不覆盖，长曝光不会被悄悄丢掉。
    /// 5 = 修补里有点选的多边形（<see cref="RetouchStroke.Fill"/>，docs/design/subject-cutout.md 第 4 节），只有用了点选的配方写 5：
    /// 旧版本程序会把多边形当成一条细线，所以要让它显示原照片、不覆盖。
    /// 6 = 视频的剪头尾 / 去掉声音（<see cref="Video"/>，docs/design/video-edit.md 第 3 节），只有剪过或去掉声音的配方写 6：
    /// 旧版本程序不认识，会放整段、有声音，所以让它当作「新版本的编辑」、不覆盖。
    /// 7 = 有上色（<see cref="Colorize"/>，docs/design/colorize.md 第 5.1 节），只有上了色的配方写 7：
    /// 旧版本程序不认识，会显示黑白原图，所以让它当作「新版本的编辑」、不覆盖。
    /// 8 = 有分色调节或新的饱和度算法（<see cref="Adjustments.Hsl"/>、<see cref="Adjustments.Skin"/>，docs/design/hsl.md 第 5 节），
    /// 只有用了的配方写 8：旧版本程序不认识，会少调颜色，所以让它当作「新版本的编辑」、不覆盖。
    /// </summary>
    public const int CurrentVersion = 8;

    public static EditRecipe Identity { get; } = new();

    /// <summary>
    /// 实况照片的"主照片"：用视频里这个时间点（毫秒）的一帧代替原照片，和 iOS 的「设为主照片」一样。
    /// null = 用原照片。视频帧分辨率比原照片低（iPhone 12 是 1440×1920）。
    /// 加这个字段没有升版本：默认值 null 就是"不处理"，旧配方读出来不受影响。
    /// </summary>
    public int? KeyFrameMs { get; init; }

    /// <summary>
    /// 实况照片的效果（docs/design/live-effects.md）：<see cref="LiveEffect.Live"/> = 原样。
    /// 长曝光时主照片那一帧（<see cref="KeyFrameMs"/>）不用但留着，换回别的效果时还是那一帧。
    /// 拷贝 / 粘贴编辑不带它（<see cref="WithLookOf"/> 保留这张自己的）。
    /// </summary>
    public LiveEffect LiveEffect { get; init; }

    /// <summary>源图用视频的哪一帧（毫秒）：长曝光时不用主照片（null），否则就是 <see cref="KeyFrameMs"/>。</summary>
    [JsonIgnore]
    public int? SourceKeyFrameMs => LiveEffect == LiveEffect.LongExposure ? null : KeyFrameMs;

    /// <summary>渲染照片要用实况视频（主照片是视频的一帧，或者长曝光）：调用方这时才去找视频。</summary>
    [JsonIgnore]
    public bool UsesLiveVideo => LiveEffect == LiveEffect.LongExposure || KeyFrameMs is not null;

    public GeometrySettings Geometry { get; init; } = new();
    public Adjustments Adjust { get; init; } = new();
    public FilterSettings Filter { get; init; } = new();

    /// <summary>
    /// 修补的笔画（docs/design/retouch.md）。坐标在原照片上；选了视频帧当主照片时不用（编辑器不让两个同时有）。
    /// 拷贝 / 粘贴编辑不带它（<see cref="WithLookOf"/> 保留这张自己的）。
    /// </summary>
    public RetouchSettings Retouch { get; init; } = RetouchSettings.None;

    /// <summary>
    /// 视频的剪头尾和去掉声音（docs/design/video-edit.md）。照片上没有意义（有了也不管）。
    /// 视频的转、裁、调色、滤镜用上面那几项，意思和照片一样。拷贝 / 粘贴编辑不带它。
    /// </summary>
    public VideoSettings Video { get; init; } = VideoSettings.None;

    /// <summary>
    /// 老照片自动上色（docs/design/colorize.md）。在修补之后、裁剪之前；视频上没有意义（<see cref="ForVideo"/> 去掉）。
    /// 拷贝 / 粘贴编辑带它（贴过去的每张自己算颜色，第 5.1 节）。
    /// </summary>
    public ColorizeSettings Colorize { get; init; } = ColorizeSettings.None;

    /// <summary>什么都没改（保存时等于删除编辑）。</summary>
    [JsonIgnore]
    public bool IsIdentity => KeyFrameMs is null && LiveEffect == LiveEffect.Live && Geometry.IsIdentity && Adjust.IsIdentity && Filter.IsIdentity && Retouch.IsIdentity && Video.IsIdentity && Colorize.IsIdentity;

    /// <summary>
    /// 套在视频上的那部分：去掉视频上没有意义的几项（实况主照片、实况效果、修补、上色），剩下转裁、调色、滤镜、剪头尾、去掉声音。
    /// </summary>
    public EditRecipe ForVideo() => this with { KeyFrameMs = null, LiveEffect = LiveEffect.Live, Retouch = RetouchSettings.None, Colorize = ColorizeSettings.None };

    /// <summary>视频播放时要一帧一帧按配方画（转、裁、调色、滤镜有一样改了）；只剪头尾 / 去掉声音的直接播放。</summary>
    [JsonIgnore]
    public bool NeedsVideoDrawing => !Geometry.IsIdentity || !Adjust.IsIdentity || !Filter.IsIdentity;

    /// <summary>有「效果」（调节、滤镜或上色不是"不处理"）：拷贝编辑拷的就是这部分（docs/design/copy-paste-edits.md 第 2 节、colorize.md 第 5.1 节）。</summary>
    [JsonIgnore]
    public bool HasLook => !Adjust.IsIdentity || !Filter.IsIdentity || !Colorize.IsIdentity;

    /// <summary>粘贴编辑：换上 <paramref name="source"/> 的调节、滤镜和上色；裁剪、旋转、实况主照片、实况效果、修补保留这张自己的。</summary>
    public EditRecipe WithLookOf(EditRecipe source) => this with { Adjust = source.Adjust, Filter = source.Filter, Colorize = source.Colorize };

    /// <summary>
    /// 视频之间粘贴（docs/design/video-edit.md 第 10 节第 7 条）：调节、滤镜之外再带上转 90° 和翻转；
    /// 拉直、裁剪、剪头尾、去掉声音保留这段自己的。
    /// </summary>
    /// <summary>视频能拷的：调节、滤镜，或者转过 / 翻过（视频之间粘的时候带上，docs/design/video-edit.md 第 10 节第 7 条）。上色不算（视频不上色）。</summary>
    public bool HasVideoLook => !Adjust.IsIdentity || !Filter.IsIdentity || Geometry.QuarterTurns != 0 || Geometry.FlipHorizontal;

    public EditRecipe WithLookAndTurnOf(EditRecipe source) => WithLookOf(source) with
    {
        Colorize = ColorizeSettings.None,
        Geometry = Geometry with { QuarterTurns = source.Geometry.QuarterTurns, FlipHorizontal = source.Geometry.FlipHorizontal },
    };

    /// <summary>规范化：数值夹到合法范围并四舍五入到 4 位小数，保证同样的效果得到同样的哈希。</summary>
    public EditRecipe Normalized() => new()
    {
        KeyFrameMs = KeyFrameMs is { } k ? Math.Max(0, k) : null,
        LiveEffect = Enum.IsDefined(LiveEffect) ? LiveEffect : LiveEffect.Live,
        Geometry = Geometry.Normalized(),
        Adjust = Adjust.Normalized(),
        Filter = Filter.Normalized(),
        Retouch = Retouch.Normalized(),
        Video = Video.Normalized(),
        Colorize = Colorize.Normalized(),
    };
}

/// <summary>
/// 裁剪/旋转。坐标系：照片先按 EXIF 转正，再顺时针转 QuarterTurns 个 90°、按需水平翻转，
/// 这时的画面叫"框"（frame）。拉直 = 在框里绕中心转 Straighten 度，并自动放大到刚好没有空角；
/// Crop 是框里的相对矩形（0..1）。
/// </summary>
public sealed record GeometrySettings
{
    /// <summary>顺时针 90° 的次数，0..3。</summary>
    public int QuarterTurns { get; init; }
    /// <summary>（在旋转之后）左右镜像。</summary>
    public bool FlipHorizontal { get; init; }
    /// <summary>拉直角度，-45..45 度，正数顺时针。</summary>
    public double Straighten { get; init; }
    public CropRect Crop { get; init; } = CropRect.Full;

    [JsonIgnore]
    public bool IsIdentity => QuarterTurns == 0 && !FlipHorizontal && Straighten == 0 && Crop.IsFull;

    public GeometrySettings Normalized() => this with
    {
        QuarterTurns = ((QuarterTurns % 4) + 4) % 4,
        Straighten = Math.Round(Math.Clamp(Straighten, -45, 45), 2),
        Crop = Crop.Normalized(),
    };
}

public sealed record CropRect
{
    public static CropRect Full { get; } = new();

    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; } = 1;
    public double Height { get; init; } = 1;

    public const double MinSize = 0.02;

    [JsonIgnore]
    public bool IsFull => X <= 1e-4 && Y <= 1e-4 && Width >= 1 - 1e-4 && Height >= 1 - 1e-4;

    public CropRect Normalized()
    {
        double w = Math.Clamp(Width, MinSize, 1), h = Math.Clamp(Height, MinSize, 1);
        double x = Math.Clamp(X, 0, 1 - w), y = Math.Clamp(Y, 0, 1 - h);
        var r = new CropRect { X = R(x), Y = R(y), Width = R(w), Height = R(h) };
        return r.IsFull ? Full : r;
    }

    /// <summary>画面顺时针转 90° 后，同一块区域在新画面里的位置。</summary>
    public CropRect RotatedClockwise() => new() { X = 1 - Y - Height, Y = X, Width = Height, Height = Width };

    /// <summary>画面左右镜像后，同一块区域的位置。</summary>
    public CropRect FlippedHorizontally() => this with { X = 1 - X - Width };

    private static double R(double v) => Math.Round(v, 4);
}

/// <summary>
/// 调节。除特别说明外都是 -1..1，0 = 不处理。具体怎么映射到 Win2D 效果见 EditPipeline。
/// </summary>
public sealed record Adjustments
{
    public double Exposure { get; init; }     // 曝光：±1.5 EV
    public double Brightness { get; init; }   // 亮度：中间调（伽马）
    public double Highlights { get; init; }   // 高光
    public double Shadows { get; init; }      // 阴影
    public double Contrast { get; init; }     // 对比度
    public double Saturation { get; init; }   // 饱和度
    public double Vibrance { get; init; }     // 自然饱和度
    public double Warmth { get; init; }       // 色温
    public double Tint { get; init; }         // 色调
    public double Sharpness { get; init; }    // 锐度：0..1
    public double Vignette { get; init; }     // 晕影：正数压暗四角，负数提亮

    /// <summary>分色调节（docs/design/hsl.md）：null = 没调。</summary>
    public HslSettings? Hsl { get; init; }

    /// <summary>
    /// 饱和度、自然饱和度用哪种算法（docs/design/hsl.md 第 5 节）：
    /// null = 原来的（颜色矩阵，以前编辑的照片都是这样，样子不变）；
    /// true / false = 新的（真正的自然饱和度，走颜色表），true 时保护肤色。
    /// 饱和度和自然饱和度都是 0 时没有意义，存的时候去掉。
    /// </summary>
    public bool? Skin { get; init; }

    /// <summary>饱和度、自然饱和度走新算法（颜色表）。</summary>
    [JsonIgnore]
    public bool NewSaturation => Skin is not null && (Saturation != 0 || Vibrance != 0);

    /// <summary>要一张颜色表（新的饱和度，或者分色调节）。</summary>
    [JsonIgnore]
    public bool NeedsColorTable => NewSaturation || Hsl is { IsIdentity: false };

    [JsonIgnore]
    public bool IsIdentity => this == Identity;

    public static Adjustments Identity { get; } = new();

    public Adjustments Normalized() => new()
    {
        Exposure = N(Exposure), Brightness = N(Brightness), Highlights = N(Highlights), Shadows = N(Shadows),
        Contrast = N(Contrast), Saturation = N(Saturation), Vibrance = N(Vibrance), Warmth = N(Warmth),
        Tint = N(Tint), Sharpness = Math.Round(Math.Clamp(Sharpness, 0, 1), 4), Vignette = N(Vignette),
        Hsl = HslSettings.Normalize(Hsl),
        Skin = N(Saturation) == 0 && N(Vibrance) == 0 ? null : Skin,
    };

    private static double N(double v) => Math.Round(Math.Clamp(v, -1, 1), 4);
}

public sealed record FilterSettings
{
    /// <summary>滤镜 id（见 <see cref="Filters"/>），null = 原片。</summary>
    public string? Name { get; init; }
    /// <summary>强度 0..1。</summary>
    public double Intensity { get; init; } = 1;

    [JsonIgnore]
    public bool IsIdentity => Name is null || Intensity <= 0;

    /// <summary>导入的 LUT（「lut:&lt;id&gt;」）。</summary>
    [JsonIgnore]
    public bool IsLut => Filters.IsLut(Name);

    public FilterSettings Normalized() =>
        Name is null || !Filters.IsKnown(Name) || Intensity <= 0
            ? new FilterSettings()
            : new FilterSettings { Name = Name, Intensity = Math.Round(Math.Clamp(Intensity, 0, 1), 4) };
}

/// <summary>滤镜清单（id 存进配方，只能追加不能改名）。具体颜色矩阵在 App 的 EditPipeline 里。</summary>
public static class Filters
{
    public static readonly (string Id, string Name)[] All =
    [
        ("vivid", L("鲜明")),
        ("vivid_warm", L("鲜暖色")),
        ("vivid_cool", L("鲜冷色")),
        ("dramatic", L("反差")),
        ("dramatic_warm", L("反差暖色")),
        ("dramatic_cool", L("反差冷色")),
        ("mono", L("单色")),
        ("silvertone", L("银色调")),
        ("noir", L("黑白")),
    ];

    public const string LutPrefix = "lut:";

    /// <summary>内置滤镜的 id，或者导入的 LUT（「lut:」+ 12 位小写十六进制，见 <see cref="LutLibrary"/>）。</summary>
    public static bool IsKnown(string id) => All.Any(f => f.Id == id) || IsLut(id);

    public static bool IsLut(string? id) =>
        id is { Length: 16 } && id.StartsWith(LutPrefix, StringComparison.Ordinal) && id.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>「lut:&lt;id&gt;」里的 id；不是 LUT 时 null。</summary>
    public static string? LutId(string? id) => IsLut(id) ? id![LutPrefix.Length..] : null;

    public static string LutName(string lutId) => LutPrefix + lutId;
}

/// <summary>实况照片的效果（docs/design/live-effects.md）。</summary>
public enum LiveEffect
{
    /// <summary>原样（按住播放实况）。</summary>
    Live = 0,
    /// <summary>循环：首尾接得上的一段一直循环播放（静音）。</summary>
    Loop = 1,
    /// <summary>来回：正着放完倒着放（静音）。</summary>
    Bounce = 2,
    /// <summary>长曝光：每一帧对齐后叠成一张，当这张照片的源图。</summary>
    LongExposure = 3,
}

/// <summary>效果在配方 JSON 里的名字。</summary>
public static class LiveEffects
{
    public static string? Name(LiveEffect effect) => effect switch
    {
        LiveEffect.Loop => "loop",
        LiveEffect.Bounce => "bounce",
        LiveEffect.LongExposure => "longExposure",
        _ => null,
    };

    /// <summary>读名字；不认识的（不该有：版本号挡在前面）当原样。</summary>
    public static LiveEffect Parse(string? name) => name switch
    {
        "loop" => LiveEffect.Loop,
        "bounce" => LiveEffect.Bounce,
        "longExposure" => LiveEffect.LongExposure,
        _ => LiveEffect.Live,
    };
}

/// <summary>配方的 JSON 读写和哈希。</summary>
public static class EditRecipeJson
{
    /// <summary>存库的格式：{"v":1,"geometry":{...},"adjust":{...},"filter":{...}}，默认值省略。</summary>
    public static string Serialize(EditRecipe recipe)
    {
        var doc = new RecipeDocument
        {
            V = VersionOf(recipe),
            KeyFrameMs = recipe.KeyFrameMs,
            LiveEffect = LiveEffects.Name(recipe.LiveEffect),
            Geometry = recipe.Geometry.IsIdentity ? null : recipe.Geometry,
            Adjust = recipe.Adjust.IsIdentity ? null : recipe.Adjust,
            Filter = recipe.Filter.IsIdentity ? null : recipe.Filter,
            Retouch = recipe.Retouch.IsIdentity ? null : [.. recipe.Retouch.Strokes],
            Video = recipe.Video.IsIdentity ? null : recipe.Video,
            Colorize = recipe.Colorize.IsIdentity ? null : recipe.Colorize,
        };
        return JsonSerializer.Serialize(doc, RecipeJsonContext.Default.RecipeDocument);
    }

    /// <summary>
    /// 读配方。版本比程序新（用新版程序编辑过、又回到旧版）时抛 <see cref="NotSupportedException"/>：
    /// 不能按旧理解乱渲染，调用方当作"无法显示编辑效果"处理，并且不要覆盖它。
    /// </summary>
    public static EditRecipe Parse(string json)
    {
        var doc = JsonSerializer.Deserialize(json, RecipeJsonContext.Default.RecipeDocument)
                  ?? throw new FormatException(L("配方为空"));
        if (doc.V > EditRecipe.CurrentVersion)
            throw new NotSupportedException(L($"配方版本 {doc.V} 高于程序支持的版本 {EditRecipe.CurrentVersion}"));
        if (doc.V < 1)
            throw new FormatException(L($"配方版本无效：{doc.V}"));
        // 将来升版本时，在这里把 doc.V 较小的旧配方换算成当前含义
        return new EditRecipe
        {
            KeyFrameMs = doc.KeyFrameMs,
            LiveEffect = LiveEffects.Parse(doc.LiveEffect),
            Geometry = doc.Geometry ?? new GeometrySettings(),
            Adjust = doc.Adjust ?? new Adjustments(),
            Filter = doc.Filter ?? new FilterSettings(),
            Retouch = doc.Retouch is { Count: > 0 } rt ? new RetouchSettings { Strokes = rt } : RetouchSettings.None,
            Video = doc.Video ?? VideoSettings.None,
            Colorize = doc.Colorize ?? ColorizeSettings.None,
        }.Normalized();
    }

    /// <summary>这份配方写成哪个版本：有分色调节或新饱和度是 8，上了色是 7，视频剪过 / 去掉声音是 6，有点选的多边形是 5，有实况效果是 4，有修补是 3，用了导入的 LUT 是 2，否则 1（见 <see cref="EditRecipe.CurrentVersion"/>）。</summary>
    public static int VersionOf(EditRecipe recipe) =>
        recipe.Adjust.Hsl is not null || recipe.Adjust.Skin is not null ? 8 : !recipe.Colorize.IsIdentity ? 7 : !recipe.Video.IsIdentity ? 6 : recipe.Retouch.Strokes.Any(s => s.Fill) ? 5 : recipe.LiveEffect != LiveEffect.Live ? 4 : !recipe.Retouch.IsIdentity ? 3 : recipe.Filter is { IsLut: true, IsIdentity: false } ? 2 : 1;

    /// <summary>16 位十六进制（SHA-256 的前 8 字节），参与缩略图缓存文件名。</summary>
    public static string Hash(string json)
    {
        Span<byte> h = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(json), h);
        return Convert.ToHexStringLower(h[..8]);
    }
}

internal sealed class RecipeDocument
{
    [JsonPropertyName("v")] public int V { get; set; }
    [JsonPropertyName("keyFrameMs")] public int? KeyFrameMs { get; set; }
    [JsonPropertyName("liveEffect")] public string? LiveEffect { get; set; }
    [JsonPropertyName("geometry")] public GeometrySettings? Geometry { get; set; }
    [JsonPropertyName("adjust")] public Adjustments? Adjust { get; set; }
    [JsonPropertyName("filter")] public FilterSettings? Filter { get; set; }
    [JsonPropertyName("retouch")] public List<RetouchStroke>? Retouch { get; set; }
    [JsonPropertyName("video")] public VideoSettings? Video { get; set; }
    [JsonPropertyName("colorize")] public ColorizeSettings? Colorize { get; set; }
}

// 源生成：发布版开了裁剪（trimming），不能靠反射序列化
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(RecipeDocument))]
internal sealed partial class RecipeJsonContext : JsonSerializerContext;
