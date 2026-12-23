using System.IO.Compression;
using System.Text;
using SmartPhoto.Core.Scene;

namespace SmartPhoto.Core.Lookup;

/// <summary>名字表里的类别（docs/design/visual-lookup.md 第 4 节）。存进文件的值，不能改。</summary>
public enum LookupCategory : byte { Dog = 1, Cat = 2, Bird = 3, Animal = 4, Plant = 5, Landmark = 6, Food = 7 }

/// <summary>三种语言的一个说法（哪个没有就是 null）。</summary>
public sealed record LocalizedText(string? Zh, string? Ja, string? En)
{
    public static readonly LocalizedText Empty = new(null, null, null);

    public bool IsEmpty => Zh is null && Ja is null && En is null;

    /// <summary>按界面语言取（zh / ja / 别的当英文），没有时按 中→日→英 或 英→中→日 退。</summary>
    public string? For(string language) => language switch
    {
        "zh" => Zh ?? Ja ?? En,
        "ja" => Ja ?? Zh ?? En,
        _ => En ?? Zh ?? Ja,
    };
}

/// <summary>
/// 名字表的一项：<see cref="Id"/> 是 Wikidata 编号（Q 开头），手写的以 x- 开头。
/// <see cref="Vector"/> 是这一项几句说法的特征平均以后归一化（单位长度，和场景搜索的图片特征同一个空间）。
/// </summary>
public sealed class LabelEntry
{
    public required string Id { get; init; }
    public required LookupCategory Category { get; init; }
    public required LocalizedText Name { get; init; }
    /// <summary>学名（动植物）。</summary>
    public string? Scientific { get; init; }
    /// <summary>别名（任何语言，搜索用）。</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];
    /// <summary>所在城市（地标）。</summary>
    public LocalizedText City { get; init; } = LocalizedText.Empty;
    /// <summary>维基百科的条目名（zh / ja / en；没有的语言为 null）。</summary>
    public LocalizedText Wikipedia { get; init; } = LocalizedText.Empty;
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public required float[] Vector { get; init; }

    public bool HasLocation => Latitude is not null && Longitude is not null;

    /// <summary>这一项的全部名字（三种语言、学名、别名），搜索时比。</summary>
    public IEnumerable<string> AllNames()
    {
        if (Name.Zh is not null) yield return Name.Zh;
        if (Name.Ja is not null) yield return Name.Ja;
        if (Name.En is not null) yield return Name.En;
        if (Scientific is not null) yield return Scientific;
        foreach (var a in Aliases) yield return a;
    }

    public override string ToString() => $"{Id} {Name.Zh ?? Name.Ja ?? Name.En}";
}

/// <summary>
/// 大类的一句说法（「一张狗的照片」）。<see cref="Category"/> 为 null 的是「别的」（人、风景、文件……），
/// 认出这些就不往下认（第 3 节、第 13 节第 0 步）。同一类可以有几句（植物：「花」「植物」）。
/// </summary>
public sealed record CategoryPrompt(string Key, LookupCategory? Category, float[] Vector);

/// <summary>
/// 视觉查询的名字表（第 4 节）：大类的说法 + 几千个名字，特征都是事先用场景搜索的文字模型算好的，
/// 应用里不用跑文字模型。文件 Assets/lookup/labels.bin.gz 由 tools/lookup 做（<see cref="Write"/>）。
/// </summary>
public sealed class LabelTable
{
    public const int FormatVersion = 1;
    private const uint Magic = 0x544C5053; // "SPLT"

    /// <summary>表的版本（内容变了加一；记在标签里，变了全部重认）。</summary>
    public int Version { get; }
    /// <summary>算特征用的场景模型包版本；和装着的模型不一样时这张表不能用。</summary>
    public int ModelVersion { get; }
    public IReadOnlyList<CategoryPrompt> Categories { get; }
    public IReadOnlyList<LabelEntry> Labels { get; }

    private readonly Dictionary<string, LabelEntry> _byId;
    private readonly Dictionary<string, List<LabelEntry>> _byName;
    private readonly Dictionary<LookupCategory, LabelEntry[]> _byCategory;

    public LabelTable(int version, int modelVersion, IReadOnlyList<CategoryPrompt> categories, IReadOnlyList<LabelEntry> labels)
    {
        (Version, ModelVersion, Categories, Labels) = (version, modelVersion, categories, labels);
        _byId = new(StringComparer.Ordinal);
        _byName = new(StringComparer.Ordinal);
        foreach (var l in labels)
        {
            if (!_byId.TryAdd(l.Id, l)) throw new ArgumentException(L($"名称表中 {l.Id} 重复出现。"), nameof(labels));
            foreach (var n in l.AllNames().Select(NormalizeName).Where(n => n.Length > 0).Distinct())
            {
                if (!_byName.TryGetValue(n, out var list)) _byName[n] = list = [];
                list.Add(l);
            }
        }
        _byCategory = labels.GroupBy(l => l.Category).ToDictionary(g => g.Key, g => g.ToArray());
    }

    public LabelEntry? this[string id] => _byId.GetValueOrDefault(id);

    public IReadOnlyList<LabelEntry> InCategory(LookupCategory c) => _byCategory.TryGetValue(c, out var a) ? a : [];

    /// <summary>名字（任何语言、学名、别名）完全一样的项（不分大小写、全角半角，忽略空格和间隔号）。</summary>
    public IReadOnlyList<LabelEntry> FindByName(string name) =>
        _byName.TryGetValue(NormalizeName(name), out var list) ? list : [];

