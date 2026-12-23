namespace SmartPhoto.Core.Timeline;

/// <summary>
/// 看图模式（双击文件打开）用的照片列表：同一文件夹里所有支持的文件，按文件名自然排序
/// （和资源管理器一样，IMG_2 在 IMG_10 前面）。
///
/// 在图库里的文件直接用库里的那条（有 id，能收藏、能保存编辑）；不在库里的给一个负数 id，
/// 尺寸未知（查看器按解码结果排版），日期先用文件修改时间。
/// 所有条目的 FolderIndex 都指向这个文件夹自己，RelativePath 只是文件名。
/// </summary>
public static class FolderView
{
    /// <summary>不在图库里的文件：id 都是负数。</summary>
    public static bool IsLoose(in TimelinePhoto p) => p.Id < 0;

    /// <param name="filePath">被打开的文件。</param>
    /// <param name="library">图库快照（还没载入时传 <see cref="TimelineIndex.Empty"/>）。</param>
    /// <returns>列表和被打开文件在其中的位置。文件本身不受支持或读不了文件夹时，列表里只有它自己（或为空）。</returns>
    public static (TimelineIndex Index, int Start) Build(string filePath, TimelineIndex library)
    {
        var full = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(full) ?? "";
        var openedName = Path.GetFileName(full);

        List<FileInfo> files;
        try
        {
            files = new DirectoryInfo(dir).EnumerateFiles()
                .Where(f => SupportedFormats.TryGetFormat(f.Name, out _)
                            && (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .ToList();
        }
        catch (Exception)
        {
            files = [];
        }
        // 文件夹读不了，或者被打开的文件被过滤掉了（隐藏文件）：至少能看它自己
        if (!files.Any(f => string.Equals(f.Name, openedName, StringComparison.OrdinalIgnoreCase)))
        {
            var self = new FileInfo(full);
            if (self.Exists && SupportedFormats.TryGetFormat(self.Name, out _)) files.Add(self);
        }
        files.Sort((a, b) => NaturalComparer.Instance.Compare(a.Name, b.Name));

        var inLibrary = LibraryPhotosIn(dir, library);
        var folder = new LibraryFolder(-1, dir, DateTime.MinValue, null);
        var photos = new List<TimelinePhoto>(files.Count);
        int start = 0;
        foreach (var f in files)
        {
            if (string.Equals(f.Name, openedName, StringComparison.OrdinalIgnoreCase)) start = photos.Count;
            if (inLibrary.TryGetValue(f.Name, out var known)
                && known.FileSize == f.Length && known.MTimeTicks == f.LastWriteTimeUtc.Ticks)
            {
                photos.Add(known with { FolderIndex = 0, RelativePath = f.Name });
                continue;
            }
            SupportedFormats.TryGetFormat(f.Name, out var format);
            photos.Add(new TimelinePhoto(
                Id: -(photos.Count + 1),
                FolderIndex: 0,
                RelativePath: f.Name,
                FileSize: f.Length,
                MTimeTicks: f.LastWriteTimeUtc.Ticks,
                TakenAtTicks: DateTime.SpecifyKind(f.LastWriteTime, DateTimeKind.Unspecified).Ticks,
                Width: 0,
                Height: 0,
                Orientation: 1,
                MediaType: SupportedFormats.IsVideo(format) ? MediaType.Video : MediaType.Photo));
        }
        return (TimelineIndex.FromPhotos([folder], photos, library.PlaceNames), start);
    }

    /// <summary>图库里正好在 <paramref name="dir"/> 这一层的照片，按文件名。</summary>
    private static Dictionary<string, TimelinePhoto> LibraryPhotosIn(string dir, TimelineIndex library)
    {
        var result = new Dictionary<string, TimelinePhoto>(StringComparer.OrdinalIgnoreCase);
        var target = Path.TrimEndingDirectorySeparator(dir);
        for (int fi = 0; fi < library.Folders.Count; fi++)
        {
            var root = Path.TrimEndingDirectorySeparator(library.Folders[fi].Path);
            string prefix;   // dir 相对这个图库文件夹的路径（"" 表示就是根目录）
            if (string.Equals(root, target, StringComparison.OrdinalIgnoreCase)) prefix = "";
            else if (target.Length > root.Length + 1
                     && target.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                     && target[root.Length] is '\\' or '/')
                prefix = target[(root.Length + 1)..];
            else continue;

            foreach (var p in library.Photos)
            {
                if (p.FolderIndex != fi) continue;
                var parent = Path.GetDirectoryName(p.RelativePath) ?? "";
                if (string.Equals(parent, prefix, StringComparison.OrdinalIgnoreCase))
                    result[Path.GetFileName(p.RelativePath)] = p;
            }
        }
        return result;
    }
}

/// <summary>文件名自然排序：数字按数值比较（IMG_2 &lt; IMG_10），其余不分大小写。</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static NaturalComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                int si = i, sj = j;
                while (si < x.Length && x[si] == '0') si++;
                while (sj < y.Length && y[sj] == '0') sj++;
                int ei = si, ej = sj;
                while (ei < x.Length && char.IsAsciiDigit(x[ei])) ei++;
                while (ej < y.Length && char.IsAsciiDigit(y[ej])) ej++;
                // 去掉前导零后：位数多的大；位数一样逐位比
                int c = (ei - si).CompareTo(ej - sj);
                if (c == 0) c = string.CompareOrdinal(x, si, y, sj, ei - si);
                if (c != 0) return c;
                // 数值相等：前导零少的在前（1 < 01）
                c = (ei - i).CompareTo(ej - j);
                if (c != 0) return c;
                i = ei;
                j = ej;
                continue;
            }
            int d = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
            if (d != 0) return d;
            i++;
            j++;
        }
        int r = (x.Length - i).CompareTo(y.Length - j);
        return r != 0 ? r : string.CompareOrdinal(x, y);
    }
}
