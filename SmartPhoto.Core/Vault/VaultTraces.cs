using System.Text;
using SmartPhoto.Core.Thumbnails;

namespace SmartPhoto.Core.Vault;

/// <summary>
/// 移进私密相册之后，清掉数据库以外留下的痕迹（docs/design/private-album.md 3.3）。
/// 数据库里的记录由 <see cref="VaultMover"/> 删；这里是缩略图缓存、临时导出文件、日志。
/// 都是尽力而为：删不掉、读不了的跳过。
/// </summary>
public static class VaultTraces
{
    /// <summary>日志里替换路径用的字。</summary>
    public const string Placeholder = "（私密相册里的照片）";

    /// <summary>
    /// 缩略图缓存：按文件名里的版本戳（大小 + 修改时间）找，不管 id。这样能找到这张照片以前的 id 留下的
    /// （改过名、挪过文件夹、重新扫描过），也能找到移的时候后台正好生成的。别的照片碰巧同戳的概率可以不计；真删了也只是重新生成。
    /// <paramref name="keepId"/>：图库里还看得到的照片（别的文件夹里一模一样的副本：大小、修改时间都一样）的缩略图留着。
    /// 返回删掉的个数。
    /// </summary>
    public static int SweepThumbnails(string? cacheDir, IEnumerable<MovedFile> moved, Func<long, bool>? keepId = null)
    {
        if (cacheDir is null || !Directory.Exists(cacheDir)) return 0;
        var stamps = moved.Select(m => $"_{ThumbnailService.CacheStamp(m.Size, m.MTimeTicks):x16}_").ToHashSet(StringComparer.Ordinal);
        if (stamps.Count == 0) return 0;
        int n = 0;
        foreach (var file in SafeEnumerate(cacheDir, "*.jpg"))
        {
            var name = Path.GetFileName(file);
            int first = name.IndexOf('_');
            if (first < 0) continue;
            int second = name.IndexOf('_', first + 1);
            if (second < 0 || !stamps.Contains(name.Substring(first, second - first + 1))) continue;
            if (keepId is not null && long.TryParse(name.AsSpan(0, first), out var id) && keepId(id)) continue;
            if (TryDelete(file)) n++;
        }
        return n;
    }

    /// <summary>分享、拖出的临时文件（名字以原文件名开头，见 ExportNaming）：删掉。返回删掉的个数。</summary>
    public static int SweepTempExports(IEnumerable<string> roots, IEnumerable<MovedFile> moved)
    {
        var stems = moved.Select(m => Path.GetFileNameWithoutExtension(m.Path)).Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (stems.Count == 0) return 0;
        int n = 0;
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var file in SafeEnumerate(root, "*"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                // 「IMG_1」只匹配「IMG_1」「IMG_1 (2)」「IMG_1_导出」这类，不匹配「IMG_10」
                if (!stems.Any(s => name.Equals(s, StringComparison.OrdinalIgnoreCase)
                                    || (name.StartsWith(s, StringComparison.OrdinalIgnoreCase) && !char.IsAsciiLetterOrDigit(name[s.Length]))))
                    continue;
                if (TryDelete(file)) n++;
            }
        }
        return n;
    }

    /// <summary>日志里出现的完整路径换成 <see cref="Placeholder"/>（不区分大小写）。返回改过的文件个数。</summary>
    public static int ScrubLogs(IEnumerable<string> logFiles, IEnumerable<string> paths)
    {
        var list = paths.Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p => p.Length).ToList();   // 长的先换：「a.jpg.smartphoto.json」里也有「a.jpg」
        if (list.Count == 0) return 0;
        int changed = 0;
        foreach (var log in logFiles)
        {
            try
            {
                if (!File.Exists(log)) continue;
                var text = File.ReadAllText(log, Encoding.UTF8);
                bool any = false;
                foreach (var p in list)
                {
                    if (text.IndexOf(p, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    text = ReplaceIgnoreCase(text, p, Placeholder);
                    any = true;
                }
                if (!any) continue;
                // 先写临时文件再替换：中途失败不会把日志弄坏
                var tmp = log + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                File.Move(tmp, log, overwrite: true);
                changed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return changed;
    }

    private static string ReplaceIgnoreCase(string text, string find, string with)
    {
        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (true)
        {
            int j = text.IndexOf(find, i, StringComparison.OrdinalIgnoreCase);
            if (j < 0) break;
            sb.Append(text, i, j - i).Append(with);
            i = j + find.Length;
        }
        return sb.Append(text, i, text.Length - i).ToString();
    }

    private static IEnumerable<string> SafeEnumerate(string root, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(root, pattern, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