    /// <summary>比名字用的写法：NFKC、小写、去掉空格和「·・-」。</summary>
    public static string NormalizeName(string s)
    {
        var n = s.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var sb = new StringBuilder(n.Length);
        foreach (var ch in n)
            if (!char.IsWhiteSpace(ch) && ch is not ('·' or '・' or '-' or '‐' or '’' or '\'')) sb.Append(ch);
        return sb.ToString();
    }

    // ---------------- 文件 ----------------
    // gzip 里：magic、格式版本、表版本、模型版本、维数；大类（键、类别 0 = 别的、特征）；名字（编号、类别、
    // 名字三种、学名、城市三种、维基百科三种、别名、坐标、特征）。字符串是 BinaryWriter 的写法（空 = 没有），特征是 float16。

    public static LabelTable Read(Stream stream)
    {
        using var gz = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var r = new BinaryReader(gz, Encoding.UTF8);
        if (r.ReadUInt32() != Magic) throw new InvalidDataException(L("不是名称表文件。"));
        int format = r.ReadInt32();
        if (format != FormatVersion) throw new InvalidDataException(L($"无法识别名称表格式 {format}。"));
        int version = r.ReadInt32(), modelVersion = r.ReadInt32(), dim = r.ReadInt32();
        if (dim <= 0 || dim > 4096) throw new InvalidDataException(L("名称表的维数不正确。"));
        int nc = r.ReadInt32();
        var cats = new List<CategoryPrompt>(nc);
        for (int i = 0; i < nc; i++)
        {
            var key = r.ReadString();
            byte c = r.ReadByte();
            cats.Add(new CategoryPrompt(key, c == 0 ? null : CheckCategory(c), ReadVector(r, dim)));
        }
        int nl = r.ReadInt32();
        var labels = new List<LabelEntry>(nl);
        for (int i = 0; i < nl; i++)
        {
            var id = r.ReadString();
            var cat = CheckCategory(r.ReadByte());
            var name = ReadText(r);
            var sci = Opt(r.ReadString());
            var city = ReadText(r);
            var wiki = ReadText(r);
            int na = r.ReadInt32();
            var aliases = new string[na];
            for (int k = 0; k < na; k++) aliases[k] = r.ReadString();
            double? lat = null, lon = null;
            if (r.ReadBoolean()) { lat = r.ReadDouble(); lon = r.ReadDouble(); }
            labels.Add(new LabelEntry
            {
                Id = id, Category = cat, Name = name, Scientific = sci, City = city, Wikipedia = wiki, Aliases = aliases,
                Latitude = lat, Longitude = lon, Vector = ReadVector(r, dim),
            });
        }
        return new LabelTable(version, modelVersion, cats, labels);
    }

    public static LabelTable Load(string path)
    {
        using var f = File.OpenRead(path);
        return Read(f);
    }

    public void Write(Stream stream)
    {
        int dim = Categories.Count > 0 ? Categories[0].Vector.Length : Labels.Count > 0 ? Labels[0].Vector.Length : 0;
        using var gz = new GZipStream(stream, CompressionLevel.SmallestSize, leaveOpen: true);
        using var w = new BinaryWriter(gz, Encoding.UTF8);
        w.Write(Magic);
        w.Write(FormatVersion);
        w.Write(Version);
        w.Write(ModelVersion);
        w.Write(dim);
        w.Write(Categories.Count);
        foreach (var c in Categories)
        {
            w.Write(c.Key);
            w.Write((byte)(c.Category ?? 0));
            WriteVector(w, c.Vector, dim);
        }
        w.Write(Labels.Count);
        foreach (var l in Labels)
        {
            w.Write(l.Id);
            w.Write((byte)l.Category);
            WriteText(w, l.Name);
            w.Write(l.Scientific ?? "");
            WriteText(w, l.City);
            WriteText(w, l.Wikipedia);
            w.Write(l.Aliases.Count);
            foreach (var a in l.Aliases) w.Write(a);
            w.Write(l.HasLocation);
            if (l.HasLocation) { w.Write(l.Latitude!.Value); w.Write(l.Longitude!.Value); }
            WriteVector(w, l.Vector, dim);
        }
    }

    private static LookupCategory CheckCategory(byte b) =>
        Enum.IsDefined((LookupCategory)b) ? (LookupCategory)b : throw new InvalidDataException(L($"名称表中包含无法识别的类别 {b}。"));

    private static string? Opt(string s) => s.Length == 0 ? null : s;

    private static LocalizedText ReadText(BinaryReader r) => new(Opt(r.ReadString()), Opt(r.ReadString()), Opt(r.ReadString()));

    private static void WriteText(BinaryWriter w, LocalizedText t)
    {
        w.Write(t.Zh ?? "");
        w.Write(t.Ja ?? "");
        w.Write(t.En ?? "");
    }

    private static float[] ReadVector(BinaryReader r, int dim)
    {
        var bytes = r.ReadBytes(dim * 2);
        if (bytes.Length != dim * 2) throw new EndOfStreamException(L("名称表文件不完整。"));
        return SceneVectors.Decode(bytes);
    }

    private static void WriteVector(BinaryWriter w, float[] v, int dim)
    {
        if (v.Length != dim) throw new ArgumentException(L("特征维数不一致。"));
        w.Write(SceneVectors.Encode(v));
    }
}
