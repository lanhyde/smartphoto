namespace SmartPhoto.Core.Vault;

/// <summary>私密相册里的一项：照片（或视频）和它的搭档（RAW+JPEG 的 RAW）。</summary>
public sealed record VaultEntry(VaultItem Main, IReadOnlyList<VaultItem> Companions)
{
    public bool HasRaw => Companions.Any(c => SupportedFormats.IsRaw(c.Format));

    /// <summary>移出 / 永久删除时要一起处理的全部。</summary>
    public IReadOnlyList<VaultItem> All => [Main, .. Companions];
}

/// <summary>
/// 把保险库里的项目合成界面上的一项（docs/design/private-album.md 第二轮记录）：RAW+JPEG 的 RAW 在保险库里是单独一项
/// （这样 RAW 也加密了），但界面上和 JPEG 合成一项，和图库里一样只显示一次。
/// 新移进来的 RAW 记着 <see cref="VaultItem.CompanionOf"/>；以前移进来的没有，按「同一个文件夹、同名、一个是 RAW」认（和扫描配对的规则一样）。
/// </summary>
public static class VaultGroups
{
    /// <param name="items">保险库的项目，顺序保留（<see cref="PhotoVault.Items"/> 按拍摄时间新的在前）。</param>
    public static IReadOnlyList<VaultEntry> Group(IReadOnlyList<VaultItem> items)
    {
        var byId = new Dictionary<string, VaultItem>(StringComparer.Ordinal);
        foreach (var i in items) byId[i.Id] = i;

        var mainOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var i in items)
            if (i.CompanionOf is { } m && m != i.Id && byId.TryGetValue(m, out var main) && main.CompanionOf is null)
                mainOf[i.Id] = m;

        // 以前的保险库：同一个文件夹、同名的照片（不是 RAW、不是视频）
        var mains = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in items)
            if (i.CompanionOf is null && !i.IsVideo && !SupportedFormats.IsRaw(i.Format) && Key(i) is { } k)
                mains.TryAdd(k, i.Id);
        foreach (var i in items)
            if (!mainOf.ContainsKey(i.Id) && i.CompanionOf is null && SupportedFormats.IsRaw(i.Format)
                && Key(i) is { } k && mains.TryGetValue(k, out var m))
                mainOf[i.Id] = m;

        var companions = new Dictionary<string, List<VaultItem>>(StringComparer.Ordinal);
        foreach (var i in items)
            if (mainOf.TryGetValue(i.Id, out var m))
                (companions.TryGetValue(m, out var list) ? list : companions[m] = []).Add(i);

        var result = new List<VaultEntry>(items.Count);
        foreach (var i in items)
            if (!mainOf.ContainsKey(i.Id))
                result.Add(new VaultEntry(i, companions.TryGetValue(i.Id, out var c) ? c : []));
        return result;
    }

    /// <summary>原来的文件夹 + 不带扩展名的文件名。</summary>
    private static string? Key(VaultItem i) =>
        i.OriginalPath is { Length: > 0 } p && Path.GetDirectoryName(p) is { } dir
            ? Path.Combine(dir, Path.GetFileNameWithoutExtension(p)) : null;
}
