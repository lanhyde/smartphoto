using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Geo;

/// <summary>
/// 认粘贴进来的坐标（式样书 docs/design/date-location.md 3.4）：
///   · 小数：「35.7796, 139.9036」（Google 地图右键复制的格式）、「35.7796 139.9036」、「-33.86,151.21」；
///   · 带方向：「35.7796N 139.9036E」「N35.7796 E139.9036」「33.86° S, 151.21° E」「北纬 35.78 东经 139.90」；
///   · 度分秒：「35°46'46.6"N 139°54'13.0"E」「35度46分46.6秒」，也认 ′ ″。
/// 没写方向时第一个是纬度。超出范围的（纬度 > 90 之类）不认。
/// </summary>
public static partial class CoordinateParser
{
    // 一个坐标：度 [° 分 ['] [秒 ["]]]。方向写在前面（N35.78）还是后面（35.78N）由整串的第一个字决定，
    // 不然「N35.78 E139.90」里的 E 会被当成第一个坐标的后缀。
    private const string Number = """
        (?<deg>[-+]?\d+(?:\.\d+)?)\s*(?:°\s*)?
        (?:(?<min>\d+(?:\.\d+)?)\s*'\s*(?:(?<sec>\d+(?:\.\d+)?)\s*(?:"|'')\s*)?)?
        """;

    [GeneratedRegex(@"(?<dir>[NSEW])\s*" + Number, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex PrefixCoordinate();

    [GeneratedRegex(Number + @"\s*(?<dir>[NSEW])?", RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex SuffixCoordinate();

    public static bool TryParse(string? text, out double latitude, out double longitude)
    {
        latitude = longitude = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = Normalize(text);

        var regex = s[0] is 'N' or 'S' or 'E' or 'W' ? PrefixCoordinate() : SuffixCoordinate();
        var matches = new List<(double Value, char? Dir)>();
        int pos = 0;
        while (pos < s.Length && matches.Count < 3)
        {
            // 两个坐标之间只能有空白、逗号、分号、斜杠
            while (pos < s.Length && (char.IsWhiteSpace(s[pos]) || s[pos] is ',' or ';' or '/')) pos++;
            if (pos >= s.Length) break;
            var m = regex.Match(s, pos);
            if (!m.Success || m.Index != pos || m.Length == 0) return false;
            var dir = m.Groups["dir"].Success ? m.Groups["dir"].Value[0] : (char?)null;
            if (!TryValue(m, dir, out var v)) return false;
            matches.Add((v, dir));
            pos = m.Index + m.Length;
        }
        if (matches.Count != 2 || pos < s.Length) return false;

        var (a, b) = (matches[0], matches[1]);
        bool aIsLon = a.Dir is 'E' or 'W', bIsLat = b.Dir is 'N' or 'S';
        bool aIsLat = a.Dir is 'N' or 'S', bIsLon = b.Dir is 'E' or 'W';
        if ((aIsLat && bIsLat) || (aIsLon && bIsLon)) return false;
        (latitude, longitude) = aIsLon || bIsLat ? (b.Value, a.Value) : (a.Value, b.Value);
        return latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180 && !(latitude == 0 && longitude == 0);
    }

    private static bool TryValue(Match m, char? dir, out double value)
    {
        var inv = CultureInfo.InvariantCulture;
        value = double.Parse(m.Groups["deg"].Value, inv);
        bool negative = value < 0 || m.Groups["deg"].Value.StartsWith('-');
        double deg = Math.Abs(value);
        if (m.Groups["min"].Success)
        {
            // 度分秒时度必须是整数，分秒 < 60
            if (deg != Math.Floor(deg)) return false;
            double min = double.Parse(m.Groups["min"].Value, inv);
            double sec = m.Groups["sec"].Success ? double.Parse(m.Groups["sec"].Value, inv) : 0;
            if (min >= 60 || sec >= 60) return false;
            deg += min / 60 + sec / 3600;
        }
        if (dir is not null && negative) return false;   // 「-35 S」这种不认
        if (dir is 'S' or 'W') negative = true;
        value = negative ? -deg : deg;
        return true;
    }

    /// <summary>全角半角、中文的方向和度分秒、各种引号都换成一种写法。</summary>
    private static string Normalize(string text)
    {
        var s = text.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
        var sb = new StringBuilder(s);
        sb.Replace("北纬", "N").Replace("北緯", "N").Replace("南纬", "S").Replace("南緯", "S")
          .Replace("东经", "E").Replace("東経", "E").Replace("東經", "E").Replace("西经", "W").Replace("西経", "W").Replace("西經", "W")
          .Replace('度', '°').Replace('º', '°').Replace('˚', '°').Replace('分', '\'').Replace('秒', '"')
          .Replace('′', '\'').Replace('’', '\'').Replace('‘', '\'').Replace('´', '\'')
          .Replace('″', '"').Replace('”', '"').Replace('“', '"').Replace('、', ',');
        return sb.ToString();
    }
}
