using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SmartPhoto.Core.Compare;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.ViewModels;

namespace SmartPhoto;

/// <summary>
/// 对比视图（docs/design/compare.md）：入口（多选栏「对比」/ C、重复项每组「对比」）和操作（收藏、删除、只留这张、撤销）。
/// </summary>
public sealed partial class MainWindow
{
    private void InitializeCompare()
    {
        Compare.Initialize(Vm.Thumbnails, Vm.GetEdit, Vm.FindLiveVideo, Vm.MeasureCompareSharpnessAsync);
        Compare.FavoriteSetter = Vm.SetFavoriteAsync;
        Compare.TrashPhotos = TrashFromCompareAsync;
        Compare.Closed += (_, _) => (TimelineView as UIElement)?.Focus(FocusState.Programmatic);
        DuplicatesPageView.CompareRequested += (_, g) => _ = OpenCompareAsync(g);
        // 对比视图开着时快捷键都给它（格子里放大时焦点会落到别处，见 CompareView.HandleKey）；标题栏的搜索框里打字除外
        Content.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (Compare.IsOpen && !e.Handled && !KeysBelongToTextInput() && Compare.HandleKey(e.Key)) e.Handled = true;
        }), false);
    }

    /// <summary>对比这几张（2–4 张照片；视频、已经删掉的不算）。</summary>
    private async Task OpenCompareAsync(IReadOnlyList<long> ids)
    {
        var photos = await Vm.GetComparePhotosAsync(ids);
        if (photos.Count < CompareLayout.MinPhotos) return;
        Compare.Open(photos);
    }

    /// <summary>重复项的一组：推荐保留的那张 + 最前面几张（组里按推荐顺序排好了）；超过 4 张时底下一排可以换。</summary>
    private async Task OpenCompareAsync(DuplicateGroupItem group)
    {
        var order = new List<long>();
        if (group.Keep is { } keep) order.Add(keep.Photo.Id);
        order.AddRange(group.Members.Select(m => m.Photo.Id).Where(id => !order.Contains(id)));
        var photos = await Vm.GetComparePhotosAsync(order);
        if (photos.Count < CompareLayout.MinPhotos) return;
        Compare.Open(photos.Take(CompareLayout.MaxPhotos).ToList(), photos);
    }

    /// <param name="restoreView">撤销时让对比视图回到删之前的样子（关了的重新打开）。</param>
    private async Task TrashFromCompareAsync(IReadOnlyList<DuplicateCandidate> photos, Action restoreView)
    {
        var ids = photos.Select(p => p.Id).ToList();
        await Vm.TrashAsync(ids);
        var message = L($"已将 {ids.Count:N0} 张移至「最近删除」");
        async Task Undo()
        {
            // 先把格子放回去、再恢复数据库：恢复要写库、刷新整个时间线，后台分析在写库时要等好几秒，
            // 等完再放回去看起来像点了没反应
            // 对比视图已经关了、又打开了大图或放映：只恢复照片，不再盖上去
            if (Compare.IsOpen || (!Viewer.IsOpen && !Slideshow.IsOpen)) restoreView();
            if (Compare.IsOpen) Compare.ShowActionToast(L($"已恢复 {ids.Count:N0} 张"));
            else ShowResult(L($"已恢复 {ids.Count:N0} 张"));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await Vm.RestoreAsync(ids);
            // 慢的话记一笔，以后好查（不是错误）
            if (sw.ElapsedMilliseconds > 2000) App.LogCrash("对比视图撤销：恢复用了很久", new TimeoutException($"{sw.ElapsedMilliseconds} ms"));
        }
        if (Compare.IsOpen) Compare.ShowActionToast(message, L("撤销"), Undo);
        else ShowResult(message, L("撤销"), Undo);
    }

    // ---------------- 多选栏 ----------------

    /// <summary>选中的是 2–4 张照片（没有视频）时「对比」才能点。</summary>
    private void UpdateCompareButton()
    {
        var ids = TimelineView.SelectedIds;
        string? why = null;
        if (ids.Count is < CompareLayout.MinPhotos or > CompareLayout.MaxPhotos) why = L("请选择 2–4 张照片进行对比");
        else
        {
            var set = ids.ToHashSet();
            if (CurrentViewIndex().Photos.Any(p => p.IsVideo && set.Contains(p.Id))) why = L("仅可对比照片，所选项目中包含视频");
        }
        SelCompareButton.IsEnabled = why is null;
        ToolTipService.SetToolTip(SelCompareButton, why ?? L("并排对比所选照片 (C)"));
    }

    private void SelCompare_Click(object sender, RoutedEventArgs e) => CompareSelection();

    private void CompareSelection_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!GridHasKeys || !TimelineView.IsSelecting || _section == Section.Trash) return;
        args.Handled = true;
        CompareSelection();
    }

    /// <summary>选择保留：关掉对比视图回到原来的页面时还是选着的（式样书第 2 节第 5 条）。</summary>
    private void CompareSelection()
    {
        if (!SelCompareButton.IsEnabled) return;
        var set = TimelineView.SelectedIds.ToHashSet();
        // 按时间线上的顺序摆
        var ids = CurrentViewIndex().Photos.Where(p => set.Contains(p.Id)).Select(p => p.Id).ToList();
        _ = OpenCompareAsync(ids);
    }
}
