using System.Text;

namespace SmartPhoto.Core.Cards;

/// <summary>CSV 的一列对应地址簿的哪一项。</summary>
public enum AddressField
{
    Ignore,
    Family,
    Given,
    /// <summary>姓名在一列里（「山田 太郎」：按空格分开；没有空格时全当姓）。</summary>
    FullName,
    Honorific,
    Zip,
    Prefecture,
    City,
    Address1,
    Address2,
    Company,
    Department,
    Joint1,
    Joint2,
    Joint3,
    Joint1Honorific,
    Joint2Honorific,
    Joint3Honorific,
}

/// <summary>读出来的 CSV：第一行是列名。</summary>
public sealed record CsvTable(IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows, string EncodingName);

/// <summary>导入的结果：读进来的几条、跳过的行数（缺姓名、整行空）。</summary>
public sealed record AddressImportResult(IReadOnlyList<AddressEntry> Entries, int Skipped);

/// <summary>
/// 地址簿的 CSV 导入导出（docs/design/card-address.md 第 4 节）。
/// 读：UTF-8（带不带 BOM 都认）或 Shift-JIS；引号、引号里的逗号和换行、"" 转义。列名认常见的写法（日文、英文、中文），
/// 认不出的列界面里让用户自己对应。写：UTF-8 带 BOM（Excel 直接打开不乱码），列名和读时认的一样，导出的能再导回来。
/// </summary>
public static class AddressCsv
{
    static AddressCsv() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // 列名 → 对应项。比较前列名做 NFKC、小写、去掉空白和「_ - ・ .」。
    private static readonly Dictionary<string, AddressField> Aliases = BuildAliases();

    private static Dictionary<string, AddressField> BuildAliases()
    {
        var d = new Dictionary<string, AddressField>();
        void Add(AddressField f, params string[] names)
        {
            foreach (var n in names) d[Key(n)] = f;
        }
        Add(AddressField.Family, "姓", "氏", "苗字", "名字", "せい", "セイ", "last name", "lastname", "family name", "familyname", "surname", "姓氏");
        Add(AddressField.Given, "名", "めい", "メイ", "first name", "firstname", "given name", "givenname", "名字(名)");
        Add(AddressField.FullName, "氏名", "名前", "お名前", "宛名", "フルネーム", "full name", "fullname", "name", "姓名", "收件人");
        Add(AddressField.Honorific, "敬称", "honorific", "title", "称谓");
        Add(AddressField.Zip, "郵便番号", "〒", "郵便", "zip", "zip code", "zipcode", "postal code", "postalcode", "postcode", "邮编", "邮政编码");
        Add(AddressField.Prefecture, "都道府県", "県", "prefecture", "state", "省");
        Add(AddressField.City, "市区町村", "市町村", "city", "市");
        Add(AddressField.Address1, "住所", "住所1", "自宅住所", "自宅住所1", "番地", "町域番地", "address", "address1", "address line 1", "street", "地址", "地址1");
        Add(AddressField.Address2, "住所2", "自宅住所2", "建物", "建物名", "マンション名", "address2", "address line 2", "building", "地址2");
        Add(AddressField.Company, "会社", "会社名", "勤務先", "勤務先名", "company", "organization", "organisation", "公司", "单位");
        Add(AddressField.Department, "部署", "部署名", "所属", "department", "部门");
        Add(AddressField.Joint1, "連名", "連名1");
        Add(AddressField.Joint2, "連名2");
        Add(AddressField.Joint3, "連名3");
        Add(AddressField.Joint1Honorific, "連名敬称", "連名1敬称", "敬称1");
        Add(AddressField.Joint2Honorific, "連名2敬称", "敬称2");
        Add(AddressField.Joint3Honorific, "連名3敬称", "敬称3");
        return d;
    }

    private static string Key(string header)
    {
        var s = header.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (!char.IsWhiteSpace(ch) && ch is not ('_' or '-' or '・' or '.')) sb.Append(ch);
        return sb.ToString();
    }

    // ---------------- 读 ----------------

    /// <summary>认编码：有 UTF-8 BOM、或整个文件是合法的 UTF-8 → UTF-8；否则 Shift-JIS（日本的年賀状软件、旧 Excel 导出的）。</summary>
    public static string Decode(byte[] bytes, out string encodingName)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encodingName = "UTF-8";
            return StrictUtf8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encodingName = "UTF-16";
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        try
        {
            var s = StrictUtf8.GetString(bytes);
            encodingName = "UTF-8";
            return s;
        }
        catch (DecoderFallbackException)
        {
            encodingName = "Shift-JIS";
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }

    /// <summary>读 CSV 文件的字节。整行空的跳过；列比列名少的补空，多的不管。</summary>
    public static CsvTable Read(byte[] bytes)
    {
        var text = Decode(bytes, out var enc);
        var rows = Parse(text).Where(r => r.Any(c => c.Trim().Length > 0)).ToList();
        if (rows.Count == 0) return new CsvTable([], [], enc);
        var headers = rows[0].Select(h => h.Trim()).ToList();
        var body = rows.Skip(1).Select(r => (IReadOnlyList<string>)Enumerable.Range(0, headers.Count).Select(i => i < r.Count ? r[i] : "").ToList()).ToList();
        return new CsvTable(headers, body, enc);
    }

