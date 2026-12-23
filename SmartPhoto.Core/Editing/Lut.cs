using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SmartPhoto.Core.Editing;

/// <summary>
/// 一个 3D LUT（docs/design/lut-histogram.md 2.1）：Size³ 个格点，每个是 0–1 的 RGB。
/// <see cref="Data"/> 按 .cube 的顺序：R 变化最快，然后 G，然后 B；每个格点 3 个 float。
/// </summary>
public sealed class CubeLut
{
    public const int MinSize = 2;
    public const int MaxSize = 65;

    public string? Title { get; }
    public int Size { get; }
    public float[] Data { get; }

    private CubeLut(string? title, int size, float[] data)
    {
        Title = title;
        Size = size;
        Data = data;
    }

    /// <summary>读 .cube 文本。不认识或不支持时抛 <see cref="FormatException"/>（消息是给用户看的）。</summary>
    public static CubeLut Parse(string text)
    {
        string? title = null;
        int size = 0;
        var values = new List<float>();
        int lineNo = 0;
        foreach (var raw in text.Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;

            if (char.IsLetter(line[0]))
            {
                var key = line.Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
                var arg = key.Length > 1 ? key[1].Trim() : "";
                switch (key[0].ToUpperInvariant())
                {
                    case "TITLE":
                        title = arg.Trim('"');
                        break;
                    case "LUT_3D_SIZE":
                        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out size) || size < MinSize || size > MaxSize)
                            throw new FormatException(L($"不支持的 LUT 大小：{arg}（支持 {MinSize}–{MaxSize}）"));
                        break;
                    case "LUT_1D_SIZE":
                        throw new FormatException(L("此文件为 1D LUT，仅支持 3D LUT（LUT_3D_SIZE）"));
                    case "DOMAIN_MIN":
                        if (!IsTriple(arg, 0)) throw new FormatException(L($"仅支持 0–1 的定义域（DOMAIN_MIN {arg}）"));
                        break;
                    case "DOMAIN_MAX":
                        if (!IsTriple(arg, 1)) throw new FormatException(L($"仅支持 0–1 的定义域（DOMAIN_MAX {arg}）"));
                        break;
                    default:
                        break;   // 别的关键字（LUT_3D_INPUT_RANGE 之类）不管
                }
                continue;
            }

            var parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
                throw new FormatException(L($"第 {lineNo} 行不是三个数值：{line}"));
            foreach (var p in parts)
            {
                if (!float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || float.IsNaN(v))
                    throw new FormatException(L($"第 {lineNo} 行包含非数字的值：{p}"));
                values.Add(Math.Clamp(v, 0f, 1f));
            }
        }
        if (size == 0) throw new FormatException(L("不是 3D LUT：缺少 LUT_3D_SIZE"));
        int expected = size * size * size * 3;
        if (values.Count != expected)
            throw new FormatException(L($"数据数量不正确：LUT_3D_SIZE {size} 需要 {size * size * size} 行，实际为 {values.Count / 3} 行"));
        return new CubeLut(string.IsNullOrWhiteSpace(title) ? null : title, size, values.ToArray());
    }

    private static bool IsTriple(string arg, float expected)
    {
        var parts = arg.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 && parts.All(p =>
            float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && Math.Abs(v - expected) < 1e-6);
    }

    /// <summary>
    /// id：数据（大小 + 每个值四舍五入到 6 位小数）的 SHA-256 前 6 字节（12 位十六进制）。
    /// 只看数据，不看标题、注释、换行符：同一个 LUT 从哪里导入都是同一个 id。
    /// </summary>
    public string ComputeId()
    {
        var sb = new StringBuilder(Data.Length * 9);
        sb.Append(Size).Append('|');
        foreach (var v in Data) sb.Append(v.ToString("F6", CultureInfo.InvariantCulture)).Append(',');
        Span<byte> h = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes(sb.ToString()), h);
        return Convert.ToHexStringLower(h[..6]);
    }
}

/// <summary>LUT 库里的一个（docs/design/lut-histogram.md 2.1）。<see cref="Name"/> 是 TITLE，没有就用导入时的文件名。</summary>
public sealed record LutEntry(string Id, string Name, string Path)
{
    public string FilterName => Filters.LutName(Id);
}

/// <summary>
/// SmartPhoto 自己的 LUT 库：<c>LocalState\luts\&lt;id&gt;.cube</c>。导入时复制进来（原文件不用留着），
/// 文件第一行写「TITLE」，没有标题时用导入时的文件名。
/// </summary>
public sealed class LutLibrary(string folder)
{
    public string Folder { get; } = folder;

    public string PathOf(string id) => System.IO.Path.Combine(Folder, id + ".cube");

    /// <summary>库里的 LUT，按名字排。读不了的文件跳过。</summary>
    public IReadOnlyList<LutEntry> List()
    {
        if (!Directory.Exists(Folder)) return [];
        var list = new List<LutEntry>();
        foreach (var path in Directory.EnumerateFiles(Folder, "*.cube"))
        {
            var id = System.IO.Path.GetFileNameWithoutExtension(path);
            if (!Filters.IsLut(Filters.LutName(id))) continue;
            list.Add(new LutEntry(id, ReadTitle(path) ?? id, path));
        }
        return list.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>导入一个 .cube（不认识时抛 <see cref="FormatException"/>）。同一个 LUT 导两次是同一个 id，只留一份。</summary>
    public LutEntry Import(string sourcePath)
    {
        var lut = CubeLut.Parse(File.ReadAllText(sourcePath));
        var id = lut.ComputeId();
        var name = lut.Title ?? System.IO.Path.GetFileNameWithoutExtension(sourcePath);
        Directory.CreateDirectory(Folder);
        var dest = PathOf(id);
        if (!File.Exists(dest))
        {
            // 规范化后再存：第一行是标题，后面是数据
            var sb = new StringBuilder();
            sb.Append("TITLE \"").Append(name.Replace("\"", "'")).Append("\"\n");
            sb.Append("LUT_3D_SIZE ").Append(lut.Size).Append('\n');
            for (int i = 0; i < lut.Data.Length; i += 3)
                sb.Append(Fmt(lut.Data[i])).Append(' ').Append(Fmt(lut.Data[i + 1])).Append(' ').Append(Fmt(lut.Data[i + 2])).Append('\n');
            var tmp = dest + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            File.Move(tmp, dest, overwrite: true);
        }
        return new LutEntry(id, ReadTitle(dest) ?? name, dest);
    }

    public void Delete(string id)
    {
        var path = PathOf(id);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>读一个 LUT；不在或读不了时 null。</summary>
    public CubeLut? Load(string id)
    {
        try { return CubeLut.Parse(File.ReadAllText(PathOf(id))); }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException) { return null; }
    }

    private static string? ReadTitle(string path)
    {
        try
        {
            foreach (var line in File.ReadLines(path).Take(20))
            {
                var t = line.Trim();
                if (t.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase))
                    return t[5..].Trim().Trim('"') is { Length: > 0 } title ? title : null;
            }
        }
        catch (IOException) { }
        return null;
    }

    private static string Fmt(float v) => v.ToString("0.######", CultureInfo.InvariantCulture);
}
