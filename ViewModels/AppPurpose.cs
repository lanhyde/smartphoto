using System;

namespace SmartPhoto.ViewModels;

/// <summary>
/// 用途（docs/design/update-and-purpose.md 第 4、5 节）：「简单看图和调色」藏起人物、回忆、地图、贺卡和 AI 工具的入口，后台不分析照片；
/// 「完整功能」什么都有。只管显示和暂停，**不删任何数据**，也不改各个功能自己的开关（关掉「识别人物」会删人脸和名字）。
/// 入口显不显示、分析停不停，都问这里。
/// </summary>
public static class AppPurpose
{
    private static volatile bool s_simple = AppSettings.SimpleMode;

    /// <summary>「简单看图和调色」。分析的后台线程也读。</summary>
    public static bool IsSimple => s_simple;

    /// <summary>「完整功能」。</summary>
    public static bool IsFull => !s_simple;

    /// <summary>换了用途（在调 <see cref="Set"/> 的线程上，即界面线程）。</summary>
    public static event Action? Changed;

    public static void Set(bool simple)
    {
        if (s_simple == simple) return;
        AppSettings.SimpleMode = simple;
        s_simple = simple;
        Changed?.Invoke();
    }
}
