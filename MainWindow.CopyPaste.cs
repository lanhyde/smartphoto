using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;

namespace SmartPhoto;

/// <summary>拷贝编辑 / 粘贴编辑（docs/design/copy-paste-edits.md）：大图右键和快捷键、多选「调整」菜单、撤销提示。</summary>
public sealed partial class MainWindow
{
    private void InitializeCopyPaste()
    {
        Viewer.CopyEditRequested += async (_, id) => await CopyLookAsync(id, fromViewer: true);
        Viewer.PasteEditRequested += async (_, id) => await PasteLookAsync([id], fromViewer: true);
        Viewer.ShareRequested += async (_, id) => await ShareAsync([id], fromViewer: true);
        // 拖出到其他程序（docs/design/drag-out.md）：最近删除里的不能拖
        TimelineView.DragOut = (ids, args) =>
        {
            if (_section == Section.Trash || ids.Count == 0) return false;
            Imaging.DragOut.Fill(args, () => Vm.GetDragSourcesAsync(ids), ids.Count);
            return true;
        };
        Viewer.DragOut = (id, args) =>
        {
            Imaging.DragOut.Fill(args, () => Vm.GetDragSourcesAsync([id]), 1);
            return true;
        };
    }

    /// <summary>多选「调整」菜单里加的几项（SelAdjustMenu_Opening 调）。</summary>
    private void AddCopyPasteItems(MenuFlyout menu, IReadOnlyCollection<long> ids)
    {
        bool copy = ids.Count == 1 && Vm.Timeline.IndexOf(ids.First()) is var i and >= 0 && Vm.Timeline.Photos[i].IsEdited;
        bool paste = Vm.CopiedLook is not null && ids.Count > 0;
        if (!copy && !paste) return;
        menu.Items.Add(new MenuFlyoutSeparator());
        if (copy)
        {
            var item = new MenuFlyoutItem { Text = L("复制编辑"), Icon = new FontIcon { Glyph = "" } };
            item.Click += async (_, _) => await CopyLookAsync(ids.First(), fromViewer: false);
            menu.Items.Add(item);
        }
        if (paste)
        {
            var from = string.IsNullOrEmpty(Vm.CopiedLookFrom) ? "" : L($"（来自 {Vm.CopiedLookFrom}）");
            var item = new MenuFlyoutItem { Text = L($"粘贴编辑到 {ids.Count:N0} 项{from}"), Icon = new FontIcon { Glyph = "" } };
            var list = ids.ToList();
            item.Click += async (_, _) => await PasteLookAsync(list, fromViewer: false);
            menu.Items.Add(item);
        }
    }

    private async Task CopyLookAsync(long id, bool fromViewer)
    {
        try
        {
            bool ok = await Vm.CopyLookAsync(id);
            Viewer.PasteEditFrom = Vm.CopiedLook is null ? null : Vm.CopiedLookFrom ?? "";
            var msg = ok ? L("已复制编辑（包括调整和滤镜，不包括裁剪和旋转）") : L("此照片未调整颜色或应用滤镜，无可复制的编辑。");
            if (fromViewer && Viewer.IsOpen) Viewer.ShowMessage(msg);
            else ShowResult(msg);
        }
        catch (Exception ex) { App.LogCrash("拷贝编辑", ex); }
    }

    private async Task PasteLookAsync(IReadOnlyCollection<long> ids, bool fromViewer)
    {
        try
        {
            var (result, notApplicable) = await Vm.PasteLookAsync(ids);
            foreach (var (id, _) in result.Applied) Viewer.RecipeChangedOutside(id);
            int n = result.Applied.Count;
            var skipped = new List<string>();
            if (notApplicable > 0) skipped.Add(L($"{notApplicable:N0} 项不在图库中"));
            if (result.Skipped > 0) skipped.Add(L($"{result.Skipped:N0} 张的编辑由更新版本的程序创建"));
            var tail = skipped.Count > 0 ? L($"（跳过：{string.Join(L("，"), skipped)}）") : "";
            if (n == 0)
            {
                var none = L($"无需更改：效果已相同{tail}");
                if (fromViewer && Viewer.IsOpen) Viewer.ShowMessage(none); else ShowResult(none);
                return;
            }

            var message = ids.Count == 1 && n == 1 ? L($"已粘贴编辑{tail}") : L($"已粘贴编辑到 {n:N0} 项{tail}");
            Func<Task> undo = async () =>
            {
                await Vm.UndoPasteLookAsync(result);
                foreach (var (id, _) in result.Applied) Viewer.RecipeChangedOutside(id);
                if (Viewer.IsOpen) Viewer.ShowMessage(L("已撤销"));
                else ShowResult(L("已撤销"));
            };
            if (fromViewer && Viewer.IsOpen)
            {
                Viewer.ShowActionToast(message, L("撤销"), undo);
                return;
            }
            EndSelection();
            ShowResult(message, L("撤销"), undo);
        }
        catch (Exception ex) { App.LogCrash("粘贴编辑", ex); }
    }
}