    /// <summary>RFC 4180 风格的解析：逗号分隔，引号里可以有逗号、换行，"" 是一个引号。行尾 CRLF / LF / CR 都认。</summary>
    public static List<List<string>> Parse(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false, any = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else quoted = false;
                }
                else cell.Append(c);
                continue;
            }
            switch (c)
            {
                case '"' when cell.Length == 0:
                    quoted = true;
                    any = true;
                    break;
                case ',':
                    row.Add(cell.ToString());
                    cell.Clear();
                    any = true;
                    break;
                case '\r' or '\n':
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    if (any || cell.Length > 0 || row.Count > 0)
                    {
                        row.Add(cell.ToString());
                        rows.Add(row);
                    }
                    row = [];
                    cell.Clear();
                    any = false;
                    break;
                default:
                    cell.Append(c);
                    any = true;
                    break;
            }
        }
        if (any || cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>按列名猜每列对应什么；认不出的是 <see cref="AddressField.Ignore"/>。同一项只给第一个认出来的列。</summary>
    public static AddressField[] GuessMapping(IReadOnlyList<string> headers)
    {
        var map = new AddressField[headers.Count];
        var used = new HashSet<AddressField>();
        for (int i = 0; i < headers.Count; i++)
        {
            if (Aliases.TryGetValue(Key(headers[i]), out var f) && used.Add(f)) map[i] = f;
        }
        return map;
    }

    /// <summary>认出来的列够不够导入：至少要有姓名（姓、名、姓名一列其中之一）或公司名。</summary>
    public static bool HasName(IReadOnlyList<AddressField> map) =>
        map.Any(f => f is AddressField.Family or AddressField.Given or AddressField.FullName or AddressField.Company);

    /// <summary>按对应关系把每行变成地址簿的一条。没有姓名也没有公司名的行跳过。</summary>
    public static AddressImportResult Import(CsvTable table, IReadOnlyList<AddressField> map)
    {
        var list = new List<AddressEntry>();
        int skipped = 0;
        foreach (var row in table.Rows)
        {
            string Get(AddressField f)
            {
                for (int i = 0; i < map.Count && i < row.Count; i++)
                    if (map[i] == f) return row[i].Trim();
                return "";
            }
            var e = new AddressEntry
            {
                Zip = Get(AddressField.Zip),
                Address1 = Get(AddressField.Prefecture) + Get(AddressField.City) + Get(AddressField.Address1),
                Address2 = Get(AddressField.Address2),
                Company = Get(AddressField.Company),
                Department = Get(AddressField.Department),
            };
            var family = Get(AddressField.Family);
            var given = Get(AddressField.Given);
            if (family.Length == 0 && given.Length == 0) (family, given) = SplitName(Get(AddressField.FullName));
            e.Name = new AddressName { Family = family, Given = given, Honorific = Get(AddressField.Honorific) };
            var joints = new[] { (AddressField.Joint1, AddressField.Joint1Honorific), (AddressField.Joint2, AddressField.Joint2Honorific), (AddressField.Joint3, AddressField.Joint3Honorific) };
            foreach (var (jf, jh) in joints)
            {
                var j = Get(jf);
                if (j.Length == 0) continue;
                // 连名一般只写名；写了「姓 名」的照写
                var (jFamily, jGiven) = SplitName(j);
                if (jGiven.Length == 0) (jFamily, jGiven) = ("", jFamily);
                if (jFamily == family) jFamily = "";
                e.Joint.Add(new AddressName { Family = jFamily, Given = jGiven, Honorific = Get(jh) });
            }
            AddressBook.Clean(e);
            if (e.Name.IsEmpty && e.Company.Length == 0) { skipped++; continue; }
            list.Add(e);
        }
        return new AddressImportResult(list, skipped);
    }

    /// <summary>「山田 太郎」「山田　太郎」→（山田, 太郎）；没有空格 →（整个, ""）。</summary>
    public static (string Family, string Given) SplitName(string full)
    {
        var s = full.Trim();
        int i = s.IndexOfAny([' ', '　']);
        if (i < 0) return (s, "");
        return (s[..i].Trim(), s[(i + 1)..].Trim());
    }

    // ---------------- 写 ----------------

    private static readonly string[] ExportHeaders =
        ["姓", "名", "敬称", "郵便番号", "住所1", "住所2", "会社名", "部署名", "連名1", "連名1敬称", "連名2", "連名2敬称", "連名3", "連名3敬称"];

    /// <summary>导出成 CSV（UTF-8 带 BOM、CRLF）。</summary>
    public static byte[] Export(IEnumerable<AddressEntry> entries)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(",", ExportHeaders)).Append("\r\n");
        foreach (var e in entries)
        {
            var cells = new List<string>
            {
                e.Name.Family, e.Name.Given, e.Name.Honorific, PostalCodes.Format(e.Zip), e.Address1, e.Address2, e.Company, e.Department,
            };
            for (int i = 0; i < AddressBook.MaxJoint; i++)
            {
                var j = i < e.Joint.Count ? e.Joint[i] : null;
                cells.Add(j is null ? "" : j.Family.Length > 0 ? $"{j.Family} {j.Given}" : j.Given);
                cells.Add(j?.Honorific ?? "");
            }
            sb.Append(string.Join(",", cells.Select(Quote))).Append("\r\n");
        }
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    private static string Quote(string s) =>
        s.IndexOfAny([',', '"', '\r', '\n']) >= 0 || s.StartsWith(' ') || s.EndsWith(' ') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
