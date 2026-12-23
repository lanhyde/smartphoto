using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace SmartPhoto.Core.Geo;

/// <summary>
/// 离线地名搜索（「调整位置」里输入地名，式样书 docs/design/date-location.md 3.4）。
/// 数据是 Assets/geo/search.bin.gz（tools/geodata/build_search.py 生成）：GeoNames 人口 ≥ 5000 或行政中心的地点，
/// 每个带中文、日文（含假名读音）、英文、本地名等几个写法，按人口从大到小排。
/// 搜索 = 所有写法里找「以输入开头」的（先把两边都归一：大小写、全角半角、重音符号、片假名→平假名、
/// 戸 / 户 / 戶 这类异体字），完全相同的排前面，其余按人口。全部扫一遍，7 万多个地点几毫秒。
/// </summary>
public sealed class PlaceSearch
{
    public readonly record struct Place(string Name, string CountryCode, double Latitude, double Longitude);

    /// <summary>一个搜索结果：地点和匹配上的那个写法（「Kyoto」搜到「京都市」时是 Kyoto）。</summary>
    public readonly record struct Match(Place Place, string MatchedName);

    private readonly Place[] _places;
    private readonly string[][] _names;     // 原样的写法（第一个是显示名）
    private readonly string[][] _folded;    // 归一后的写法

    private PlaceSearch(Place[] places, string[][] names)
    {
        _places = places;
        _names = names;
        _folded = new string[names.Length][];
        for (int i = 0; i < names.Length; i++)
        {
            var f = new string[names[i].Length];
            for (int j = 0; j < f.Length; j++) f[j] = Fold(names[i][j]);
            _folded[i] = f;
        }
    }

    public int Count => _places.Length;

    public static PlaceSearch Load(Stream gzipped)
    {
        using var gz = new GZipStream(gzipped, CompressionMode.Decompress);
        using var r = new BinaryReader(gz, Encoding.UTF8);
        int version = r.ReadInt32();
        if (version != 1) throw new InvalidDataException($"search.bin version {version}");
        int n = r.ReadInt32();
        var places = new Place[n];
        var names = new string[n][];
        for (int i = 0; i < n; i++)
        {
            float lat = r.ReadSingle(), lon = r.ReadSingle();
            var cc = Encoding.ASCII.GetString(r.ReadBytes(2));
            int k = r.ReadByte();
            var list = new string[k];
            for (int j = 0; j < k; j++) list[j] = r.ReadString();
            places[i] = new Place(k > 0 ? list[0] : "", cc, lat, lon);
            names[i] = list;
        }
        return new PlaceSearch(places, names);
    }

