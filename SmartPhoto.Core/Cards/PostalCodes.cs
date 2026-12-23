using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace SmartPhoto.Core.Cards;

/// <summary>邮编查出来的一条住所（町域可能是空的：「以下に掲載がない場合」、村一円）。</summary>
public sealed record PostalAddress(string Prefecture, string City, string Town)
{
    /// <summary>连起来填进「地址 1」：東京都千代田区千代田。</summary>
    public string Joined => Prefecture + City + Town;
}

/// <summary>
/// 邮编 → 住所（docs/design/card-address.md 第 4 节）。数据是 tools/cards/build_postal.py 从日本郵便的
/// utf_ken_all.zip 转出来的 Assets/cards/postal.bin.gz（"SPZ1"）。整个读进内存（约 70 ms），二分查找。不联网。
/// </summary>
public sealed class PostalCodes
{
    private readonly string[] _strings;
    private readonly int[] _codes;
    private readonly int[] _fields; // 每条 3 个：都道府県、市区町村、町域（字符串下标）

    private PostalCodes(string[] strings, int[] codes, int[] fields)
    {
        _strings = strings;
        _codes = codes;
        _fields = fields;
    }

    /// <summary>记录条数（一个邮编可能有几条）。</summary>
    public int Count => _codes.Length;

    /// <summary>读 postal.bin.gz。格式不对时抛 <see cref="InvalidDataException"/>。</summary>
    public static PostalCodes Load(Stream gzip)
    {
        using var gz = new GZipStream(gzip, CompressionMode.Decompress, leaveOpen: true);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        ms.Position = 0;
        using var r = new BinaryReader(ms, Encoding.UTF8);
        try
        {
            if (Encoding.ASCII.GetString(r.ReadBytes(4)) != "SPZ1") throw new InvalidDataException(L("不是邮政编码数据（SPZ1）"));
            int ns = r.ReadInt32();
            if (ns < 1 || ns > 10_000_000) throw new InvalidDataException(L("字符串数量有误"));
            var strings = new string[ns];
            for (int i = 0; i < ns; i++) strings[i] = Encoding.UTF8.GetString(r.ReadBytes(r.ReadUInt16()));
            int nr = r.ReadInt32();
            if (nr < 0 || nr > 10_000_000) throw new InvalidDataException(L("记录数量有误"));
            var codes = new int[nr];
            var fields = new int[nr * 3];
            for (int i = 0; i < nr; i++)
            {
                codes[i] = r.ReadInt32();
                for (int k = 0; k < 3; k++)
                {
                    int s = r.ReadInt32();
                    if ((uint)s >= (uint)ns) throw new InvalidDataException(L("字符串索引越界"));
                    fields[i * 3 + k] = s;
                }
                if (i > 0 && codes[i] < codes[i - 1]) throw new InvalidDataException(L("记录未按邮政编码排序"));
            }
            return new PostalCodes(strings, codes, fields);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException(L("邮政编码数据不完整"), ex);
        }
    }

    /// <summary>读文件（应用里是 AppContext.BaseDirectory/Assets/cards/postal.bin.gz）。</summary>
    public static PostalCodes LoadFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Load(fs);
    }

    /// <summary>
    /// 查邮编。<paramref name="zip"/> 可以带「〒」「-」、全角数字；不是 7 位数字或查不到时返回空列表。
    /// 几条时第一条是最常用的（原文件的顺序）。
    /// </summary>
    public IReadOnlyList<PostalAddress> Find(string? zip)
    {
        var norm = Normalize(zip);
        if (norm is null) return [];
        int code = int.Parse(norm, CultureInfo.InvariantCulture);
        int i = Array.BinarySearch(_codes, code);
        if (i < 0) return [];
        while (i > 0 && _codes[i - 1] == code) i--;
        var list = new List<PostalAddress>();
        for (; i < _codes.Length && _codes[i] == code; i++)
            list.Add(new PostalAddress(_strings[_fields[i * 3]], _strings[_fields[i * 3 + 1]], _strings[_fields[i * 3 + 2]]));
        return list;
    }

    /// <summary>
    /// 整理成 7 位数字（「〒100-0001」「１００－０００１」「100 0001」→ "1000001"）；数字不是正好 7 位、或夹着别的字时返回 null。
    /// </summary>
    public static string? Normalize(string? zip)
    {
        if (string.IsNullOrWhiteSpace(zip)) return null;
        var sb = new StringBuilder(7);
        foreach (var ch in zip.Normalize(NormalizationForm.FormKC))
        {
            if (ch is >= '0' and <= '9') sb.Append(ch);
            else if (ch is '〒' or '-' or ' ' or '‐' or '−' or '–' or '—' or 'ー' or '―') continue;
            else return null;
        }
        return sb.Length == 7 ? sb.ToString() : null;
    }

    /// <summary>显示用：「100-0001」。不是 7 位数字时原样返回。</summary>
    public static string Format(string? zip)
    {
        var n = Normalize(zip);
        return n is null ? zip ?? "" : n[..3] + "-" + n[3..];
    }
}
