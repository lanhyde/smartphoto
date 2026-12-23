using System;
using System.IO;
using Windows.Storage;

namespace SmartPhoto.Platform;

/// <summary>
/// 分享、拖出时临时导出的文件放在 LocalCache\&lt;kind&gt;\&lt;时间&gt;\ 下；每次新建时顺便清掉一天前的。
/// </summary>
internal static class TempExports
{
    private static readonly TimeSpan s_keep = TimeSpan.FromDays(1);

    /// <param name="kind">「share」「drag」「cutout」（抠出来的图拷贝、拖出时的临时 PNG）。</param>
    public static string NewFolder(string kind)
    {
        var root = Root(kind);
        try
        {
            if (Directory.Exists(root))
                foreach (var dir in Directory.GetDirectories(root))
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) > s_keep)
                        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        var folder = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>所有临时导出的根文件夹（私密相册移进照片后，从这里删掉它的临时文件）。</summary>
    public static string[] AllRoots() => [Root("share"), Root("drag"), Root("cutout")];

    private static string Root(string kind)
    {
        string dir;
        try { dir = ApplicationData.Current.LocalCacheFolder.Path; }
        catch (Exception) { dir = Path.Combine(Path.GetTempPath(), "SmartPhoto"); }
        return Path.Combine(dir, kind);
    }
}
