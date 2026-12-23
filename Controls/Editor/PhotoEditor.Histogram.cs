using System;
using System.Diagnostics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Windows.UI;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 编辑器「调整」页顶上的实时直方图（docs/design/lut-histogram.md 2.2）。
/// 每次画完预览，对那张离屏图在 GPU 上算红、绿、蓝各 <see cref="Bins"/> 档（<see cref="CanvasImage.ComputeHistogram"/>）；
/// 拖滑块时最多每 50 毫秒算一次，停下来后再补算一次，保证显示的是最后的样子。
/// </summary>
public sealed partial class PhotoEditor
{
    private const int Bins = 64;
    private static readonly TimeSpan s_histogramInterval = TimeSpan.FromMilliseconds(50);

    private float[]? _histR, _histG, _histB;
    private readonly Stopwatch _histClock = Stopwatch.StartNew();
    private TimeSpan _lastHistogram = TimeSpan.FromDays(-1);   // 不能用 MinValue：now − MinValue 会溢出（2026-11-29 实测闪退）
    private DispatcherQueueTimer? _histTimer;

    /// <summary>预览刚画到 <paramref name="target"/> 上（Preview_Draw 里调）。</summary>
    private void UpdateHistogram(CanvasRenderTarget target)
    {
        if (_mode != Mode.Adjust) return;   // 别的页上看不到直方图：不用算（回到「调整」页时会重画预览）
        var now = _histClock.Elapsed;
        if (now - _lastHistogram >= s_histogramInterval)
        {
            ComputeHistogram(target);
            return;
        }
        // 太快了：等一下用最后画出来的那张再算（拖完松手时也是最后那张）
        _histTimer ??= CreateHistogramTimer();
        if (!_histTimer.IsRunning) _histTimer.Start();
    }

    private DispatcherQueueTimer CreateHistogramTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = s_histogramInterval;
        t.IsRepeating = false;
        t.Tick += (_, _) => { if (_previewTarget is { } target) ComputeHistogram(target); };
        return t;
    }

    private void ComputeHistogram(CanvasRenderTarget target)
    {
        _lastHistogram = _histClock.Elapsed;
        try
        {
            var bounds = target.GetBounds(target.Device);
            _histR = CanvasImage.ComputeHistogram(target, bounds, target.Device, EffectChannelSelect.Red, Bins);
            _histG = CanvasImage.ComputeHistogram(target, bounds, target.Device, EffectChannelSelect.Green, Bins);
            _histB = CanvasImage.ComputeHistogram(target, bounds, target.Device, EffectChannelSelect.Blue, Bins);
        }
        catch (Exception ex) when (target.Device.IsDeviceLost(ex.HResult))
        {
            _histR = _histG = _histB = null;
        }
        HistogramCanvas.Invalidate();
    }

    private void Histogram_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_histR is not { } r || _histG is not { } g || _histB is not { } b) return;
        float w = (float)sender.ActualWidth, h = (float)sender.ActualHeight;
        if (w <= 0 || h <= 0) return;

        // 纵轴：中间各档里最高的那一格到顶。两头（纯黑、纯白）常常特别高，不让它们把其余部分压扁
        float max = 1e-6f;
        for (int i = 1; i < Bins - 1; i++) max = Math.Max(max, Math.Max(r[i], Math.Max(g[i], b[i])));

        var ds = args.DrawingSession;
        ds.Blend = CanvasBlend.Add;   // 三色叠加：重叠的地方变亮，全部重叠是白色
        Fill(ds, sender, r, max, w, h, Color.FromArgb(150, 230, 60, 60));
        Fill(ds, sender, g, max, w, h, Color.FromArgb(150, 60, 200, 80));
        Fill(ds, sender, b, max, w, h, Color.FromArgb(150, 70, 110, 240));
    }

    private static void Fill(CanvasDrawingSession ds, ICanvasResourceCreator rc, float[] bins, float max, float w, float h, Color color)
    {
        using var pb = new CanvasPathBuilder(rc);
        pb.BeginFigure(0, h);
        for (int i = 0; i < bins.Length; i++)
        {
            float x = bins.Length == 1 ? 0 : i * w / (bins.Length - 1);
            float y = h - Math.Min(1f, bins[i] / max) * h;
            pb.AddLine(x, y);
        }
        pb.AddLine(w, h);
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var geo = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geo, color);
    }
}
