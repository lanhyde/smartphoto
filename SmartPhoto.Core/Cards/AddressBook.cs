using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Cards;

/// <summary>一个人的姓名和敬称（收件人本人、连名的人、寄件人）。</summary>
public sealed class AddressName
{
    public string Family { get; set; } = "";
    public string Given { get; set; } = "";
    /// <summary>敬称：様 / 殿 / 先生 / 御中…（寄件人不用）。</summary>
    public string Honorific { get; set; } = AddressBook.DefaultHonorific;

    [JsonIgnore] public bool IsEmpty => Family.Trim().Length == 0 && Given.Trim().Length == 0;

    public AddressName Clone() => new() { Family = Family, Given = Given, Honorific = Honorific };
}

/// <summary>地址簿里的一条（收件人或寄件人）。</summary>
public sealed class AddressEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>邮编：能整理成 7 位就存 7 位数字（<see cref="PostalCodes.Normalize"/>），整理不了的原样存。</summary>
    public string Zip { get; set; } = "";
    /// <summary>都道府県から番地まで。</summary>
    public string Address1 { get; set; } = "";
    /// <summary>建筑名、房间号。</summary>
    public string Address2 { get; set; } = "";
    public string Company { get; set; } = "";
    public string Department { get; set; } = "";
    public AddressName Name { get; set; } = new();
    /// <summary>连名（最多 <see cref="AddressBook.MaxJoint"/> 人）。姓空着表示和本人同姓。</summary>
    public List<AddressName> Joint { get; set; } = [];
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Modified { get; set; }

    /// <summary>列表里显示的名字：姓名，没有姓名时公司名。</summary>
    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            var n = $"{Name.Family} {Name.Given}".Trim();
            return n.Length > 0 ? n : Company.Trim();
        }
    }

    public AddressEntry Clone() => new()
    {
        Id = Id, Zip = Zip, Address1 = Address1, Address2 = Address2, Company = Company, Department = Department,
        Name = Name.Clone(), Joint = Joint.Select(j => j.Clone()).ToList(), Created = Created, Modified = Modified,
    };
}

/// <summary>每台打印机的位置微调（毫米，右、下为正）。</summary>
public sealed class PrintOffset
{
    public double XMm { get; set; }
    public double YMm { get; set; }
}

/// <summary>addresses.json 的内容。</summary>
public sealed class AddressBookData
{
    public int Version { get; set; } = 1;
    public AddressEntry? Sender { get; set; }
    public bool PrintSender { get; set; } = true;
    /// <summary>竖排地址里的数字换成汉数字（式样书第 3 节，默认开）。</summary>
    public bool KanjiDigits { get; set; } = true;
    /// <summary>宛名面字体：游明朝（默认）或游ゴシック。</summary>
    public string Font { get; set; } = "Yu Mincho";
    public List<AddressEntry> Recipients { get; set; } = [];
    /// <summary>打印机名 → 位置微调。</summary>
    public Dictionary<string, PrintOffset> PrintOffsets { get; set; } = [];
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(AddressBookData))]
internal sealed partial class AddressJsonContext : JsonSerializerContext;

/// <summary>
/// 地址簿（docs/design/card-address.md 第 4、8 节）：存在应用自己的 LocalState/addresses.json，不进图库数据库、不联网。
/// 里面是别人的个人信息：这个类不写日志，出错时异常信息里也不带姓名地址。
/// </summary>
public sealed class AddressBook
{
    public const string DefaultHonorific = "様";
    public const int MaxJoint = 3;
    /// <summary>打印位置微调的范围和一档的大小（毫米）。</summary>
    public const double MaxOffsetMm = 5, OffsetStepMm = 0.5;

    /// <summary>编辑对话框里给的敬称。</summary>
    public static readonly IReadOnlyList<string> Honorifics = ["様", "殿", "先生", "御中"];

    private readonly string _path;
    private readonly Func<DateTimeOffset> _now;

    public AddressBookData Data { get; private set; } = new();

