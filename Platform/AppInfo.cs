using System;
using System.Diagnostics;
using System.Reflection;

namespace SmartPhoto.Platform;

/// <summary>
/// 打包（Store / 开发版 MSIX）还是不打包（MSI 版，docs/design/release.md 第 13.1 节）运行，以及版本号。
/// 不打包时没有 Package.Current（一用就抛异常），版本号读 exe 的文件版本。
/// </summary>
public static class AppInfo
{
    private static readonly Lazy<bool> s_packaged = new(() =>
    {
        try { _ = Windows.ApplicationModel.Package.Current.Id; return true; }
        catch (Exception) { return false; }
    });

    public static bool IsPackaged => s_packaged.Value;

    /// <summary>四段版本号（1.2.3.0）。</summary>
    public static Version Version
    {
        get
        {
            if (IsPackaged)
            {
                var v = Windows.ApplicationModel.Package.Current.Id.Version;
                return new Version(v.Major, v.Minor, v.Build, v.Revision);
            }
            try
            {
                if (Environment.ProcessPath is { } exe && FileVersionInfo.GetVersionInfo(exe) is { FileMajorPart: > 0 } f)
                    return new Version(f.FileMajorPart, f.FileMinorPart, f.FileBuildPart, f.FilePrivatePart);
            }
            catch (Exception) { }
            return Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0, 0);
        }
    }

    /// <summary>「设为默认应用」等用到的 AUMID；不打包时 null。</summary>
    public static string? Aumid => IsPackaged ? $"{Windows.ApplicationModel.Package.Current.Id.FamilyName}!App" : null;
}
