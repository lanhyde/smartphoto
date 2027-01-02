using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 拷贝编辑 / 粘贴编辑（docs/design/copy-paste-edits.md）：右键照片、Ctrl+Shift+C / Ctrl+Shift+V。
/// 真正的拷贝、粘贴、撤销提示由主窗口做（和调整日期一样）。
/// </summary>
public sealed partial class PhotoViewer
{
    /// <summary>要拷贝这张照片的调节和滤镜。</summary>
    public event EventHandler<long>? CopyEditRequested;

    /// <summary>要把拷来的编辑粘到这张照片上。</summary>
    public event EventHandler<long>? PasteEditRequested;

    /// <summary>拷过的话是从哪张拷的（菜单里显示）；空字符串 = 拷过但不知道文件名；null = 没拷过，不显示「粘贴编辑」。</summary>
    public string? PasteEditFrom { get; set; }

    /// <summary>能拷：图库里、不在最近删除里、编辑过调节或滤镜。</summary>
    private bool CanCopyEdit => CanEdit && !IsTrashMode && !IsLoose(_current)
                                && (_index.Photos[_current].IsVideo ? _currentRecipe is { HasVideoLook: true } : _currentRecipe is { HasLook: true });

    /// <summary>能粘：图库里、不在最近删除里的照片，拷过东西。</summary>
    private bool CanPasteEdit => CanEdit && !IsTrashMode && !IsLoose(_current) && PasteEditFrom is not null;

    private void ImageMenu_Opening(object sender, object e)
    {
        CopyEditItem.IsEnabled = CanCopyEdit;
        CopyEditItem.Visibility = CanEdit && !IsTrashMode && !IsLoose(_current) ? Visibility.Visible : Visibility.Collapsed;
        PasteEditItem.Visibility = CanPasteEdit ? Visibility.Visible : Visibility.Collapsed;
        PasteEditItem.Text = string.IsNullOrEmpty(PasteEditFrom) ? L("粘贴编辑") : L($"粘贴编辑（来自 {PasteEditFrom}）");
        // 放映（docs/design/slideshow.md）：图库里的照片才有；视频会跳过，但从视频这一格开始也行
        SlideshowItem.Visibility = SlideshowRequested is not null && !IsTrashMode && _current >= 0 && !IsLoose(_current)
            ? Visibility.Visible : Visibility.Collapsed;
        // 贺卡（docs/design/greeting-cards.md）：图库里的照片（不是视频）
        CardItem.Visibility = AppPurpose.IsFull && CardRequested is not null && !IsTrashMode && _current >= 0 && _current < _index.Count && !IsLoose(_current)
            && !_index.Photos[_current].IsVideo ? Visibility.Visible : Visibility.Collapsed;
        ExportVideoItem.Visibility = CanExportVideo ? Visibility.Visible : Visibility.Collapsed;
        SaveFrameItem.Visibility = CanSaveVideoFrame ? Visibility.Visible : Visibility.Collapsed;
        SubjectItem.Visibility = CanCutout && !_subjectOpen ? Visibility.Visible : Visibility.Collapsed;
        UpscaleItem.Visibility = CanUpscale ? Visibility.Visible : Visibility.Collapsed;
        CartoonItem.Visibility = CanCartoon ? Visibility.Visible : Visibility.Collapsed;
        // 什么都不能做（最近删除、图库外的文件）：不弹空菜单
        if (CopyEditItem.Visibility == Visibility.Collapsed && PasteEditItem.Visibility == Visibility.Collapsed
            && SlideshowItem.Visibility == Visibility.Collapsed && CardItem.Visibility == Visibility.Collapsed
            && SubjectItem.Visibility == Visibility.Collapsed && UpscaleItem.Visibility == Visibility.Collapsed
            && ExportVideoItem.Visibility == Visibility.Collapsed && SaveFrameItem.Visibility == Visibility.Collapsed)
            ((MenuFlyout)sender).Hide();
    }

