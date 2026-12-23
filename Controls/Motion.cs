using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace SmartPhoto.Controls;

/// <summary>
/// 动效的公共部分：统一的时长和缓动曲线，并且尊重系统的「动画效果」开关
/// （设置 → 辅助功能 → 视觉效果）。关掉时所有过渡直接跳到结束状态。
/// 动画都在 Composition 层跑（独立于 UI 线程），解码等工作卡住 UI 线程时也不会掉帧。
/// </summary>
internal static class Motion
{
    private static readonly UISettings s_ui = new();

    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan Normal = TimeSpan.FromMilliseconds(300);

    public static bool Enabled
    {
        get
        {
            try { return s_ui.AnimationsEnabled; }
            catch { return true; }
        }
    }

    /// <summary>减速曲线（快出慢停），iOS 风格的"弹出到位"。</summary>
    public static CompositionEasingFunction EaseOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));

    /// <summary>取元素的 Composition Visual，并打开 Translation 属性（XAML 布局占用了 Offset，位移要走 Translation）。</summary>
    public static Visual VisualOf(UIElement element)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        return ElementCompositionPreview.GetElementVisual(element);
    }

    public static ScalarKeyFrameAnimation Scalar(Compositor c, float from, float to, TimeSpan duration, CompositionEasingFunction? ease = null)
    {
        var a = c.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0f, from);
        if (ease is null) a.InsertKeyFrame(1f, to);
        else a.InsertKeyFrame(1f, to, ease);
        a.Duration = duration;
        return a;
    }

    public static Vector3KeyFrameAnimation Vector(Compositor c, Vector3 from, Vector3 to, TimeSpan duration, CompositionEasingFunction? ease = null)
    {
        var a = c.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(0f, from);
        if (ease is null) a.InsertKeyFrame(1f, to);
        else a.InsertKeyFrame(1f, to, ease);
        a.Duration = duration;
        return a;
    }
}
