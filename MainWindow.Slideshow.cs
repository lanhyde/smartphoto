using System;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace SmartPhoto;

/// <summary>
/// 幻灯片放映（docs/design/slideshow.md）：入口（标题旁「放映」、多选栏「放映」、大图右键「从这张开始放映」）、
/// 切全屏和恢复、放映时不关屏。
/// </summary>
public sealed partial class MainWindow
{
    private AppWindowPresenterKind _presenterBeforeSlideshow = AppWindowPresenterKind.Overlapped;
    private bool _maximizedBeforeSlideshow;

    private void InitializeSlideshow()
    {
        Slideshow.RecipeGetter = Vm.GetEdit;
        Slideshow.LiveResolver = Vm.FindLiveVideo;
        // 打开 Spotify 后它会跑到前面：把放映（全屏的主窗口）拿回来
        Slideshow.BringToFront = () => SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        Slideshow.Started += (_, _) => EnterSlideshowMode();
        Slideshow.Closed += (_, _) => ExitSlideshowMode();
        Viewer.SlideshowRequested += (_, id) =>
        {
            var index = CurrentViewIndex();
            Viewer.Close();
            StartSlideshow(index, id);
        };
    }

    /// <summary>标题旁「放映」：放现在看的这一组。</summary>
    private void Play_Click(object sender, RoutedEventArgs e) => StartSlideshow(CurrentViewIndex(), null);

    /// <summary>多选栏「放映」：放选中的。</summary>
    private void SelPlay_Click(object sender, RoutedEventArgs e)
    {
        var ids = TimelineView.SelectedIds.ToHashSet();
        if (ids.Count == 0) return;
        var index = CurrentViewIndex().Filter(p => ids.Contains(p.Id));
        EndSelection();
        StartSlideshow(index, null);
    }

    private void StartSlideshow(Core.Timeline.TimelineIndex index, long? startPhotoId)
    {
        // 按屏幕的像素大小解码
        var bounds = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).OuterBounds;
        Slideshow.Open(index, startPhotoId, bounds.Width, bounds.Height);
    }

    /// <summary>「放映」按钮：看的是一组照片（不是设置、导入、地图那些页）、不在多选和最近删除里时才有。</summary>
    private void UpdatePlayButton()
    {
        bool photos = LibraryArea.Visibility == Visibility.Visible && _section != Section.Trash && !TimelineView.IsSelecting;
        PlayButton.Visibility = photos && CurrentViewIndex().Photos.Any(p => !p.IsVideo) ? Visibility.Visible : Visibility.Collapsed;
        // 一个人的照片：「起名字」「可能也是」和多选的操作条在同一个位置，多选时收起
        PersonBar.Visibility = _section == Section.PersonPhotos && !TimelineView.IsSelecting ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EnterSlideshowMode()
    {
        _presenterBeforeSlideshow = AppWindow.Presenter.Kind;
        _maximizedBeforeSlideshow = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        // 放映时不关屏、不进屏保、不睡眠
        SetThreadExecutionState(EsContinuous | EsDisplayRequired | EsSystemRequired);
        Slideshow.RestoreFocus();   // 切全屏时焦点可能掉了：空格、方向键要归放映
    }

    private void ExitSlideshowMode()
    {
        SetThreadExecutionState(EsContinuous);
        AppWindow.SetPresenter(_presenterBeforeSlideshow == AppWindowPresenterKind.FullScreen
            ? AppWindowPresenterKind.Overlapped : _presenterBeforeSlideshow);
        if (_maximizedBeforeSlideshow && AppWindow.Presenter is OverlappedPresenter p) p.Maximize();
        UpdateTitleBarRegions();
    }

    private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001, EsDisplayRequired = 0x00000002;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}
