using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Timeline;

/// <summary>
/// 搜索框的第一版：日期 + 文件名 / 文件夹名 + 几个智能相簿关键词。不联网、不建索引，直接在时间线快照上过滤。
///   · 空格分开的每个词都要满足（AND）。
///   · 日期：「2024」「2024-05」「2024年5月」「2024/5/3」「2024年5月3日」「5月」「5月3日」。
///   · 关键词：视频、实况、收藏、截屏（截图）、已编辑（中英文都认）。
///   · 其他词：地名里包含它（「东京」「葛飾」），或照片的相对路径（含子文件夹名）里包含它，不分大小写；
///     或者照片里认出的文字包含它（文字识别，式样书 docs/design/ocr.md 3.5）。
///   · 人和宠物的名字（式样书 docs/design/people-pets.md 第 6 步）：有人就叫这个名字时，这个词只表示他 / 她的照片
///     （「豆豆」不再匹配文件名、文字里的「豆豆」）；名字里只是包含这个词时，和上面的匹配合在一起。
///   · 照片内容（式样书 docs/design/scene-search.md 第 5 节）：内容像这个词的照片也合在一起。和地名表里的名字完全一样的词
///     （「东京」「Tokyo」）只按地名找，不按内容找；日期、关键词、完全一样的名字前面已经处理了，不送进模型。
///   · 视觉查询的标签（式样书 docs/design/visual-lookup.md 第 6 节）：词和名字表里的名字（品种、花名、地标、菜名，任何语言、别名）
///     完全一样时，记了这个标签的照片也合在一起（地名也照样查：「浅草寺」既是地名也是地标）。
/// 给了 <c>textSearch</c>、<c>sceneSearch</c> 时会查数据库、跑模型，要在后台线程调用。
/// </summary>
public static partial class PhotoSearch
{
    /// <summary>解析结果：过滤条件；查询为空时返回 null。</summary>
    /// <param name="placeNames">时间线快照的地名表（<see cref="TimelineIndex.PlaceNames"/>），用来按地点搜索。</param>
    /// <param name="textSearch">照片里的文字包含这个词的照片 id（<c>LibraryDatabase.SearchOcr</c>）；null 时不按文字搜。</param>
    /// <param name="nameSearch">名字和这个词匹配的人 / 宠物的照片（<c>LibraryDatabase.SearchPersonNames</c>）；null 时不按名字搜。</param>
    /// <param name="sceneSearch">内容像这个词的照片 id（<c>SceneSearcher.Search</c>）；null、或者返回 null 时不按内容搜。</param>
    /// <param name="lookupSearch">记了这个名字的视觉查询标签的照片 id；null、或者返回 null 时不按标签搜。</param>
    public static Func<TimelinePhoto, bool>? Parse(string? query, IReadOnlyList<string>? placeNames = null,
        Func<string, IReadOnlySet<long>>? textSearch = null, Func<string, Storage.PersonNameMatch?>? nameSearch = null,
        Func<string, IReadOnlySet<long>?>? sceneSearch = null, Func<string, IReadOnlySet<long>?>? lookupSearch = null) =>
        Parse(query, placeNames is null ? null : new PlaceIndex(placeNames), textSearch, nameSearch, sceneSearch, lookupSearch);

    /// <summary>同上，地名用时间线的 <see cref="TimelineIndex.Places"/>（各种写法和上级，只看出现过的地点）。</summary>
    public static Func<TimelinePhoto, bool>? Parse(string? query, PlaceIndex? places,
        Func<string, IReadOnlySet<long>>? textSearch = null, Func<string, Storage.PersonNameMatch?>? nameSearch = null,
        Func<string, IReadOnlySet<long>?>? sceneSearch = null, Func<string, IReadOnlySet<long>?>? lookupSearch = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var culture = Loc.Culture;
        var predicates = new List<Func<TimelinePhoto, bool>>();
        for (int i = 0; i < terms.Length;)
        {
            // 界面语言写的日期可能是几个词（「May 2024」「3. Mai 2024」「2024년 5월 3일」）：先试最长的
            var taken = 0;
            for (int n = Math.Min(MaxDateWords, terms.Length - i); n >= 1 && taken == 0; n--)
            {
                if (n == 1 && TryParseDate(terms[i]) is not null) break;   // 中文写法先
                if (DateWords.TryParse(string.Join(' ', terms, i, n), culture) is { } parts)
                {
                    predicates.Add(p => parts.Matches(p.TakenAt));
                    taken = n;
                }
            }
            if (taken > 0) { i += taken; continue; }
            predicates.Add(ParseTerm(terms[i], places, textSearch, nameSearch, sceneSearch, lookupSearch));
            i++;
        }
        return p =>
        {
            foreach (var pred in predicates)
                if (!pred(p)) return false;
            return true;
        };
    }

    /// <summary>一个日期最多几个词（「Montag, 30. November 2026」= 4）。</summary>
    private const int MaxDateWords = 4;

