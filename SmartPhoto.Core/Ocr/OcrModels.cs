using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Ocr;

/// <summary>识别出的一行：整理后的文字 + 外框（相对原图转正后的宽高，0..1）。</summary>
public sealed record OcrLine(
    [property: JsonPropertyName("t")] string Text,
    [property: JsonPropertyName("x")] float X,
    [property: JsonPropertyName("y")] float Y,
    [property: JsonPropertyName("w")] float Width,
    [property: JsonPropertyName("h")] float Height);

/// <summary>一种语言的引擎对一张照片的识别结果（行里的文字是引擎原样给的，还没整理）。</summary>
public sealed record OcrLanguageResult(string Language, IReadOnlyList<OcrLine> Lines);

/// <summary>数据库里 ocr.state。数值只能追加。</summary>
public enum OcrState
{
    Done = 1,
    /// <summary>读不了或解不了原图。「重新识别」会再试。</summary>
    Failed = 2,
}

/// <summary>一张照片的识别结果（式样书 docs/design/ocr.md 第 4 节）。</summary>
public sealed record OcrRecord(
    long PhotoId,
    string Languages,
    string Text,
    string? DisplayLanguage,
    IReadOnlyList<OcrLine> Lines,
    OcrState State)
{
    public bool HasText => Text.Length > 0;
}

/// <summary>设置 › 诊断里的识别统计（只算时间线上的照片）。</summary>
public sealed record OcrStats(int Photos, int Done, int WithText, int Failed)
{
    public int Pending => Photos - Done - Failed;
}

/// <summary>行的 JSON（存在 ocr.lines）。发布版开了裁剪，用源生成。</summary>
public static class OcrLinesJson
{
    public static string Serialize(IReadOnlyList<OcrLine> lines) =>
        JsonSerializer.Serialize(lines.ToArray(), OcrJsonContext.Default.OcrLineArray);

    public static IReadOnlyList<OcrLine> Parse(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize(json, OcrJsonContext.Default.OcrLineArray) ?? [];
}

[JsonSerializable(typeof(OcrLine[]))]
internal sealed partial class OcrJsonContext : JsonSerializerContext;
