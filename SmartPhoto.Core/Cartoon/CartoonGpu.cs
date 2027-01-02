using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Cartoon;

/// <summary>Windows（DXGI）报告的显卡。</summary>
/// <param name="DedicatedBytes">专用显存。核显一般很小。</param>
public sealed record GpuAdapter(string Name, long DedicatedBytes);

/// <summary>sd-cli --list-devices 列出的 Vulkan 显卡。</summary>
/// <param name="Id">给 --backend 用，例如 Vulkan0。</param>
/// <param name="Integrated">和处理器共用内存（核显）。</param>
public sealed record VulkanDevice(string Id, string Name, bool Integrated);

public enum CartoonSupport { Ok, NoDiscreteGpu, NotEnoughVideoMemory, NotEnoughMemory }

/// <summary>
/// 这台电脑能不能卡通化，用哪块显卡（docs/design/cartoon-generative.md 第 5 节）：独立显卡、显存 6 GB 以上、内存 16 GB 以上。
/// </summary>
/// <param name="Device">选中的显卡；<see cref="CartoonSupport.NoDiscreteGpu"/> 时为 null。</param>
public sealed partial record CartoonGpu(CartoonSupport Support, VulkanDevice? Device, long VideoMemory)
{
    /// <summary>「6 GB」的显卡、「16 GB」的内存，系统报告的都会少一些，所以门槛放低一点。</summary>
    public const long MinVideoMemory = 5632L << 20;
    public const long MinMemory = 13824L << 20;

    /// <summary>
    /// 读 --list-devices 的输出（标准输出和标准错误合在一起，顺序不限）。没有 vulkan-1.dll、程序启动不了时传空的。
    /// </summary>
    public static IReadOnlyList<VulkanDevice> ParseDevices(IEnumerable<string> lines)
    {
        var found = new List<(string Id, string Name)>();
        var integrated = new HashSet<string>();
        foreach (var line in lines)
        {
            if (DeviceLine().Match(line) is { Success: true } d) found.Add((d.Groups[1].Value, d.Groups[2].Value.Trim()));
            else if (DetailLine().Match(line) is { Success: true } u && u.Groups[2].Value == "1") integrated.Add("Vulkan" + u.Groups[1].Value);
        }
        return [.. found.Select(f => new VulkanDevice(f.Id, f.Name, integrated.Contains(f.Id)))];
    }

    /// <param name="totalMemory">物理内存。</param>
    public static CartoonGpu Check(IReadOnlyList<VulkanDevice> devices, IReadOnlyList<GpuAdapter> adapters, long totalMemory)
    {
        var discrete = devices.Where(d => !d.Integrated).Select(d => (Device: d, Memory: MemoryOf(d))).ToList();
        if (discrete.Count == 0) return new(CartoonSupport.NoDiscreteGpu, null, 0);
        var (best, memory) = discrete.MaxBy(d => d.Memory);   // 一样大时取第一块
        return new(memory < MinVideoMemory ? CartoonSupport.NotEnoughVideoMemory
            : totalMemory < MinMemory ? CartoonSupport.NotEnoughMemory : CartoonSupport.Ok, best, memory);

        // 两边的名字一般一样。对不上、但独立显卡只有一块时，就是没被认领的里面显存最大的那块
        long MemoryOf(VulkanDevice d)
        {
            var same = adapters.Where(a => Plain(a.Name) == Plain(d.Name)).ToList();
            if (same.Count == 0 && devices.Count(x => !x.Integrated) == 1)
                same = adapters.Where(a => !devices.Any(x => Plain(x.Name) == Plain(a.Name))).ToList();
            return same.Count == 0 ? 0 : same.Max(a => a.DedicatedBytes);
        }
    }

    private static string Plain(string name) =>
        string.Concat(name.Replace("(R)", "", StringComparison.OrdinalIgnoreCase).Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Where(char.IsLetterOrDigit)).ToUpperInvariant();

    [GeneratedRegex(@"^(Vulkan\d+)\t(.+)$")]
    private static partial Regex DeviceLine();

    [GeneratedRegex(@"^ggml_vulkan: (\d+) = .*\| uma: (\d)")]
    private static partial Regex DetailLine();
}