    public static PlaceSearch? TryLoad(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            return Load(f);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>测试用：按给的顺序（当作人口从大到小）。</summary>
    public static PlaceSearch FromPlaces(IEnumerable<(string[] Names, string CountryCode, double Lat, double Lon)> places)
    {
        var list = places.ToList();
        return new PlaceSearch(
            list.Select(p => new Place(p.Names[0], p.CountryCode, p.Lat, p.Lon)).ToArray(),
            list.Select(p => p.Names).ToArray());
    }

    public IReadOnlyList<Match> Search(string query, int max = 8)
    {
        var q = Fold(query);
        if (q.Length == 0 || max <= 0) return [];
        var exact = new List<Match>();
        var prefix = new List<Match>();
        for (int i = 0; i < _folded.Length; i++)
        {
            var keys = _folded[i];
            int hit = -1;
            bool isExact = false;
            for (int j = 0; j < keys.Length; j++)
            {
                if (!keys[j].StartsWith(q, StringComparison.Ordinal)) continue;
                if (keys[j].Length == q.Length) { hit = j; isExact = true; break; }
                if (hit < 0) hit = j;
            }
            if (hit < 0) continue;
            var m = new Match(_places[i], _names[i][hit]);
            if (isExact) { if (exact.Count < max) exact.Add(m); }
            else if (prefix.Count < max) prefix.Add(m);
            if (exact.Count >= max) break;
        }
        return exact.Concat(prefix).Take(max).ToList();
    }

    // ---------------- 归一 ----------------

    /// <summary>
    /// 地名里常见的异体字：简体 / 繁体 / 日文新字体归到同一个字（左边的每个字都换成右边那个）。
    /// 不追求完整，只收地名里常见的，够「松户 = 松戸 = 松戶」「广岛 = 広島 = 廣島」「东京 = 東京」就行。
    /// </summary>
    private static readonly (string From, char To)[] s_variants =
    [
        ("戸戶", '户'), ("沢澤", '泽'), ("広廣", '广'), ("島嶋", '岛'), ("浜濱", '滨'), ("県縣", '县'), ("區", '区'),
        ("臺", '台'), ("灣", '湾'), ("門", '门'), ("關関", '关'), ("東", '东'), ("陽", '阳'), ("龍竜", '龙'), ("鄉郷", '乡'),
        ("鎮", '镇'), ("橋", '桥'), ("嶺", '岭'), ("莊荘", '庄'), ("華", '华'), ("興", '兴'), ("豐豊", '丰'), ("雲", '云'),
        ("寧", '宁'), ("萬", '万'), ("開", '开'), ("會", '会'), ("營営", '营'), ("寶", '宝'), ("齊斉", '齐'), ("蘇", '苏'),
        ("蘭", '兰'), ("樂楽", '乐'), ("國", '国'), ("黃", '黄'), ("鳳", '凤'), ("鐵鉄", '铁'), ("錦", '锦'), ("陳", '陈'),
        ("葉", '叶'), ("鄭", '郑'), ("劉", '刘'), ("楊", '杨'), ("張", '张'), ("趙", '赵'), ("漢", '汉'), ("圓円", '圆'),
        ("遼", '辽'), ("遠", '远'), ("運", '运'), ("達", '达'), ("邊辺", '边'), ("雙", '双'), ("雞鶏", '鸡'), ("靈霊", '灵'),
        ("頭", '头'), ("風", '风'), ("飛", '飞'), ("館", '馆'), ("馬", '马'), ("驛駅", '驿'), ("鹽塩", '盐'), ("麥麦", '麦'),
        ("龜亀", '龟'), ("義", '义'), ("崗", '岗'), ("淺", '浅'), ("長", '长'), ("岡", '冈'), ("橫", '横'), ("兒児", '儿'),
        ("葉", '叶'), ("靜静", '静'), ("沖", '冲'), ("縄繩", '绳'), ("宮", '宫'), ("鳥", '鸟'), ("愛", '爱'), ("賀", '贺'),
        ("庫", '库'), ("徳德", '德'), ("須", '须'), ("鎌", '镰'), ("倉", '仓'), ("軽輕", '轻'), ("鶴", '鹤'), ("銚", '铫'),
        ("習", '习'), ("飾", '饰'), ("練", '练'), ("渋澁", '涩'), ("黒", '黑'), ("並", '并'), ("慶", '庆'), ("廈", '厦'),
        ("濟済", '济'), ("瀋", '沈'), ("爾", '尔'), ("連", '连'), ("貴", '贵'), ("亞亜", '亚'), ("薩", '萨'), ("烏", '乌'),
        ("魯", '鲁'), ("銀", '银'), ("溫", '温'), ("紹", '绍'), ("揚", '扬'), ("煙", '烟'), ("濰", '潍'), ("臨", '临'),
        ("麗", '丽'), ("頭", '头'), ("無", '无'), ("錫", '锡'), ("岩", '岩'), ("條条", '条'), ("與", '与'), ("們", '们'),
        ("灘", '滩'), ("潟", '泻'), ("嶼", '屿'), ("鹿", '鹿'), ("圍囲", '围'), ("湾", '湾'), ("廟", '庙'), ("壩", '坝'),
        ("縣", '县'), ("鄰隣", '邻'), ("場", '场'), ("塲", '场'), ("壽寿", '寿'), ("惠恵", '惠'), ("碼", '码'), ("莆", '莆'),
        ("價価", '价'), ("觀観", '观'), ("聖", '圣'), ("禮礼", '礼'), ("讃", '赞'), ("贊", '赞'), ("藤", '藤'), ("榮栄", '荣'),
        ("髙", '高'), ("﨑", '崎'), ("嵜", '崎'), ("峯", '峰'), ("舘", '馆'), ("檜桧", '桧'), ("櫻桜", '樱'), ("澤", '泽'),
        ("鵬", '鹏'), ("盧", '卢'), ("灤", '滦'), ("贛", '赣'), ("閩", '闽'), ("滬", '沪'), ("羅", '罗'), ("萊", '莱'),
        ("維", '维'), ("納", '纳'), ("倫", '伦'), ("約", '约'), ("紐", '纽'), ("頓", '顿'), ("麼", '么'), ("內", '内'),
        ("貝", '贝'), ("聯", '联'),
    ];

    private static readonly Dictionary<char, char> s_variantMap = BuildVariantMap();

    private static Dictionary<char, char> BuildVariantMap()
    {
        var map = new Dictionary<char, char>();
        foreach (var (from, to) in s_variants)
            foreach (var ch in from)
                if (ch != to) map[ch] = to;
        return map;
    }

    /// <summary>
    /// 归一：全角半角（NFKC）、去掉重音符号（São → sao）、小写、片假名 → 平假名、异体字归一，
    /// 去掉空格和标点（「New York」=「newyork」）。地名里的小「ヶ」「ヵ」读作「ケ」「カ」，归成同一个（鎌ヶ谷 = 鎌ケ谷）。
    /// 异体字先查 <see cref="s_variants"/>（日文新字体：浜、県、鎌；还有 瀋 → 沈 这种 Windows 转错的），
    /// 剩下的繁体再用 Windows 自带的繁 → 简转换（孫 → 孙、葉 → 叶；docs/design/place-names.md 第 0 步）。
    /// </summary>
    public static string Fold(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var d = s.Normalize(NormalizationForm.FormKC).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c0 in d)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c0);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpaceSeparator
                or UnicodeCategory.DashPunctuation or UnicodeCategory.OtherPunctuation
                or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.Control)
            {
                // 日文的浊点（FormD 把「ど」拆成「と」+ 浊点）要留着，不然「まつど」=「まつと」
                if (c0 is not ('\u3099' or '\u309A')) continue;
            }
            char c = char.ToLowerInvariant(c0);
            if (c is 'ヶ' or 'ゖ') c = 'け';         // 小ヶ / ゖ（鎌ヶ谷、霞ヶ関）
            else if (c is 'ヵ' or 'ゕ') c = 'か';    // 小ヵ / ゕ
            else if (c is >= 'ァ' and <= 'ヶ') c = (char)(c - 0x60);   // 片假名 → 平假名
            if (s_variantMap.TryGetValue(c, out var v)) c = v;
            sb.Append(c);
        }
        return ToSimplified(sb.ToString().Normalize(NormalizationForm.FormC));
    }

    private const uint LcmapSimplifiedChinese = 0x02000000;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string src, int srcLength,
        [System.Runtime.InteropServices.Out] char[] dest, int destLength, IntPtr version, IntPtr reserved, IntPtr param);

    /// <summary>繁体 → 简体（Windows 的 LCMapStringEx，一个字换一个字）；没有汉字、不是 Windows 或转换失败时原样返回。</summary>
    private static string ToSimplified(string s)
    {
        bool cjk = false;
        foreach (var c in s) if (c >= '㐀') { cjk = true; break; }
        if (!cjk || !OperatingSystem.IsWindows()) return s;
        var buf = new char[s.Length];
        int n = LCMapStringEx("zh-CN", LcmapSimplifiedChinese, s, s.Length, buf, buf.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return n == s.Length ? new string(buf) : s;
    }
}
