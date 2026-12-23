using System.Globalization;
using System.Text;
using SmartPhoto.Core.Editing;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>LUT 滤镜（docs/design/lut-histogram.md 2.1）：.cube、LUT 库、配方里的「lut:」。</summary>
public sealed class LutTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    /// <summary>一个 size³ 的 LUT：f(r, g, b) 生成每个格点（R 变化最快）。</summary>
    private static string Cube(int size, Func<float, float, float, (float, float, float)> f, string header = "", string newline = "\n")
    {
        var sb = new StringBuilder(header);
        sb.Append("LUT_3D_SIZE ").Append(size).Append(newline);
        for (int b = 0; b < size; b++)
            for (int g = 0; g < size; g++)
                for (int r = 0; r < size; r++)
                {
                    var (x, y, z) = f(r / (size - 1f), g / (size - 1f), b / (size - 1f));
                    sb.Append(string.Create(CultureInfo.InvariantCulture, $"{x:0.######} {y:0.######} {z:0.######}")).Append(newline);
                }
        return sb.ToString();
    }

    private static readonly Func<float, float, float, (float, float, float)> Invert = (r, g, b) => (1 - r, 1 - g, 1 - b);

    [Fact]
    public void Parse_StandardFile()
    {
        var lut = CubeLut.Parse(Cube(3, Invert, "# made by hand\nTITLE \"Invert\"\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1\n\n"));
        Assert.Equal("Invert", lut.Title);
        Assert.Equal(3, lut.Size);
        Assert.Equal(27 * 3, lut.Data.Length);
        Assert.Equal([1f, 1f, 1f], lut.Data[..3]);        // (0,0,0) → 白
        Assert.Equal([0.5f, 1f, 1f], lut.Data[3..6]);     // R 变化最快：第二个格点是 r = 0.5
        Assert.Equal([0f, 0f, 0f], lut.Data[^3..]);
    }

    [Fact]
    public void Parse_ClampsOutOfRangeValues()
    {
        var lut = CubeLut.Parse(Cube(2, (r, g, b) => (r * 2 - 0.5f, g, b)));
        Assert.All(lut.Data, v => Assert.InRange(v, 0f, 1f));
    }

    [Theory]
    [InlineData("LUT_1D_SIZE 1024\n0 0 0\n", "1D")]
    [InlineData("TITLE \"x\"\n", "LUT_3D_SIZE")]
    [InlineData("LUT_3D_SIZE 1\n0 0 0\n", "大小")]
    [InlineData("LUT_3D_SIZE 99\n", "大小")]
    [InlineData("LUT_3D_SIZE 2\n0 0 0\n", "数据数量")]
    [InlineData("LUT_3D_SIZE 2\n0 0\n", "三个数")]
    [InlineData("LUT_3D_SIZE 2\nDOMAIN_MAX 4 4 4\n", "定义域")]
    [InlineData("LUT_3D_SIZE 2\n0 0 x\n", "数字")]
    public void Parse_RejectsWhatItCannotUse(string text, string messagePart) =>
        Assert.Contains(messagePart, Assert.Throws<FormatException>(() => CubeLut.Parse(text)).Message);

    [Fact]
    public void Id_DependsOnlyOnData()
    {
        var a = CubeLut.Parse(Cube(4, Invert, "TITLE \"A\"\n"));
        var b = CubeLut.Parse(Cube(4, Invert, "# other comment\nTITLE \"B\"\n", newline: "\r\n"));
        var c = CubeLut.Parse(Cube(4, (r, g, b) => (r, g, b)));
        Assert.Equal(a.ComputeId(), b.ComputeId());
        Assert.NotEqual(a.ComputeId(), c.ComputeId());
        Assert.Matches("^[0-9a-f]{12}$", a.ComputeId());
    }

    [Fact]
    public void Library_ImportListLoadDelete()
    {
        var lib = new LutLibrary(_dir.File("luts"));
        Assert.Empty(lib.List());

        var src = _dir.Write("Teal Orange.cube", Encoding.UTF8.GetBytes(Cube(5, Invert)));
        var e = lib.Import(src);
        Assert.Equal("Teal Orange", e.Name);                     // 没有 TITLE：用文件名
        Assert.Equal("lut:" + e.Id, e.FilterName);
        File.Delete(src);                                         // 原文件不用留着
        Assert.Equal(e, lib.Import(_dir.Write("again.cube", Encoding.UTF8.GetBytes(Cube(5, Invert, "TITLE \"Other\"\n")))));   // 同一个 LUT：同一个 id，名字不变

        var listed = Assert.Single(lib.List());
        Assert.Equal(e.Id, listed.Id);
        Assert.Equal("Teal Orange", listed.Name);
        var loaded = lib.Load(e.Id)!;
        Assert.Equal(5, loaded.Size);
        Assert.Equal(e.Id, loaded.ComputeId());                   // 规范化存的文件 id 不变

        lib.Delete(e.Id);
        Assert.Empty(lib.List());
        Assert.Null(lib.Load(e.Id));
    }

    [Fact]
    public void Library_ImportRejectsBadFiles()
    {
        var lib = new LutLibrary(_dir.File("luts"));
        Assert.Throws<FormatException>(() => lib.Import(_dir.Write("bad.cube", "LUT_1D_SIZE 4\n"u8.ToArray())));
        Assert.Empty(lib.List());
    }

    [Fact]
    public void Recipe_LutNames()
    {
        Assert.True(Filters.IsKnown("lut:0123456789ab"));
        Assert.False(Filters.IsKnown("lut:0123456789AB"));        // 只认小写
        Assert.False(Filters.IsKnown("lut:123"));
        Assert.False(Filters.IsKnown("lut:../../evil"));
        Assert.Equal("0123456789ab", Filters.LutId("lut:0123456789ab"));
        Assert.Null(Filters.LutId("vivid"));

        var lut = new FilterSettings { Name = "lut:0123456789ab", Intensity = 0.6 };
        Assert.Equal(lut, lut.Normalized());                     // 不会被当作不认识的滤镜丢掉
        Assert.True(lut.IsLut);
    }

    [Fact]
    public void Recipe_WritesVersion2OnlyWithLut()
    {
        var plain = new EditRecipe { Filter = new FilterSettings { Name = "vivid" } };
        var withLut = new EditRecipe { Filter = new FilterSettings { Name = "lut:0123456789ab", Intensity = 0.5 } };
        Assert.StartsWith("{\"v\":1", EditRecipeJson.Serialize(plain));   // 已有的配方哈希不变
        Assert.StartsWith("{\"v\":2", EditRecipeJson.Serialize(withLut));
        Assert.Equal(withLut.Normalized(), EditRecipeJson.Parse(EditRecipeJson.Serialize(withLut)));
        Assert.Throws<NotSupportedException>(() => EditRecipeJson.Parse("{\"v\":9}"));
    }
}
