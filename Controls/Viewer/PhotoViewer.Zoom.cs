using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SmartPhoto.Core.Viewing;
using Windows.System;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 右下角的缩放条：−、滑块、+、百分比（100% = 原图像素 1:1），快捷键 +、−、0。
/// 鼠标停几秒就淡出；视频、主体模式里不显示。倍数本身由 ScrollViewer 管。
/// </summary>
public sealed partial class PhotoViewer
{
    private static readonly TimeSpan ZoomBarIdle = TimeSpan.FromSeconds(2.5);
    private DispatcherTimer? _zoomIdleTimer;
    private bool _zoomBarHovered;
    private bool _zoomSyncing;          // 正在按当前倍数摆滑块，不是用户拖的
    private double? _zoomTarget;        // 缩放动画的终点：连着按 + 时从终点接着算
    private Windows.Foundation.Point _zoomLastPointer;

    private bool CanZoom => IsOpen && !_closing && !IsVideoShown && !_subjectOpen && _origW > 0 && _origH > 0;

    private double CurrentOneToOne => OneToOneZoom(XamlRoot?.RasterizationScale ?? 1.0);

    private void InitZoomBar()
    {
        _zoomIdleTimer = new DispatcherTimer { Interval = ZoomBarIdle };
        _zoomIdleTimer.Tick += (_, _) =>
        {
            if (_zoomBarHovered && IsOpen) return;
            _zoomIdleTimer.Stop();
            ZoomBar.Opacity = 0;
            ZoomBar.IsHitTestVisible = false;   // 看不见的时候不挡照片上的点击
        };
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnZoomPointerMoved), handledEventsToo: true);
        ZoomBar.PointerEntered += (_, _) => _zoomBarHovered = true;
        ZoomBar.PointerExited += (_, _) => _zoomBarHovered = false;
        ZoomBar.PointerCanceled += (_, _) => _zoomBarHovered = false;
    }

    private void OnZoomPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // 画面自己变化时也会来一次「移动」，位置没变的不算
        var p = e.GetCurrentPoint(this).Position;
        if (Math.Abs(p.X - _zoomLastPointer.X) < 2 && Math.Abs(p.Y - _zoomLastPointer.Y) < 2) return;
        _zoomLastPointer = p;
        WakeZoomBar();
    }

    /// <summary>显示缩放条，重新计时。</summary>
    private void WakeZoomBar()
    {
        if (ZoomBar.Visibility != Visibility.Visible) return;
        ZoomBar.Opacity = 1;
        ZoomBar.IsHitTestVisible = true;
        _zoomIdleTimer?.Stop();
        _zoomIdleTimer?.Start();
    }

    /// <summary>按现在的倍数摆好滑块和百分比；该不该显示也在这里定。</summary>
    private void UpdateZoomBar()
    {
        bool show = CanZoom;
        if (show != (ZoomBar.Visibility == Visibility.Visible))
        {
            ZoomBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            _zoomBarHovered = false;
            if (show) WakeZoomBar(); else _zoomIdleTimer?.Stop();
        }
        if (!show) return;
        // 文字面板占着右边一整列：往左让
        ZoomBar.Margin = new Thickness(0, 0, TextPanel.Visibility == Visibility.Visible ? TextPanel.Width + 24 : 20, 16);

        double zoom = Scroller.ZoomFactor, max = Scroller.MaxZoomFactor;
        _zoomSyncing = true;
        ZoomSlider.Value = ZoomMath.ToSlider(zoom, max) * ZoomSlider.Maximum;
        _zoomSyncing = false;
        ZoomPercentButton.Content = $"{ZoomMath.Percent(zoom, CurrentOneToOne)}%";
        ZoomOutButton.IsEnabled = zoom > 1.001;
        ZoomInButton.IsEnabled = zoom < max - 0.001;
    }

    private void ZoomTo(double zoom, bool animate)
    {
        if (!CanZoom) return;
        double from = Scroller.ZoomFactor;
        bool changed = Scroller.ChangeView(
            ZoomMath.CenterOffset(Scroller.HorizontalOffset, Scroller.ViewportWidth, ImageHost.Width, from, zoom),
            ZoomMath.CenterOffset(Scroller.VerticalOffset, Scroller.ViewportHeight, ImageHost.Height, from, zoom),
            (float)zoom, disableAnimation: !animate || !Motion.Enabled);
        _zoomTarget = changed ? zoom : null;
        WakeZoomBar();
    }

    /// <summary>
    /// 换照片时把倍数复位。图的尺寸同时在变，ScrollViewer 有时会把 ChangeView 丢掉（返回 true 也不算数），
    /// 所以看到真的回到 1 为止。视频等复位完再关掉缩放：关了以后倍数就改不动了。
    /// </summary>
    private async Task EnsureZoomResetAsync(CancellationToken ct)
    {
        for (int i = 0; i < 20 && Scroller.ZoomFactor > 1.001f; i++)
        {
            try { await Task.Delay(16, ct); } catch (OperationCanceledException) { return; }
            if (_zoomTarget is not null) return;   // 用户已经在缩放这一张了
            if (Scroller.ZoomFactor > 1.001f) Scroller.ChangeView(0, 0, 1, disableAnimation: true);
        }
        if (IsVideoShown) Scroller.ZoomMode = ZoomMode.Disabled;
    }

    private void ZoomStep(bool zoomIn) =>
        ZoomTo(ZoomMath.Next(_zoomTarget ?? Scroller.ZoomFactor, zoomIn, Scroller.MaxZoomFactor, CurrentOneToOne), animate: true);

    private void ZoomSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_zoomSyncing || ZoomSlider is null || ZoomSlider.Maximum <= 0) return;
        ZoomTo(ZoomMath.FromSlider(e.NewValue / ZoomSlider.Maximum, Scroller.MaxZoomFactor), animate: false);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomStep(false);

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomStep(true);

    private void ZoomPercent_Click(object sender, RoutedEventArgs e) =>
        ZoomTo(ZoomMath.Toggle(_zoomTarget ?? Scroller.ZoomFactor, Scroller.MaxZoomFactor, CurrentOneToOne), animate: true);

    private bool HandleZoomKey(VirtualKey key)
    {
        if (!CanZoom) return false;
        switch (key)
        {
            case VirtualKey.Add or (VirtualKey)187: ZoomStep(true); return true;        // 187：主键盘的 + 键
            case VirtualKey.Subtract or (VirtualKey)189: ZoomStep(false); return true;
            case VirtualKey.Number0 or VirtualKey.NumberPad0: ZoomTo(1, animate: true); return true;
            default: return false;
        }
    }
}
