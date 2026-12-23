using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SmartPhoto.Platform;

/// <summary>
/// 把文件移到 Windows 回收站（「最近删除」到期或「立即删除」时用）。
/// 只处理本地固定磁盘上的文件：U 盘、网络位置一般没有回收站，SHFileOperation 会直接永久删除，
/// 这种情况宁可不删，留在「最近删除」里。
/// </summary>
internal static class RecycleBin
{
    public enum Result { Recycled, Missing, Unsupported, Failed }

    public static Result Send(string path)
    {
        if (!File.Exists(path)) return Result.Missing;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
                || new DriveInfo(root).DriveType != DriveType.Fixed)
                return Result.Unsupported;
        }
        catch (Exception)
        {
            return Result.Unsupported;
        }

        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",   // 以两个 \0 结尾的路径列表
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        int hr = SHFileOperation(ref op);
        if (hr != 0 || op.fAnyOperationsAborted) return Result.Failed;
        return File.Exists(path) ? Result.Failed : Result.Recycled;
    }

    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);
}
