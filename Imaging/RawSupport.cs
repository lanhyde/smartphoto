using System;
using System.IO;
using System.Linq;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Imaging;

/// <summary>
/// 检测系统能不能解相机 RAW（docs/design/raw.md 2.3）。DNG 用系统自带的解码器；
/// CR2、CR3、NEF、ARW、RAF……要 Microsoft Store 的「RAW 图像扩展」（免费），装了以后解码器列表里有 Microsoft Raw Image Decoder。
/// </summary>
public static class RawSupport
{
    public static readonly Guid RawDecoderId = new("41945702-8302-44a6-9445-ac98e8afa086");
    public const string StoreUri = "ms-windows-store://pdp/?ProductId=9NCTDW2W1BH8";

    /// <param name="simulateMissingFlagDir">调试用：这个目录里有 simulate-no-raw 文件时，假装没装。</param>
    public static bool IsInstalled(string? simulateMissingFlagDir = null)
    {
        if (simulateMissingFlagDir is not null && File.Exists(Path.Combine(simulateMissingFlagDir, "simulate-no-raw"))) return false;
        try { return BitmapDecoder.GetDecoderInformationEnumerator().Any(d => d.CodecId == RawDecoderId); }
        catch (Exception) { return false; }
    }
}