    /// <summary>「从这张开始放映」：主窗口关掉大图，从这张开始放现在看的这一组。</summary>
    public event EventHandler<long>? SlideshowRequested;

    private void Slideshow_Click(object sender, RoutedEventArgs e)
    {
        if (_current >= 0 && _current < _index.Count) SlideshowRequested?.Invoke(this, _index.Photos[_current].Id);
    }

    /// <summary>「用这张做贺卡」：主窗口关掉大图，打开贺卡编辑器。</summary>
    public event EventHandler<long>? CardRequested;

    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if (_current >= 0 && _current < _index.Count) CardRequested?.Invoke(this, _index.Photos[_current].Id);
    }

    private void CopyEdit_Click(object sender, RoutedEventArgs e) => RequestCopyEdit();
    private void PasteEdit_Click(object sender, RoutedEventArgs e) => RequestPasteEdit();

    private void RequestCopyEdit()
    {
        if (!CanCopyEdit)
        {
            if (CanEdit && !IsTrashMode && !IsLoose(_current)) ShowToast(L("此照片未调整颜色或应用滤镜，无可复制的编辑。"));
            return;
        }
        CopyEditRequested?.Invoke(this, _index.Photos[_current].Id);
    }

    private void RequestPasteEdit()
    {
        if (!CanPasteEdit)
        {
            if (PasteEditFrom is null && CanEdit) ShowToast(L("尚未复制编辑。请在已编辑的照片上按 Ctrl+Shift+C。"));
            return;
        }
        PasteEditRequested?.Invoke(this, _index.Photos[_current].Id);
    }

    /// <summary>Ctrl+Shift+C / Ctrl+Shift+V；处理了返回 true。</summary>
    private bool HandleCopyPasteKeys(VirtualKey key)
    {
        if (key is not (VirtualKey.C or VirtualKey.V)) return false;
        bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl || !shift) return false;
        if (key == VirtualKey.C) RequestCopyEdit(); else RequestPasteEdit();
        return true;
    }

    /// <summary>
    /// 把照片拖到别的程序（docs/design/drag-out.md）：(照片 id, 拖动事件) → 主窗口填数据，返回 false 时不能拖。
    /// 看图模式里图库外的文件不经过这里，直接给原文件。
    /// </summary>
    public Func<long, Microsoft.UI.Xaml.DragStartingEventArgs, bool>? DragOut { get; set; }

    private void ImageHost_DragStarting(UIElement sender, Microsoft.UI.Xaml.DragStartingEventArgs args)
    {
        if (!IsOpen || _closing || _current < 0 || _current >= _index.Count || IsTrashMode || Editor.IsOpen)
        {
            args.Cancel = true;
            return;
        }
        StopLive(immediate: true);
        if (_subjectOpen)
        {
            if (!FillSubjectDrag(args)) args.Cancel = true;
            return;
        }
        if (IsLoose(_current))
        {
            var path = _index.GetFullPath(_current);
            Imaging.DragOut.Fill(args, () => System.Threading.Tasks.Task.FromResult<System.Collections.Generic.IReadOnlyList<Imaging.DragSource>>(
                [new Imaging.DragSource(path, null)]), 1);
            return;
        }
        if (DragOut?.Invoke(_index.Photos[_current].Id, args) != true) args.Cancel = true;
    }

    /// <summary>要分享这张照片（主窗口弹选项、导出到临时文件夹、打开分享面板）。</summary>
    public event EventHandler<long>? ShareRequested;

    private void Share_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit && !IsTrashMode && !IsLoose(_current)) ShareRequested?.Invoke(this, _index.Photos[_current].Id);
    }

    /// <summary>外面改了这张照片的配方（粘贴、撤销）：按新配方重新显示。</summary>
    public void RecipeChangedOutside(long photoId) => AfterRecipeChanged(photoId);
}
