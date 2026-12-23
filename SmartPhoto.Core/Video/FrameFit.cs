using System;
using System.Collections.Generic;

namespace SmartPhoto.Core.Video;

/// <summary>
/// 导出视频时一张照片（或片段）怎么放进画面（docs/design/memory-export.md 第 13 节）：
/// 形状差不多的放大盖满画面（裁掉的不超过长边的 <see cref="MaxCrop"/>），有脸时往脸那边挪；
/// 差太多的完整放在中间，后面铺一层盖满画面的模糊背景（<see cref="Fill"/> = false）。
/// <para>
/// 大小都是相对「等比放进画面」的倍数：<see cref="Scale"/> 是前面这张，<see cref="BackdropScale"/> 是模糊背景（盖满）。
/// <see cref="ShiftX"/> / <see cref="ShiftY"/> 是推拉之前、相对画面宽高的平移（正的往右、往下）。
/// </para>
/// </summary>
public readonly record struct FrameFit(bool Fill, double Scale, double BackdropScale, double ShiftX, double ShiftY)
{
    /// <summary>铺满时最多裁掉长边的几分之几（4:3 放进 16:9、3:4 放进 9:16 正好 1/4）。</summary>
    public const double MaxCrop = 0.25;

    /// <param name="focus">要尽量留在画面中间的点（相对照片宽高 0–1，比如脸的中点）；null = 居中。只在铺满时用。</param>
    public static FrameFit For(double imageW, double imageH, double frameW, double frameH, (double X, double Y)? focus = null)
    {
        if (imageW <= 0 || imageH <= 0 || frameW <= 0 || frameH <= 0) return new FrameFit(true, 1, 1, 0, 0);
        double fit = Math.Min(frameW / imageW, frameH / imageH);
        double cover = Math.Max(frameW / imageW, frameH / imageH);
        double ratio = cover / fit;
        // 盖满时长边留下 fit / cover，裁掉 1 − fit / cover。解码出来的大小取整过（3:4 缩成 259×345 就差一点点），留 1% 的余量
        if (1 - 1 / ratio > MaxCrop + 0.01) return new FrameFit(false, 1, ratio, 0, 0);
        double shiftX = 0, shiftY = 0;
        if (focus is { } f)
        {
            double w = imageW * cover, h = imageH * cover;   // 盖满时照片在画面上多大（像素）
            shiftX = Shift(f.X, w, frameW);
            shiftY = Shift(f.Y, h, frameH);
        }
        return new FrameFit(true, ratio, ratio, shiftX, shiftY);
    }

    /// <summary>让 <paramref name="focus"/>（0–1）对着画面中心要挪多少（相对画面），挪到不露边为止。</summary>
    private static double Shift(double focus, double shown, double frame)
    {
        double slack = Math.Max(0, (shown - frame) / 2);
        double want = -(Math.Clamp(focus, 0, 1) - 0.5) * shown;
        return Math.Clamp(want, -slack, slack) / frame;
    }

    /// <summary>
    /// 加上推拉以后：相对等比放进画面的总倍数，和照片中心相对画面中心的平移（相对画面宽高）。
    /// 推拉以画面中心为原点放大，所以先挪的那一段也跟着放大。
    /// </summary>
    public (double Scale, double X, double Y) With(ShowLayer layer) =>
        (Scale * layer.Scale, ShiftX * layer.Scale + layer.OffsetX, ShiftY * layer.Scale + layer.OffsetY);

    /// <summary>
    /// 脸（框相对转正后的整张照片，0–1）的中点：各张脸的中心按面积加权。没有脸返回 null。
    /// </summary>
    public static (double X, double Y)? FocusOf(IEnumerable<(double X, double Y, double W, double H)> faces)
    {
        double sx = 0, sy = 0, sw = 0;
        foreach (var (x, y, w, h) in faces)
        {
            double a = Math.Max(0, w) * Math.Max(0, h);
            if (a <= 0) continue;
            sx += (x + w / 2) * a;
            sy += (y + h / 2) * a;
            sw += a;
        }
        return sw > 0 ? (sx / sw, sy / sw) : null;
    }
}