    public AddressBook(string path, Func<DateTimeOffset>? now = null)
    {
        _path = path;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public string FilePath => _path;
    public IReadOnlyList<AddressEntry> Recipients => Data.Recipients;

    /// <summary>
    /// 读文件。没有文件 → 空的地址簿。文件坏了 → 改名留着（addresses.broken-日期.json），从空的开始，
    /// 返回改成的文件名（界面提示一句）；正常时返回 null。
    /// </summary>
    public string? Load()
    {
        Data = new();
        if (!File.Exists(_path)) return null;
        try
        {
            var data = JsonSerializer.Deserialize(File.ReadAllText(_path), AddressJsonContext.Default.AddressBookData)
                       ?? throw new JsonException("空的");
            Data = Sanitize(data);
            return null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            var dir = Path.GetDirectoryName(_path) ?? ".";
            var stem = Path.GetFileNameWithoutExtension(_path);
            var broken = Path.Combine(dir, $"{stem}.broken-{_now():yyyyMMdd-HHmmss}.json");
            for (int i = 2; File.Exists(broken); i++) broken = Path.Combine(dir, $"{stem}.broken-{_now():yyyyMMdd-HHmmss}-{i}.json");
            File.Move(_path, broken);
            return broken;
        }
    }

    /// <summary>写文件：先写临时文件再换名（写到一半断电不会把原来的弄坏）。</summary>
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Data, AddressJsonContext.Default.AddressBookData));
        File.Move(tmp, _path, overwrite: true);
    }

    /// <summary>「删除地址簿」：删掉文件，内存里也清空。</summary>
    public void DeleteAll()
    {
        if (File.Exists(_path)) File.Delete(_path);
        Data = new();
    }

    /// <summary>加一个收件人（整理字段、记时间）。返回加进去的那条。</summary>
    public AddressEntry Add(AddressEntry entry)
    {
        var e = Clean(entry.Clone());
        if (Data.Recipients.Any(r => r.Id == e.Id)) e.Id = Guid.NewGuid().ToString("N");
        e.Created = e.Modified = _now();
        Data.Recipients.Add(e);
        return e;
    }

    /// <summary>一次加几个（CSV 导入）。</summary>
    public IReadOnlyList<AddressEntry> AddRange(IEnumerable<AddressEntry> entries) => entries.Select(Add).ToList();

    /// <summary>改一个收件人（按 Id 找）。找不到返回 false。</summary>
    public bool Update(AddressEntry entry)
    {
        int i = Data.Recipients.FindIndex(r => r.Id == entry.Id);
        if (i < 0) return false;
        var e = Clean(entry.Clone());
        e.Created = Data.Recipients[i].Created;
        e.Modified = _now();
        Data.Recipients[i] = e;
        return true;
    }

    public bool Remove(string id) => Data.Recipients.RemoveAll(r => r.Id == id) > 0;

    public AddressEntry? Find(string id) => Data.Recipients.FirstOrDefault(r => r.Id == id);

    /// <summary>设寄件人（null = 清掉）。</summary>
    public void SetSender(AddressEntry? sender)
    {
        if (sender is null) { Data.Sender = null; return; }
        var e = Clean(sender.Clone());
        e.Created = Data.Sender?.Created ?? _now();
        e.Modified = _now();
        Data.Sender = e;
    }

    /// <summary>这台打印机的位置微调（没设过是 0, 0）。</summary>
    public PrintOffset OffsetFor(string? printer) =>
        printer is not null && Data.PrintOffsets.TryGetValue(printer, out var o) ? new PrintOffset { XMm = o.XMm, YMm = o.YMm } : new PrintOffset();

    /// <summary>设这台打印机的位置微调：限制在 ±5 mm、按 0.5 mm 一档取整；都是 0 时去掉这一项。</summary>
    public void SetOffset(string printer, double xMm, double yMm)
    {
        double x = ClampOffset(xMm), y = ClampOffset(yMm);
        if (x == 0 && y == 0) Data.PrintOffsets.Remove(printer);
        else Data.PrintOffsets[printer] = new PrintOffset { XMm = x, YMm = y };
    }

    public static double ClampOffset(double mm)
    {
        if (double.IsNaN(mm)) return 0;
        var v = Math.Round(Math.Clamp(mm, -MaxOffsetMm, MaxOffsetMm) / OffsetStepMm, MidpointRounding.AwayFromZero) * OffsetStepMm;
        return v == 0 ? 0 : v; // 去掉 -0
    }

    /// <summary>
    /// 整理一条：去掉前后空白、邮编整理成 7 位（整理不了的原样留着）、空的连名去掉、最多 3 人、敬称空着时补上
    /// （没有姓名只有公司名时补「御中」）。
    /// </summary>
    public static AddressEntry Clean(AddressEntry e)
    {
        e.Zip = PostalCodes.Normalize(e.Zip) ?? (e.Zip ?? "").Trim();
        e.Address1 = (e.Address1 ?? "").Trim();
        e.Address2 = (e.Address2 ?? "").Trim();
        e.Company = (e.Company ?? "").Trim();
        e.Department = (e.Department ?? "").Trim();
        e.Name = CleanName(e.Name ?? new());
        if (e.Name.IsEmpty && e.Company.Length > 0 && e.Name.Honorific == DefaultHonorific) e.Name.Honorific = "御中";
        e.Joint = (e.Joint ?? []).Select(j => CleanName(j ?? new())).Where(j => !j.IsEmpty).Take(MaxJoint).ToList();
        if (string.IsNullOrWhiteSpace(e.Id)) e.Id = Guid.NewGuid().ToString("N");
        return e;
    }

    private static AddressName CleanName(AddressName n) => new()
    {
        Family = (n.Family ?? "").Trim(),
        Given = (n.Given ?? "").Trim(),
        Honorific = string.IsNullOrWhiteSpace(n.Honorific) ? DefaultHonorific : n.Honorific.Trim(),
    };

    private static AddressBookData Sanitize(AddressBookData d)
    {
        d.Recipients = (d.Recipients ?? []).Where(r => r is not null).Select(r => Clean(r)).ToList();
        // Id 重复的（手改过文件）重新编号
        var seen = new HashSet<string>();
        foreach (var r in d.Recipients)
            if (!seen.Add(r.Id)) { r.Id = Guid.NewGuid().ToString("N"); seen.Add(r.Id); }
        if (d.Sender is not null) d.Sender = Clean(d.Sender);
        d.PrintOffsets = (d.PrintOffsets ?? []).Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => new PrintOffset { XMm = ClampOffset(kv.Value.XMm), YMm = ClampOffset(kv.Value.YMm) });
        if (string.IsNullOrWhiteSpace(d.Font)) d.Font = "Yu Mincho";
        return d;
    }
}
