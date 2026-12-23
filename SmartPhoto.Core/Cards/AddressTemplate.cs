using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Cards;

/// <summary>一组邮编格子：上端、每格宽高、每格左边的 x（毫米，宛名面左上角为原点）、数字的字号。</summary>
public sealed record AddressZipBoxes(double Top, double Width, double Height, IReadOnlyList<double> X, double DigitPt);

/// <summary>一块竖排文字的区域和字号范围（字号在范围里自动缩）。</summary>
public sealed record AddressTextArea(CardRect Rect, double MinPt, double MaxPt);

/// <summary>
/// 宛名面的模板（docs/design/card-address.md 第 3 节）：明信片竖放（100×148 mm，邮票在左上），
/// 收件人邮编格子、地址、姓名，寄件人的邮编格子、地址、姓名。数值放在 Assets/cards/address/*.json 里，量过真明信片后改 JSON。
/// </summary>
public sealed record AddressTemplate(
    string Id,
    CardText Name,
    AddressZipBoxes Zip,
    AddressZipBoxes SenderZip,
    AddressTextArea Address,
    AddressTextArea Recipient,
    AddressTextArea SenderAddress,
    AddressTextArea SenderName,
    CardRect Stamp,
    string DigitFont,
    uint GuideColor)
{
    public const double WidthMm = CardTemplate.ShortMm, HeightMm = CardTemplate.LongMm;

    /// <summary>JSON → 模板；有问题时抛 <see cref="CardTemplateException"/>（列出所有问题）。</summary>
    public static AddressTemplate Parse(string json, string sourceName = "")
    {
        AddressTemplateDto? dto;
        try { dto = JsonSerializer.Deserialize(json, AddressTemplateJsonContext.Default.AddressTemplateDto); }
        catch (JsonException ex) { throw new CardTemplateException(sourceName, [L($"无法读取 JSON：{ex.Message}")]); }
        if (dto is null) throw new CardTemplateException(sourceName, [L("为空")]);
        var problems = new List<string>();
        var name = string.IsNullOrEmpty(dto.Id) ? sourceName : dto.Id;
        if (string.IsNullOrWhiteSpace(dto.Id)) problems.Add(L("缺少 id"));

        AddressZipBoxes Boxes(AddressZipBoxesDto? b, string where)
        {
            if (b is null) { problems.Add(L($"缺少 {where}")); return new AddressZipBoxes(0, 1, 1, [], 1); }
            var xs = b.X ?? [];
            if (xs.Length != 7) problems.Add(L($"{where}.x 须填写 7 个格子的左边位置"));
            if (b.Width <= 0 || b.Height <= 0) problems.Add(L($"{where}：格子的宽和高须大于 0"));
            if (b.DigitPt <= 0) problems.Add(L($"{where}.digitPt 须大于 0"));
            for (int i = 1; i < xs.Length; i++)
                if (xs[i] < xs[i - 1] + b.Width) problems.Add(L($"{where}.x：第 {i + 1} 格与前一格重叠"));
            if (xs.Length > 0 && (xs[0] < 0 || xs[^1] + b.Width > WidthMm || b.Top < 0 || b.Top + b.Height > HeightMm))
                problems.Add(L($"{where}：超出明信片范围"));
            return new AddressZipBoxes(b.Top, b.Width, b.Height, xs, b.DigitPt);
        }

        CardRect Rect(double[]? r, string where)
        {
            if (r is not { Length: 4 }) { problems.Add(L($"{where}：rect 须写为 [x, y, 宽, 高]（毫米）")); return new CardRect(0, 0, 1, 1); }
            var rect = new CardRect(r[0], r[1], r[2], r[3]);
            if (r.Any(v => double.IsNaN(v) || double.IsInfinity(v)) || rect.Width <= 0 || rect.Height <= 0)
                problems.Add(L($"{where}：宽和高须大于 0"));
            else if (rect.X < 0 || rect.Y < 0 || rect.Right > WidthMm + 1e-9 || rect.Bottom > HeightMm + 1e-9)
                problems.Add(L($"{where}：超出明信片范围"));
            return rect;
        }

        AddressTextArea Area(AddressTextAreaDto? a, string where)
        {
            if (a is null) { problems.Add(L($"缺少 {where}")); return new AddressTextArea(new CardRect(0, 0, 1, 1), 1, 1); }
            var rect = Rect(a.Rect, where);
            double max = a.MaxPt, min = a.MinPt <= 0 ? max : a.MinPt;
            if (max <= 0) problems.Add(L($"{where}：maxPt 须大于 0"));
            else if (min > max) problems.Add(L($"{where}：minPt（{min}）大于 maxPt（{max}）"));
            return new AddressTextArea(rect, min, max);
        }

        var t = new AddressTemplate(
            dto.Id ?? "",
            new CardText(dto.Name?.Ja ?? "", dto.Name?.Zh ?? ""),
            Boxes(dto.Zip, "zip"),
            Boxes(dto.SenderZip, "senderZip"),
            Area(dto.Address, "address"),
            Area(dto.Recipient, "recipient"),
            Area(dto.SenderAddress, "senderAddress"),
            Area(dto.SenderName, "senderName"),
            dto.Stamp is null ? new CardRect(0, 0, 0, 0) : Rect(dto.Stamp, "stamp"),
            string.IsNullOrWhiteSpace(dto.DigitFont) ? "Arial" : dto.DigitFont,
            CardTemplates.Color(dto.GuideColor ?? "#E03C3C", "guideColor", problems));
        if (problems.Count > 0) throw new CardTemplateException(name, problems);
        return t;
    }
}

internal sealed class AddressTemplateDto
{
    public string? Id { get; set; }
    public CardTextDto? Name { get; set; }
    public AddressZipBoxesDto? Zip { get; set; }
    public AddressZipBoxesDto? SenderZip { get; set; }
    public AddressTextAreaDto? Address { get; set; }
    public AddressTextAreaDto? Recipient { get; set; }
    public AddressTextAreaDto? SenderAddress { get; set; }
    public AddressTextAreaDto? SenderName { get; set; }
    public double[]? Stamp { get; set; }
    public string? DigitFont { get; set; }
    public string? GuideColor { get; set; }
}

internal sealed class AddressZipBoxesDto
{
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double[]? X { get; set; }
    public double DigitPt { get; set; }
}

internal sealed class AddressTextAreaDto
{
    public double[]? Rect { get; set; }
    public double MinPt { get; set; }
    public double MaxPt { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(AddressTemplateDto))]
internal sealed partial class AddressTemplateJsonContext : JsonSerializerContext;
