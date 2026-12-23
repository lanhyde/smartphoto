using System;
using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Cutout;

namespace SmartPhoto.Imaging;

/// <summary>
/// 抠出来的图放进剪贴板（docs/design/subject-cutout.md 第 6 节）：同时放「PNG」（透明，Office、浏览器、聊天软件读这个）、
/// 带透明度的 CF_DIBV5（老一点的程序）、CF_HDROP（贴到文件夹里是一个 PNG 文件）。
/// 直接用 Win32 剪贴板：WinRT 的 DataPackage 放不了 CF_DIBV5。临时文件放在临时导出文件夹（一天后删、私密相册移进时按名字删）。
/// </summary>
internal static class CutoutClipboard
{
    private const uint CF_DIBV5 = 17, CF_HDROP = 15;
    private const uint GMEM_MOVEABLE = 0x0002;

    private static string? s_lastFile;

    /// <summary>拷贝。<paramref name="sourcePath"/> 用来起临时文件的名字。剪贴板被别的程序占着时重试几次，还不行抛 <see cref="Win32Exception"/>。</summary>
    public static async Task CopyAsync(CutoutBitmap bitmap, string sourcePath)
    {
        // 拷贝要快：PNG 用快的压缩（文件大一点），只压一遍，剪贴板和临时文件用同一份
        var (png, dib) = await Task.Run(() => (CutoutEncoding.Png(bitmap, CompressionLevel.Fastest), CutoutEncoding.DibV5(bitmap)));
        var file = await CutoutService.WriteTempPngAsync(png, sourcePath, "cutout");
        var drop = CutoutEncoding.DropFiles([file]);
        // 上次拷贝的临时文件：剪贴板马上换掉了，删掉（docs/design/subject-cutout.md 第 14 节）
        if (Interlocked.Exchange(ref s_lastFile, file) is { } old) DeleteFolderOf(old);
        uint pngFormat = RegisterClipboardFormatW("PNG");
        if (pngFormat == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

        for (int attempt = 0; ; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero)) break;
            if (attempt >= 10) throw new Win32Exception(Marshal.GetLastWin32Error(), L("剪贴板正被其他程序占用"));
            await Task.Delay(50);
        }
        try
        {
            if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastWin32Error());
            Put(pngFormat, png);
            Put(CF_DIBV5, dib);
            Put(CF_HDROP, drop);
        }
        finally { CloseClipboard(); }
    }

    /// <summary>退出时：最后一次拷贝的临时文件删掉。</summary>
    public static void CleanupOnExit()
    {
        if (Interlocked.Exchange(ref s_lastFile, null) is { } old) DeleteFolderOf(old);
    }

    private static void DeleteFolderOf(string file)
    {
        try { if (System.IO.Path.GetDirectoryName(file) is { } dir) System.IO.Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { }
    }

    private static void Put(uint format, byte[] data)
    {
        var h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (h == IntPtr.Zero) throw new OutOfMemoryException(L("剪贴板内存不足"));
        var p = GlobalLock(h);
        if (p == IntPtr.Zero) { GlobalFree(h); throw new Win32Exception(Marshal.GetLastWin32Error()); }
        Marshal.Copy(data, 0, p, data.Length);
        GlobalUnlock(h);
        // 成功以后这块内存归剪贴板；失败要自己放掉
        if (SetClipboardData(format, h) == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            GlobalFree(h);
            throw new Win32Exception(err);
        }
    }

    /// <summary>测试和检查用：剪贴板里某个格式的字节（没有返回 null）。</summary>
    public static byte[]? Read(string formatName)
    {
        uint format = formatName switch { "CF_DIBV5" => CF_DIBV5, "CF_HDROP" => CF_HDROP, _ => RegisterClipboardFormatW(formatName) };
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var h = GetClipboardData(format);
            if (h == IntPtr.Zero) return null;
            var p = GlobalLock(h);
            if (p == IntPtr.Zero) return null;
            try
            {
                var bytes = new byte[(int)GlobalSize(h)];
                Marshal.Copy(p, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { GlobalUnlock(h); }
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr mem);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr mem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr mem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern UIntPtr GlobalSize(IntPtr mem);
}