    /// <summary>
    /// 关键词：中文（和几个英文）一直认，另外认界面语言里侧边栏的叫法（「Vidéos」「즐겨찾기」「Screenshots」），
    /// 侧边栏上叫什么就能搜什么（docs/design/i18n-setup-wizard.md 第 10 节第 5 条）。
    /// </summary>
    private static Func<TimelinePhoto, bool>? Keyword(string term)
    {
        var t = term.ToLowerInvariant();
        switch (t)
        {
            case "视频" or "影片" or "video" or "videos": return p => p.IsVideo;
            case "实况" or "实况照片" or "live": return p => p.IsLive && !p.IsVideo;
            case "收藏" or "favorite" or "favorites": return p => p.IsFavorite;
            case "截屏" or "截图" or "屏幕截图" or "录屏" or "screenshot" or "screenshots": return p => p.IsScreenshot;
            case "已编辑" or "编辑过" or "edited": return p => p.IsEdited;
            case "raw" or "raw+jpeg": return p => p.HasRaw;
        }
        if (Loc.Language == Loc.Source) return null;
        if (Is(t, "视频")) return p => p.IsVideo;
        if (Is(t, "实况照片")) return p => p.IsLive && !p.IsVideo;
        if (Is(t, "收藏")) return p => p.IsFavorite;
        if (Is(t, "屏幕截图")) return p => p.IsScreenshot;
        if (Is(t, "已编辑")) return p => p.IsEdited;
        return null;

        // 侧边栏的名字（多个词的「Live Photos」「Captures d’écran」整句才算；搜索词是按空格分开的，所以只有一个词的名字会命中）
        static bool Is(string lower, string zh) => string.Equals(lower, Loc.L(zh), StringComparison.CurrentCultureIgnoreCase);
    }

    private static Func<TimelinePhoto, bool> ParseTerm(string term, PlaceIndex? placeIndex,
        Func<string, IReadOnlySet<long>>? textSearch, Func<string, Storage.PersonNameMatch?>? nameSearch,
        Func<string, IReadOnlySet<long>?>? sceneSearch, Func<string, IReadOnlySet<long>?>? lookupSearch)
    {
        if (TryParseDate(term) is { } date) return date;
        if (Keyword(term) is { } keyword) return keyword;
        var names = nameSearch?.Invoke(term);
        if (names is { Exact: true, PhotoIds: var only }) return p => only.Contains(p.Id);
        // 先把匹配的地点找出来（只看出现过的地点，比各种写法和上级），每张照片只查一下集合
        var (places, exactPlace) = placeIndex?.Match(term) ?? (new HashSet<int>(), false);
        var texts = textSearch?.Invoke(term);
        var scenes = exactPlace ? null : sceneSearch?.Invoke(term);
        var tagged = lookupSearch?.Invoke(term);
        return p => (p.PlaceId >= 0 && places.Contains(p.PlaceId))
                    || p.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || (texts is not null && texts.Contains(p.Id))
                    || (names is not null && names.PhotoIds.Contains(p.Id))
                    || (scenes is not null && scenes.Contains(p.Id))
                    || (tagged is not null && tagged.Contains(p.Id));
    }

    private static readonly char[] PlaceSeparators = ['·', ',', '，', '、'];

    /// <summary>
    /// 地名表里的一项（现在是一个地名，如「葛飾区」；以后可能几级连在一起）里，有一级和这个词完全一样（不分大小写）：
    /// 这个词就是地名，只按地名找。
    /// </summary>
    internal static bool IsExactPlace(string placeName, string term)
    {
        foreach (var part in placeName.Split(PlaceSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (string.Equals(part, term, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    [GeneratedRegex(@"^(\d{4})$")]
    private static partial Regex YearRx();

    [GeneratedRegex(@"^(\d{4})\s*[-/.年]\s*(\d{1,2})\s*月?$")]
    private static partial Regex YearMonthRx();

    [GeneratedRegex(@"^(\d{4})\s*[-/.年]\s*(\d{1,2})\s*[-/.月]\s*(\d{1,2})\s*日?$")]
    private static partial Regex YearMonthDayRx();

    [GeneratedRegex(@"^(\d{1,2})月$")]
    private static partial Regex MonthRx();

    [GeneratedRegex(@"^(\d{1,2})月(\d{1,2})日?$")]
    private static partial Regex MonthDayRx();

    private static Func<TimelinePhoto, bool>? TryParseDate(string term)
    {
        Match m;
        if ((m = YearMonthDayRx().Match(term)).Success && Valid(Int(m, 1), Int(m, 2), Int(m, 3)))
        {
            var (y, mo, d) = (Int(m, 1), Int(m, 2), Int(m, 3));
            return p => p.TakenAt is var t && t.Year == y && t.Month == mo && t.Day == d;
        }
        if ((m = YearMonthRx().Match(term)).Success && Valid(Int(m, 1), Int(m, 2), 1))
        {
            var (y, mo) = (Int(m, 1), Int(m, 2));
            return p => p.TakenAt is var t && t.Year == y && t.Month == mo;
        }
        if ((m = YearRx().Match(term)).Success && Valid(Int(m, 1), 1, 1))
        {
            int y = Int(m, 1);
            return p => p.TakenAt.Year == y;
        }
        if ((m = MonthDayRx().Match(term)).Success && Valid(2000, Int(m, 1), Int(m, 2)))
        {
            var (mo, d) = (Int(m, 1), Int(m, 2));
            return p => p.TakenAt is var t && t.Month == mo && t.Day == d;
        }
        if ((m = MonthRx().Match(term)).Success && Valid(2000, Int(m, 1), 1))
        {
            int mo = Int(m, 1);
            return p => p.TakenAt.Month == mo;
        }
        return null;

        static int Int(Match m, int g) => int.Parse(m.Groups[g].ValueSpan);
        // 年份限定在 1900–2100：避免把「1234」这种文件名片段当成年份
        static bool Valid(int y, int mo, int d) =>
            y is >= 1900 and <= 2100 && mo is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, mo);
    }
}
