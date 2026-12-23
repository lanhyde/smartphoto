namespace SmartPhoto.Core.Geo;

/// <summary>一张没有位置、但有真正拍摄时间的照片（要补位置的）。</summary>
public readonly record struct LocationCandidate(long Id, long TakenAtTicks);

/// <summary>一张带位置的照片（参照）：文件里的位置或用户改的位置，不是「按时间补上的」。</summary>
public readonly record struct LocationReference(long Id, long TakenAtTicks, double Latitude, double Longitude);

/// <summary>建议：<see cref="PhotoId"/> 用 <see cref="ReferenceId"/> 的位置，两张相差 <see cref="MinutesApart"/> 分钟。</summary>
public readonly record struct LocationSuggestion(long PhotoId, long TakenAtTicks, long ReferenceId, double Latitude, double Longitude, int MinutesApart);

/// <summary>同一天、补到同一个地方的一组建议（「补位置建议」页上的一行）。</summary>
public sealed record LocationSuggestionGroup(DateOnly Day, string Place, IReadOnlyList<LocationSuggestion> Items)
{
    public int MinMinutes => Items.Min(i => i.MinutesApart);
    public int MaxMinutes => Items.Max(i => i.MinutesApart);
}

/// <summary>
/// 按时间补位置（式样书 docs/design/date-location.md 3.5）：没有位置的照片，前后 <c>window</c>（30 分钟）内有带位置的照片，
/// 就用时间上最近的那张的位置（一样近时用前面那张）。不插值：两点之间插值可能落在海里。
/// 只做计算，参照照片本身不能是「按时间补上的」（调用方不把它们放进参照），所以不会连环推。
/// </summary>
public static class LocationSuggester
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(30);

    public static IReadOnlyList<LocationSuggestion> Suggest(
        IReadOnlyList<LocationCandidate> candidates, IReadOnlyList<LocationReference> references, TimeSpan window)
    {
        if (candidates.Count == 0 || references.Count == 0) return [];
        var refs = references.OrderBy(r => r.TakenAtTicks).ThenBy(r => r.Id).ToArray();
        var times = refs.Select(r => r.TakenAtTicks).ToArray();
        var list = new List<LocationSuggestion>();
        foreach (var c in candidates)
        {
            int i = Array.BinarySearch(times, c.TakenAtTicks);
            if (i < 0) i = ~i;
            else while (i > 0 && times[i - 1] == c.TakenAtTicks) i--;   // 同一时刻有几张：取第一张
            // i = 第一个 ≥ 它的参照；i - 1 = 它前面最近的
            LocationReference? best = null;
            long bestDiff = long.MaxValue;
            if (i - 1 >= 0) { best = refs[i - 1]; bestDiff = c.TakenAtTicks - times[i - 1]; }
            if (i < refs.Length && times[i] - c.TakenAtTicks < bestDiff) { best = refs[i]; bestDiff = times[i] - c.TakenAtTicks; }
            if (best is not { } r || bestDiff > window.Ticks) continue;
            int minutes = (int)Math.Round(TimeSpan.FromTicks(bestDiff).TotalMinutes);
            list.Add(new LocationSuggestion(c.Id, c.TakenAtTicks, r.Id, r.Latitude, r.Longitude, minutes));
        }
        return list;
    }

    /// <summary>
    /// 按「哪天 + 补到哪里」分组：地名用 <paramref name="placeName"/>（反向地理编码），没有地名的按坐标（0.1°，约 10 km）。
    /// 新的日子排前面（和时间线一样），组里按时间排。
    /// </summary>
    public static IReadOnlyList<LocationSuggestionGroup> Group(
        IReadOnlyList<LocationSuggestion> suggestions, Func<double, double, string?> placeName)
    {
        var names = new Dictionary<(double, double), string>();
        string NameOf(LocationSuggestion s)
        {
            var key = (s.Latitude, s.Longitude);
            if (!names.TryGetValue(key, out var n))
            {
                n = placeName(s.Latitude, s.Longitude)
                    ?? L($"{FormattableString.Invariant($"{s.Latitude:F1}, {s.Longitude:F1}")} 附近");
                names[key] = n;
            }
            return n;
        }
        return suggestions
            .GroupBy(s => (Day: DateOnly.FromDateTime(new DateTime(s.TakenAtTicks)), Place: NameOf(s)))
            .Select(g => new LocationSuggestionGroup(g.Key.Day, g.Key.Place,
                g.OrderBy(s => s.TakenAtTicks).ThenBy(s => s.PhotoId).ToList()))
            .OrderByDescending(g => g.Day)
            .ThenByDescending(g => g.Items[^1].TakenAtTicks)
            .ToList();
    }
}
