using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SmartPhoto.Imaging;

public enum HeifStatus
{
    /// <summary>可以解码 HEIC。</summary>
    Ready,
    /// <summary>没装「HEIF 图像扩展」：系统里根本没有 HEIF 解码器。</summary>
    MissingHeifExtension,
    /// <summary>有 HEIF 解码器，但没装「HEVC 视频扩展」：容器能打开，图像解不出来。</summary>
    MissingHevcExtension,
}

/// <summary>
/// 检测系统是否能解码 HEIC。HEIC 要两个 Microsoft Store 扩展才能解：
///  - HEIF 图像扩展（免费，多数 Windows 11 预装）提供容器解析和 WIC 解码器；
///  - HEVC 视频扩展提供真正的图像解码，很多电脑没有（Store 上收费，或 OEM 预装的免费版）。
/// 只看解码器列表分辨不出第二种情况，所以实际解一张随包附带的小 HEIC 来判断。
/// </summary>
public static class HeifSupport
{
    public const string HevcStoreUri = "ms-windows-store://pdp/?ProductId=9NMZLZ57R3T7";
    public const string HeifStoreUri = "ms-windows-store://pdp/?ProductId=9PMMSR1CGPWG";

    /// <param name="simulateMissingFlagDir">
    /// 调试用：这个目录里有 simulate-no-hevc 或 simulate-no-heif 文件时，假装对应扩展没装。
    /// </param>
    public static async Task<HeifStatus> DetectAsync(string? simulateMissingFlagDir = null)
    {
        if (simulateMissingFlagDir is not null)
        {
            if (File.Exists(Path.Combine(simulateMissingFlagDir, "simulate-no-heif"))) return HeifStatus.MissingHeifExtension;
            if (File.Exists(Path.Combine(simulateMissingFlagDir, "simulate-no-hevc"))) return HeifStatus.MissingHevcExtension;
        }

        bool hasDecoder = BitmapDecoder.GetDecoderInformationEnumerator()
            .Any(d => d.CodecId == BitmapDecoder.HeifDecoderId);
        if (!hasDecoder) return HeifStatus.MissingHeifExtension;

        try
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "heif-probe.heic"));
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.HeifDecoderId, stream);
            using var bitmap = await decoder.GetSoftwareBitmapAsync();
            return bitmap.PixelWidth > 0 ? HeifStatus.Ready : HeifStatus.MissingHevcExtension;
        }
        catch (Exception)
        {
            // 有 HEIF 解码器却解不出来：几乎总是缺 HEVC
            return HeifStatus.MissingHevcExtension;
        }
    }
}

/// <summary>
/// HEVC 视频（iPhone 默认的视频编码）。没装「HEVC 视频扩展」时，播放器不报错：声音照放、画面全黑，
/// 所以要自己查：系统有没有 HEVC 解码器、这个视频是不是 HEVC（docs/design/release.md 第 12 节，干净机器测试发现的）。
/// </summary>
public static class HevcVideo
{
    private static Task<bool>? s_hasDecoder;

    /// <summary>系统里有没有 HEVC 视频解码器（硬件或软件），查一次就记住。</summary>
    public static Task<bool> HasDecoderAsync() => s_hasDecoder ??= QueryDecoderAsync();

    private static async Task<bool> QueryDecoderAsync()
    {
        try
        {
            var found = await new Windows.Media.Core.CodecQuery().FindAllAsync(
                Windows.Media.Core.CodecKind.Video, Windows.Media.Core.CodecCategory.Decoder, Windows.Media.Core.CodecSubtypes.VideoFormatHevc);
            return found.Count > 0;
        }
        catch (Exception) { return true; }   // 查不了：当有，不打扰
    }

    /// <summary>这个视频的画面是不是 HEVC 编码。打不开、没有画面轨时为 false。</summary>
    public static async Task<bool> IsHevcAsync(Windows.Storage.StorageFile file)
    {
        try
        {
            using var source = Windows.Media.Core.MediaSource.CreateFromStorageFile(file);
            await source.OpenAsync();
            var item = new Windows.Media.Playback.MediaPlaybackItem(source);
            if (item.VideoTracks.Count == 0) return false;
            var subtype = item.VideoTracks[0].GetEncodingProperties().Subtype;
            return subtype.Equals("HEVC", StringComparison.OrdinalIgnoreCase) || subtype.Equals("H265", StringComparison.OrdinalIgnoreCase)
                || subtype.Equals(Windows.Media.Core.CodecSubtypes.VideoFormatHevc, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }
}
