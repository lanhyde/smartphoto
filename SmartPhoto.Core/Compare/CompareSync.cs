using System;

namespace SmartPhoto.Core.Compare;

/// <summary>
/// 对比视图里一格看到的地方（docs/design/compare.md 第 3 节）：视口中心在照片上的相对位置（0–1）、放大倍数（相对适应格子）
/// 和每个原始像素在屏幕上多大（DIP / 像素）。
/// </summary>
public readonly record struct CompareViewport(double CenterX, double CenterY, double Zoom, double PixelScale);

/// <summary>
/// 对比视图的同步换算。每格和大图一样：照片先等比放进格子（宿主是「适应格子」的大小，比视口小时居中），
/// 放大靠 ScrollViewer 的 ZoomFactor（≥ 1），偏移是放大以后的 DIP。
/// <para>
/// 同步规则：一格在适应格子时，其他格也适应格子；放到 1:1（原始像素）以上时，其他格放到同样的原始像素倍数，
/// 大小不同的照片看到同样大小的细节；中间按放大的程度（对数）在「同样的放大倍数」和「同样的原始像素倍数」之间过渡，不会跳。
/// 位置都按照片上的相对位置对齐。
/// </para>
/// </summary>
public static class CompareSync
{
    /// <summary>照片（原始像素）等比放进视口的倍数（DIP / 像素）。</summary>
    public static double FitScale(double imageW, double imageH, double viewW, double viewH) =>
        imageW <= 0 || imageH <= 0 || viewW <= 0 || viewH <= 0 ? 1 : Math.Min(viewW / imageW, viewH / imageH);

    /// <summary>从 ScrollViewer 的状态读出看到的地方。</summary>
    public static CompareViewport Read(double imageW, double imageH, double viewW, double viewH, double zoom, double offsetX, double offsetY)
    {
        double fit = FitScale(imageW, imageH, viewW, viewH);
        zoom = Math.Max(1, zoom);
        double extentW = imageW * fit * zoom, extentH = imageH * fit * zoom;
        double cx = extentW <= viewW ? 0.5 : Math.Clamp((offsetX + viewW / 2) / extentW, 0, 1);
        double cy = extentH <= viewH ? 0.5 : Math.Clamp((offsetY + viewH / 2) / extentH, 0, 1);
        return new CompareViewport(cx, cy, zoom, fit * zoom);
    }

    /// <summary>把 <paramref name="source"/>（另一格看到的地方，那一格的适应倍数 <paramref name="sourceFit"/>）换算到这一格。</summary>
    public static (double Zoom, double OffsetX, double OffsetY) Apply(CompareViewport source, double sourceFit,
        double imageW, double imageH, double viewW, double viewH, double maxZoom)
    {
        double fit = FitScale(imageW, imageH, viewW, viewH);
        double zoom = Math.Clamp(TargetZoom(source.Zoom, sourceFit, fit), 1, Math.Max(1, maxZoom));
        var (x, y) = OffsetsFor(source.CenterX, source.CenterY, imageW * fit * zoom, imageH * fit * zoom, viewW, viewH);
        return (zoom, x, y);
    }

    /// <summary>
    /// 这一格的放大倍数：源格放大的程度 w（0 = 适应格子，1 = 到了 1:1 或更大，按对数算）决定在「同样的放大倍数」和
    /// 「同样的原始像素倍数」之间取哪里（对数插值）。
    /// </summary>
    public static double TargetZoom(double sourceZoom, double sourceFit, double fit)
    {
        sourceZoom = Math.Max(1, sourceZoom);
        if (sourceFit <= 0 || fit <= 0) return sourceZoom;
        double samePixels = sourceZoom * sourceFit / fit;
        // 到 1:1 要放大多少倍（照片比格子小时至少按 2 倍算，免得一放大就跳到同样的像素倍数）
        double toOneToOne = Math.Max(1 / sourceFit, 2);
        double w = Math.Clamp(Math.Log(sourceZoom) / Math.Log(toOneToOne), 0, 1);
        return Math.Exp(Math.Log(sourceZoom) * (1 - w) + Math.Log(samePixels) * w);
    }

    /// <summary>让照片上的 (cx, cy) 对着视口中心的偏移（放大以后的 DIP），挪到不露边为止；比视口小的方向是 0（居中）。</summary>
    public static (double X, double Y) OffsetsFor(double cx, double cy, double extentW, double extentH, double viewW, double viewH) =>
        (Math.Clamp(cx * extentW - viewW / 2, 0, Math.Max(0, extentW - viewW)),
         Math.Clamp(cy * extentH - viewH / 2, 0, Math.Max(0, extentH - viewH)));

    /// <summary>1:1（一个原始像素对一个屏幕像素）要的放大倍数；<paramref name="rasterScale"/> 是屏幕缩放（DIP → 像素）。</summary>
    public static double OneToOneZoom(double imageW, double imageH, double viewW, double viewH, double rasterScale) =>
        Math.Max(1, 1 / (FitScale(imageW, imageH, viewW, viewH) * Math.Max(0.1, rasterScale)));
}
