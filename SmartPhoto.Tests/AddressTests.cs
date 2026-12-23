using System.IO.Compression;
using System.Text;
using SmartPhoto.Core.Cards;

namespace SmartPhoto.Tests;

/// <summary>
/// 贺卡的宛名面（docs/design/card-address.md）：邮编查询、地址簿、CSV、宛名排版。
/// 地址和姓名全是编的（第 8 节：仓库里不放真实地址）。
/// </summary>
public sealed class AddressTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "smartphoto-address-tests-" + Guid.NewGuid().ToString("N"));

    public AddressTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ---------------- 邮编 ----------------

    /// <summary>按 build_postal.py 的格式现场写一个小的 SPZ1。</summary>
    private static MemoryStream Spz(params (int Code, string Pref, string City, string Town)[] records)
    {
        var strings = new List<string> { "" };
        int Sid(string s)
        {
            int i = strings.IndexOf(s);
            if (i >= 0) return i;
            strings.Add(s);
            return strings.Count - 1;
        }
        var recs = records.Select(r => (r.Code, Sid(r.Pref), Sid(r.City), Sid(r.Town))).ToList();
        var raw = new MemoryStream();
        using (var w = new BinaryWriter(raw, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("SPZ1"u8.ToArray());
            w.Write(strings.Count);
            foreach (var s in strings)
            {
                var b = Encoding.UTF8.GetBytes(s);
                w.Write((ushort)b.Length);
                w.Write(b);
            }
            w.Write(recs.Count);
            foreach (var (c, p, ci, t) in recs) { w.Write(c); w.Write(p); w.Write(ci); w.Write(t); }
        }
        var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw.ToArray());
        gz.Position = 0;
        return gz;
    }

    private static PostalCodes SamplePostal() => PostalCodes.Load(Spz(
        (0010001, "架空県", "見本市", "一番町"),
        (1234567, "架空県", "見本市", "北町"),
        (1234567, "架空県", "見本市", "南町"),
        (1234568, "架空県", "試験村", "")));

    [Fact]
    public void Postal_FindsOneAndManyAndNone()
    {
        var p = SamplePostal();
        Assert.Equal(4, p.Count);
        Assert.Equal(["架空県見本市一番町"], p.Find("001-0001").Select(a => a.Joined));
        Assert.Equal(["北町", "南町"], p.Find("1234567").Select(a => a.Town)); // 原来的顺序
        Assert.Equal("", Assert.Single(p.Find("〒１２３－４５６８")).Town);
        Assert.Empty(p.Find("9999999"));
        Assert.Empty(p.Find("12345"));
        Assert.Empty(p.Find(null));
    }

    [Theory]
    [InlineData("100-0001", "1000001")]
    [InlineData("〒１００－０００１", "1000001")]
    [InlineData(" 100 0001 ", "1000001")]
    [InlineData("1000001", "1000001")]
    [InlineData("100-00011", null)]
    [InlineData("100-000", null)]
    [InlineData("10O-0001", null)]
    [InlineData("", null)]
    public void Postal_Normalize(string input, string? expected) => Assert.Equal(expected, PostalCodes.Normalize(input));

    [Fact]
    public void Postal_Format() => Assert.Equal("100-0001", PostalCodes.Format("1000001"));

    [Fact]
    public void Postal_BadData_Throws()
    {
        var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true)) z.Write("NOPE...."u8);
        gz.Position = 0;
        Assert.Throws<InvalidDataException>(() => PostalCodes.Load(gz));
        // 截断的
        var good = Spz((1, "a", "b", "c")).ToArray();
        using var raw = new MemoryStream();
        using (var z = new GZipStream(new MemoryStream(good), CompressionMode.Decompress)) z.CopyTo(raw);
        var cut = new MemoryStream();
        using (var z = new GZipStream(cut, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw.ToArray().AsSpan(0, (int)raw.Length - 3));
        cut.Position = 0;
        Assert.Throws<InvalidDataException>(() => PostalCodes.Load(cut));
    }

    /// <summary>随应用分发的真数据（仓库里的 Assets/cards/postal.bin.gz，日本郵便的公开数据）能读、查得到。</summary>
    [Fact]
    public void Postal_BundledData()
    {
        var path = FindRepoFile(Path.Combine("Assets", "cards", "postal.bin.gz"));
        if (path is null) return; // 不在仓库里跑时跳过
        var p = PostalCodes.LoadFile(path);
        Assert.True(p.Count > 100_000);
        Assert.Equal("東京都千代田区千代田", Assert.Single(p.Find("100-0001")).Joined);
        Assert.Equal("東京都利島村", Assert.Single(p.Find("1000301")).Joined); // 村一円 → 町域空着
        Assert.True(p.Find("4520961").Count > 10);
    }

    private static string? FindRepoFile(string relative)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var f = Path.Combine(d.FullName, relative);
            if (File.Exists(f)) return f;
        }
        return null;
    }

    // ---------------- 地址簿 ----------------

    private static AddressEntry Fake(string family = "見本", string given = "太郎") => new()
    {
        Zip = "123-4567",
        Address1 = "架空県見本市北町1-2-3",
        Address2 = "テストハイツ101",
        Name = new AddressName { Family = family, Given = given },
        Joint = [new AddressName { Given = "花子" }],
    };

    [Fact]
    public void Book_SaveLoadRoundTrip()
    {
        var path = Path.Combine(_dir, "addresses.json");
        var t = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.FromHours(9));
        var book = new AddressBook(path, () => t);
        Assert.Null(book.Load()); // 没有文件 → 空的
        var a = book.Add(Fake());
        book.SetSender(new AddressEntry { Zip = "0010001", Address1 = "架空県見本市一番町5", Name = new() { Family = "差出", Given = "人" } });
        book.Data.PrintSender = false;
        book.SetOffset("Test Printer", 1.26, -7);
        book.Save();
        Assert.False(File.Exists(path + ".tmp"));

        var again = new AddressBook(path);
        Assert.Null(again.Load());
        var r = Assert.Single(again.Recipients);
        Assert.Equal(a.Id, r.Id);
        Assert.Equal("1234567", r.Zip); // 整理成 7 位
        Assert.Equal("花子", Assert.Single(r.Joint).Given);
        Assert.Equal("様", r.Name.Honorific);
        Assert.Equal(t, r.Created);
        Assert.Equal("差出", again.Data.Sender!.Name.Family);
        Assert.False(again.Data.PrintSender);
        var o = again.OffsetFor("Test Printer");
        Assert.Equal((1.5, -5.0), (o.XMm, o.YMm)); // 0.5 一档、±5 以内
        Assert.Equal((0.0, 0.0), (again.OffsetFor("别的").XMm, again.OffsetFor(null).YMm));
    }

    [Fact]
    public void Book_UpdateRemove()
    {
        var times = new Queue<DateTimeOffset>([DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)]);
        var book = new AddressBook(Path.Combine(_dir, "a.json"), () => times.Dequeue());
        var a = book.Add(Fake());
        var edit = a.Clone();
        edit.Address2 = "";
        edit.Joint.Add(new AddressName { Family = "", Given = "  " }); // 空的去掉
        Assert.True(book.Update(edit));
        var r = book.Find(a.Id)!;
        Assert.Equal("", r.Address2);
        Assert.Single(r.Joint);
        Assert.Equal(DateTimeOffset.UnixEpoch, r.Created);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(1), r.Modified);
        Assert.False(book.Update(new AddressEntry()));
        Assert.True(book.Remove(a.Id));
        Assert.Empty(book.Recipients);
    }

    [Fact]
    public void Book_CleanRules()
    {
        var e = AddressBook.Clean(new AddressEntry
        {
            Zip = "12-34",
            Company = " 架空商事株式会社 ",
            Joint = [new() { Given = "一" }, new() { Given = "二" }, new() { Given = "三" }, new() { Given = "四" }],
        });
        Assert.Equal("12-34", e.Zip);                 // 整理不了的原样留着
        Assert.Equal("架空商事株式会社", e.Company);
        Assert.Equal("御中", e.Name.Honorific);       // 只有公司名
        Assert.Equal(3, e.Joint.Count);               // 最多 3 人
        Assert.Equal("架空商事株式会社", e.DisplayName);
    }

    [Fact]
    public void Book_BrokenFile_RenamedAndStartsEmpty()
    {
        var path = Path.Combine(_dir, "addresses.json");
        File.WriteAllText(path, "{ \"recipients\": [ { \"name\": ");
        var book = new AddressBook(path, () => new DateTimeOffset(2026, 12, 7, 21, 30, 5, TimeSpan.Zero));
        var broken = book.Load();
        Assert.NotNull(broken);
        Assert.EndsWith("addresses.broken-20261207-213005.json", broken);
        Assert.True(File.Exists(broken));
        Assert.False(File.Exists(path));
        Assert.Empty(book.Recipients);
        // 同一秒又坏一次：不覆盖前一个
        File.WriteAllText(path, "not json");
        var broken2 = book.Load();
        Assert.NotEqual(broken, broken2);
        Assert.True(File.Exists(broken2));
    }

    [Fact]
    public void Book_DuplicateIdsInFile_Renumbered()
    {
        var path = Path.Combine(_dir, "addresses.json");
        File.WriteAllText(path, """{ "recipients": [ { "id": "x", "name": { "family": "甲" } }, { "id": "x", "name": { "family": "乙" } } ], "printOffsets": { "P": { "xMm": 99 } } }""");
        var book = new AddressBook(path);
        Assert.Null(book.Load());
        Assert.Equal(2, book.Recipients.Select(r => r.Id).Distinct().Count());
        Assert.Equal(5, book.OffsetFor("P").XMm);
    }

    [Fact]
    public void Book_DeleteAll()
    {
        var path = Path.Combine(_dir, "addresses.json");
        var book = new AddressBook(path);
        book.Add(Fake());
        book.Save();
        book.DeleteAll();
        Assert.False(File.Exists(path));
        Assert.Empty(book.Recipients);
    }

    [Theory]
    [InlineData(0.24, 0)]
    [InlineData(0.26, 0.5)]
    [InlineData(-0.25, -0.5)]
    [InlineData(-0.1, 0)]
    [InlineData(12, 5)]
    [InlineData(double.NaN, 0)]
    public void Book_ClampOffset(double mm, double expected) => Assert.Equal(expected, AddressBook.ClampOffset(mm));

    // ---------------- CSV ----------------

    [Fact]
    public void Csv_ParseQuotesCommasNewlines()
    {
        var rows = AddressCsv.Parse("a,\"b,c\",\"d\r\ne\",\"f\"\"g\"\r\n1,,3\n\"\",x\r");
        Assert.Equal(3, rows.Count);
        Assert.Equal(["a", "b,c", "d\r\ne", "f\"g"], rows[0]);
        Assert.Equal(["1", "", "3"], rows[1]);
        Assert.Equal(["", "x"], rows[2]);
    }

    [Fact]
    public void Csv_ShiftJisAndUtf8()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        const string text = "姓,名,郵便番号\r\n見本,太郎,123-4567\r\n";
        var sjis = AddressCsv.Read(Encoding.GetEncoding(932).GetBytes(text));
        Assert.Equal("Shift-JIS", sjis.EncodingName);
        Assert.Equal("見本", sjis.Rows[0][0]);
        var bom = AddressCsv.Read([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)]);
        Assert.Equal("UTF-8", bom.EncodingName);
        Assert.Equal("姓", bom.Headers[0]);
        var plain = AddressCsv.Read(Encoding.UTF8.GetBytes(text));
        Assert.Equal("UTF-8", plain.EncodingName);
        Assert.Equal("123-4567", plain.Rows[0][2]);
    }

    [Fact]
    public void Csv_GuessMapping()
    {
        var map = AddressCsv.GuessMapping(["氏名", "〒", "住所１", "住所2", "連名", "Company", "メモ", "Last_Name", "郵便番号"]);
        Assert.Equal(
            [AddressField.FullName, AddressField.Zip, AddressField.Address1, AddressField.Address2, AddressField.Joint1, AddressField.Company,
             AddressField.Ignore, AddressField.Family, AddressField.Ignore], // 第二个邮编列不要
            map);
        Assert.True(AddressCsv.HasName(map));
        Assert.False(AddressCsv.HasName(AddressCsv.GuessMapping(["住所", "メモ"])));
    }

    [Fact]
    public void Csv_ImportSplitsNamesAndSkipsEmpty()
    {
        var table = AddressCsv.Read(Encoding.UTF8.GetBytes(
            "氏名,郵便番号,都道府県,市区町村,住所,連名,連名2\r\n" +
            "見本　太郎,1234567,架空県,見本市,北町1-2,花子,試験 次郎\r\n" +
            ",1234567,,,北町3,,\r\n" +           // 没有姓名 → 跳过
            "単名,,,,,,\r\n"));
        var result = AddressCsv.Import(table, AddressCsv.GuessMapping(table.Headers));
        Assert.Equal(1, result.Skipped);
        Assert.Equal(2, result.Entries.Count);
        var a = result.Entries[0];
        Assert.Equal(("見本", "太郎"), (a.Name.Family, a.Name.Given));
        Assert.Equal("架空県見本市北町1-2", a.Address1);
        Assert.Equal("1234567", a.Zip);
        Assert.Equal(("", "花子"), (a.Joint[0].Family, a.Joint[0].Given));
        Assert.Equal(("試験", "次郎"), (a.Joint[1].Family, a.Joint[1].Given));
        Assert.Equal(("単名", ""), (result.Entries[1].Name.Family, result.Entries[1].Name.Given));
    }

    [Fact]
    public void Csv_ExportImportRoundTrip()
    {
        var a = AddressBook.Clean(Fake());
        a.Address2 = "テスト\"ハイツ\", 101";
        a.Joint.Add(new AddressName { Family = "別姓", Given = "花", Honorific = "殿" });
        var b = AddressBook.Clean(new AddressEntry { Company = "架空商事", Department = "総務部", Zip = "0010001" });
        var bytes = AddressCsv.Export([a, b]);
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        var table = AddressCsv.Read(bytes);
        var map = AddressCsv.GuessMapping(table.Headers);
        Assert.DoesNotContain(AddressField.Ignore, map); // 导出的列名都认得
        var back = AddressCsv.Import(table, map);
        Assert.Equal(0, back.Skipped);
        var x = back.Entries[0];
        Assert.Equal((a.Name.Family, a.Name.Given, a.Zip, a.Address1, a.Address2), (x.Name.Family, x.Name.Given, x.Zip, x.Address1, x.Address2));
        Assert.Equal(a.Joint.Select(j => (j.Family, j.Given, j.Honorific)), x.Joint.Select(j => (j.Family, j.Given, j.Honorific)));
        var y = back.Entries[1];
        Assert.Equal(("架空商事", "総務部", "御中", "0010001"), (y.Company, y.Department, y.Name.Honorific, y.Zip));
    }

    // ---------------- 宛名排版 ----------------

    [Theory]
    [InlineData("北町1-2-3", true, "北町一―二―三")]
    [InlineData("北町１０番地", true, "北町一〇番地")]
    [InlineData("北町1ー2", true, "北町一―二")]
    [InlineData("テストハイツ101", true, "テストハイツ一〇一")]
    [InlineData("ニュータウン-A棟 2F", true, "ニュータウン－Ａ棟　二Ｆ")] // 「ー」「-」不在数字中间时不换；半角换全角
    [InlineData("北町1-23-456", false, "北町１―23―４５６")]
    public void Layout_Vertical(string input, bool kanji, string expected) =>
        Assert.Equal(expected, AddressLayout.ToVerticalString(input, kanji));

    [Fact]
    public void Layout_TateChuYokoRuns()
    {
        var runs = AddressLayout.ToVertical("北町12-3", kanjiDigits: false);
        Assert.Equal([new VerticalRun("北町", false), new VerticalRun("12", true), new VerticalRun("―３", false)], runs);
    }

    [Fact]
    public void Layout_BreakColumns_PrefersPrefectureAndNumber()
    {
        static Func<string, bool> Max(int n) => s => s.Length <= n;
        Assert.Equal(["架空県見本市北町1-2-3"], AddressLayout.BreakColumns("架空県見本市北町1-2-3", Max(20)));
        // 番地前面分开（不在数字中间）
        Assert.Equal(["架空県見本市北町", "1-2-3"], AddressLayout.BreakColumns("架空県見本市北町1-2-3", Max(10)));
        // 都道府県后面分开
        Assert.Equal(["神奈川県", "見本郡試験町北町"], AddressLayout.BreakColumns("神奈川県見本郡試験町北町", Max(8)));
        // 没有好地方时放得下多少放多少，但不拆数字：「12345」整个放下一列
        Assert.Equal(["見本見本見本", "見本", "12345"], AddressLayout.BreakColumns("見本見本見本見本12345", Max(6)));
        Assert.Empty(AddressLayout.BreakColumns("  ", Max(5)));
        // 一个字都放不下也不会死循环
        Assert.Equal(3, AddressLayout.BreakColumns("見本市", _ => false).Count);
    }

    [Fact]
    public void Layout_ArrangeNames()
    {
        var e = AddressBook.Clean(new AddressEntry
        {
            Name = new() { Family = "見本", Given = "太郎" },
            Joint = [new() { Given = "花子" }, new() { Family = "見本", Given = "次郎", Honorific = "くん" }, new() { Family = "別姓", Given = "一" }],
            Company = "架空商事",
        });
        var n = AddressLayout.ArrangeNames(e);
        Assert.Equal(
            [new NameLine("見本", "太郎", "様", false), new NameLine("見本", "花子", "様", true), new NameLine("見本", "次郎", "くん", true), new NameLine("別姓", "一", "様", false)],
            n.People);
        Assert.Null(n.OrgHonorific);
        Assert.Equal("架空商事", n.Company);

        var org = AddressLayout.ArrangeNames(AddressBook.Clean(new AddressEntry { Company = "架空商事", Department = "総務部" }));
        Assert.Empty(org.People);
        Assert.Equal("御中", org.OrgHonorific);
    }

    [Fact]
    public void Layout_ZipDigits()
    {
        Assert.Equal("1234567", AddressLayout.ZipDigits("123-4567"));
        Assert.Null(AddressLayout.ZipDigits(""));
    }

    // ---------------- 宛名面模板 ----------------

    [Fact]
    public void Template_BundledStandardParses()
    {
        var path = FindRepoFile(Path.Combine("Assets", "cards", "address", "standard.json"));
        if (path is null) return;
        var t = AddressTemplate.Parse(File.ReadAllText(path), "standard.json");
        Assert.Equal("standard-vertical", t.Id);
        Assert.Equal(12.0, t.Zip.Top);
        Assert.Equal(7, t.Zip.X.Count);
        Assert.Equal(8.1, AddressTemplate.WidthMm - (t.Zip.X[^1] + t.Zip.Width), 3); // 最后一格离右端（日本郵便：8.0 ± 1.5）
        Assert.Equal(7, t.SenderZip.X.Count);
        Assert.True(t.Address.Rect.X >= t.Recipient.Rect.Right);         // 地址在姓名右边
        Assert.True(t.SenderName.Rect.Right <= t.SenderAddress.Rect.X + 1e-9);
    }

    [Fact]
    public void Template_ReportsAllProblems()
    {
        var ex = Assert.Throws<CardTemplateException>(() => AddressTemplate.Parse("""
            {
              "id": "bad",
              "zip": { "top": 12, "width": 5.7, "height": 8, "x": [44, 47, 58], "digitPt": 15 },
              "address": { "rect": [90, 26, 24, 96], "minPt": 18, "maxPt": 16 },
              "recipient": { "rect": [34, 30, 32] , "maxPt": 30 },
              "senderAddress": { "rect": [17, 66, 15, 58], "maxPt": 10 },
              "senderName": { "rect": [5, 66, 12, 58], "maxPt": 14 },
              "guideColor": "red"
            }
            """));
        var all = string.Join(" | ", ex.Problems);
        Assert.Contains("zip.x 须填写 7 个", all);
        Assert.Contains("重叠", all);
        Assert.Contains("缺少 senderZip", all);
        Assert.Contains("address：超出明信片范围", all);
        Assert.Contains("minPt（18）大于 maxPt（16）", all);
        Assert.Contains("recipient：rect", all);
        Assert.Contains("guideColor", all);
        Assert.Throws<CardTemplateException>(() => AddressTemplate.Parse("{ nope"));
    }

    // ---------------- 打印的摆法 ----------------

    private static double Dip(double mm) => CardPrintLayout.MmToDip(mm);

    [Fact]
    public void PrintPlace_Hagaki_ActualSizeWithOffset()
    {
        double w = Dip(100), h = Dip(148);
        // 有边距的明信片纸也不缩放（缩了邮编对不上格子）
        var p = AddressPrintLayout.Place(w, h, (Dip(3), Dip(3), Dip(94), Dip(142)));
        Assert.Equal((0.0, 0.0, w, h), (Math.Round(p.X, 6), Math.Round(p.Y, 6), p.Width, p.Height));
        Assert.True(p.ActualSize);
        Assert.False(p.CropMarks);
        Assert.False(p.Rotated);
        // 微调：往右 1.5 mm、往上 2 mm
        var q = AddressPrintLayout.Place(w, h, (0, 0, w, h), 1.5, -2);
        Assert.Equal(Dip(1.5), q.X, 6);
        Assert.Equal(Dip(-2), q.Y, 6);
    }

    [Fact]
    public void PrintPlace_HagakiLandscape_RotatesOffset()
    {
        // 横放的明信片纸：转 90°（宛名面的上边在纸的右边）；宛名面往右 = 纸往下，宛名面往下 = 纸往左
        double w = Dip(148), h = Dip(100);
        var p = AddressPrintLayout.Place(w, h, (0, 0, w, h), 1, 2);
        Assert.True(p.Rotated);
        Assert.Equal(w, p.Width, 6);
        Assert.Equal(Dip(-2), p.X, 6);
        Assert.Equal(Dip(1), p.Y, 6);
    }

    [Fact]
    public void PrintPlace_A4_CenteredGuidesNoOffset()
    {
        double w = Dip(210), h = Dip(297);
        var p = AddressPrintLayout.Place(w, h, (Dip(4), Dip(4), Dip(202), Dip(289)), 3, 3);
        Assert.True(p.ActualSize);
        Assert.True(p.CropMarks);
        Assert.Equal(Dip(100), p.Width, 6);
        Assert.Equal(Dip(55), p.X, 6);   // 正中，不加微调
        Assert.Equal(Dip(74.5), p.Y, 6);
    }

    [Fact]
    public void PrintPlace_SmallPaper_Shrinks()
    {
        double w = Dip(89), h = Dip(127); // L 判
        var p = AddressPrintLayout.Place(w, h, (0, 0, w, h));
        Assert.False(p.ActualSize);
        Assert.True(p.Width <= w + 1e-6 && p.Height <= h + 1e-6);
        Assert.Equal(100.0 / 148, p.Width / p.Height, 6);
    }
}
