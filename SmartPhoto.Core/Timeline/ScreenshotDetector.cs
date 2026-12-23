namespace SmartPhoto.Core.Timeline;

/// <summary>
/// 判断是不是截屏 / 录屏（「截屏」智能相簿用）。只看元数据，不读像素：
///   · 必须没有相机 EXIF（make/model 都空）——相机拍的照片绝不算；
///   · 文件名里有「截屏」类关键词：算（各平台、各语言的默认命名）；
///   · 否则只认 PNG + 尺寸正好是常见屏幕分辨率（iPhone 截屏是 IMG_xxxx.PNG，没有关键词）。
/// 聊天软件存下来的 JPG（photo_2025-…、mmexport…）也没有相机信息，但不是截屏，所以 JPG 只认关键词。
/// 录屏同理只认文件名（1080×1920 的视频太常见，不能按尺寸猜）。
/// </summary>
public static class ScreenshotDetector
{
    private static readonly string[] s_screenshotWords =
    [
        "screenshot", "screen shot", "screen_shot", "スクリーンショット", "屏幕截图", "截屏", "截图", "螢幕擷取", "스크린샷",
    ];

    private static readonly string[] s_recordingWords =
    [
        "rpreplay", "screen recording", "screenrecording", "screen_recording", "屏幕录制", "录屏", "画面収録", "螢幕錄影",
    ];

    /// <summary>常见屏幕分辨率（短边, 长边）：iPhone、iPad、Android 和电脑显示器。</summary>
    private static readonly HashSet<(int, int)> s_screenSizes =
    [
        // iPhone
        (640, 960), (640, 1136), (750, 1334), (1080, 1920), (1242, 2208), (1125, 2436), (828, 1792), (1242, 2688),
        (1080, 2340), (1170, 2532), (1284, 2778), (1179, 2556), (1290, 2796), (1206, 2622), (1320, 2868),
        // iPad
        (768, 1024), (1536, 2048), (1620, 2160), (1640, 2360), (1668, 2224), (1668, 2388), (2048, 2732), (1488, 2266),
        // Android
        (720, 1280), (720, 1600), (1080, 2400), (1080, 2412), (1440, 2560), (1440, 3040), (1440, 3088), (1440, 3200),
        // 电脑
        (768, 1366), (900, 1440), (900, 1600), (1050, 1680), (1080, 1920), (1200, 1920), (1440, 2560), (1600, 2560),
        (1800, 2880), (1824, 2736), (2000, 3000), (1440, 3440), (2160, 3840), (1664, 2560), (1920, 3072),
    ];

    public static bool IsScreenshot(string relativePath, string format, bool hasCamera, bool isVideo, int width, int height)
    {
        if (hasCamera) return false;
        var name = Path.GetFileName(relativePath);
        if (isVideo) return ContainsAny(name, s_recordingWords);
        if (ContainsAny(name, s_screenshotWords)) return true;
        if (!format.Equals("png", StringComparison.OrdinalIgnoreCase) || width <= 0 || height <= 0) return false;
        return s_screenSizes.Contains((Math.Min(width, height), Math.Max(width, height)));
    }

    private static bool ContainsAny(string name, string[] words)
    {
        foreach (var w in words)
            if (name.Contains(w, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
