using System;
using System.IO;

namespace SmartPhoto.Import;

/// <summary>
/// 导入相关的诊断日志（LocalState\import.log）：设备插拔、开始 / 结束 / 失败读取、标记断开。
/// 手机连接的问题很难在开发机上复现，出问题时让用户发这个文件。超过 1 MB 时清空重写。
/// </summary>
internal static class ImportLog
{
    private static readonly object s_lock = new();
    private static string? s_path;

    private static string PathOf()
    {
        if (s_path is not null) return s_path;
        string dir;
        try { dir = App.GetDataDirectory(); }
        catch (Exception) { dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartPhoto"); }
        return s_path = System.IO.Path.Combine(dir, "import.log");
    }

    public static string FilePath => PathOf();

    public static void Write(string message)
    {
        try
        {
            lock (s_lock)
            {
                var path = PathOf();
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 1 << 20) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}\n");
            }
        }
        catch (Exception) { }
    }

    public static string Describe(Exception ex) => $"{ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message.Trim()}";
}
