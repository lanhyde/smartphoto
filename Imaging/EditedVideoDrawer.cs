using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using SmartPhoto.Core.Editing;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Media.Playback;

namespace SmartPhoto.Imaging;

/// <summary>
/// 边放边画（docs/design/video-edit.md 第 4 节）：系统播放器每出一帧（frame server），拷到显卡上按配方画（转、裁、调色、滤镜），
/// 画到 <see cref="CanvasSwapChain"/> 上（居中、按比例放进去）。第 0 步量过：1080p、4K60 都跟得上帧率，一帧 2–7 毫秒。
/// <para>
/// 播放器的线程上画；换配方（<see cref="Recipe"/>）、换画面大小（<see cref="SetSwapChain"/>）可以从别的线程来，暂停时调 <see cref="Redraw"/> 重画最后一帧。
/// HEVC 常常按 16 的倍数解成 1088 高，底下几行是填充：按显示的宽高（<paramref name="displayWidth"/>）裁掉。
/// </para>
/// </summary>
public sealed partial class EditedVideoDrawer : IDisposable
{
    private readonly MediaPlayer _player;
    private readonly CanvasDevice _device;
    private readonly int _displayWidth, _displayHeight;
    private readonly object _lock = new();
    private CanvasSwapChain? _swapChain;
    private CanvasRenderTarget? _frame;     // 播放器给的这一帧（原大小）
    private bool _hasFrame, _disposed;
    private EditRecipe _recipe;
    private Windows.UI.Color _background = Windows.UI.Color.FromArgb(0, 0, 0, 0);

    /// <param name="displayWidth">视频显示的宽高（转正以后的方向；知道的话，用来裁掉解码时补的几行）。不知道传 0。</param>
    public EditedVideoDrawer(MediaPlayer player, CanvasDevice device, EditRecipe recipe, int displayWidth = 0, int displayHeight = 0)
    {
        _player = player;
        _device = device;
        _recipe = recipe.ForVideo();
        _displayWidth = displayWidth;
        _displayHeight = displayHeight;
        player.IsVideoFrameServerEnabled = true;
        player.VideoFrameAvailable += OnFrame;
    }

    /// <summary>画了一帧（播放器的线程上）。</summary>
    public event Action? FrameDrawn;

    /// <summary>画上一帧花了多少毫秒（量速度用）。</summary>
    public double LastDrawMs { get; private set; }

    public EditRecipe Recipe
    {
        get { lock (_lock) return _recipe; }
        set { lock (_lock) _recipe = value.ForVideo(); }
    }

    /// <summary>画面外面的底色（默认透明）。</summary>
    public Windows.UI.Color Background
    {
        get { lock (_lock) return _background; }
        set { lock (_lock) _background = value; }
    }

    /// <summary>画到这个交换链上（null = 先不画）。大小变了换一个新的（或者调交换链的 ResizeBuffers 以后再调一次）。</summary>
    public void SetSwapChain(CanvasSwapChain? swapChain)
    {
        lock (_lock) _swapChain = swapChain;
    }

    /// <summary>重画最后一帧（暂停时换了配方、换了大小）。还没有帧时什么都不做。</summary>
    public void Redraw()
    {
        lock (_lock)
        {
            if (_hasFrame) DrawLocked();
        }
    }

    private void OnFrame(MediaPlayer sender, object args)
    {
        lock (_lock)
        {
            if (_disposed) return;
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var session = sender.PlaybackSession;
                int w = (int)session.NaturalVideoWidth, h = (int)session.NaturalVideoHeight;
                if (w <= 0 || h <= 0) return;
                if (_frame is null || _frame.SizeInPixels.Width != w || _frame.SizeInPixels.Height != h)
                {
                    _frame?.Dispose();
                    _frame = new CanvasRenderTarget(_device, w, h, 96, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
                }
                sender.CopyFrameToVideoSurface(_frame);
                _hasFrame = true;
                DrawLocked();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException || ex.HResult == unchecked((int)0x887A0005))
            {
                // 显卡被重置（0x887A0005）、播放器正在关：这一帧不画
                System.Diagnostics.Debug.WriteLine($"边放边画：这一帧没画：{ex.Message}");
                return;
            }
            LastDrawMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        FrameDrawn?.Invoke();
    }

    /// <summary>视频真正的画面大小：解码时补的行列裁掉（显示宽高不知道、或者对不上方向时就用整帧）。</summary>
    public static (int Width, int Height) VisibleSize(int frameWidth, int frameHeight, int displayWidth, int displayHeight)
    {
        if (displayWidth <= 0 || displayHeight <= 0) return (frameWidth, frameHeight);
        // 播放器给的帧已经转正了；显示宽高的方向可能是转正以前的
        if ((frameWidth >= frameHeight) != (displayWidth >= displayHeight)) (displayWidth, displayHeight) = (displayHeight, displayWidth);
        int w = Math.Min(frameWidth, displayWidth), h = Math.Min(frameHeight, displayHeight);
        // 只裁掉一点点（补的行列不超过 16）；差得多说明不是一回事，用整帧
        return frameWidth - w <= 16 && frameHeight - h <= 16 ? (w, h) : (frameWidth, frameHeight);
    }

    private void DrawLocked()
    {
        if (_swapChain is not { } chain || _frame is null) return;
        int fw = (int)_frame.SizeInPixels.Width, fh = (int)_frame.SizeInPixels.Height;
        var (w, h) = VisibleSize(fw, fh, _displayWidth, _displayHeight);
        ICanvasImage source = _frame;
        if (w != fw || h != fh) source = new CropEffect { Source = _frame, SourceRectangle = new Rect(0, 0, w, h) };

        var chainSize = chain.SizeInPixels;
        float cw = chainSize.Width, ch = chainSize.Height;
        var full = EditPipeline.OutputSize(w, h, _recipe.Geometry, applyCrop: true);
        double scale = Math.Min(cw / full.Width, ch / full.Height);
        var image = EditPipeline.Build(source, w, h, _recipe, applyCrop: true, scale, out var shown, _frame.Device);
        using (var ds = chain.CreateDrawingSession(_background))
        {
            ds.Units = CanvasUnits.Pixels;
            ds.Transform = Matrix3x2.CreateTranslation((float)Math.Round((cw - shown.Width) / 2), (float)Math.Round((ch - shown.Height) / 2));
            ds.DrawImage(image);
        }
        chain.Present();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _player.VideoFrameAvailable -= OnFrame;
            try { _player.IsVideoFrameServerEnabled = false; } catch (Exception) { }
            _frame?.Dispose();
            _frame = null;
            _swapChain = null;
        }
    }
}
