using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace SmartPhoto;

/// <summary>
/// 贺卡（docs/design/greeting-cards.md）：入口（多选栏「做贺卡」、大图右键「用这张做贺卡」）。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>一张贺卡最多放几张照片（模板的照片框最多 3 个）。</summary>
    private const int CardMaxPhotos = 3;

    private void InitializeCards()
    {
        Cards.Initialize(Vm.Thumbnails, Vm.GetEdit, Vm.FindLiveVideo, Vm.GetFaceBoxes, Vm.GetComparePhotosAsync, CardPickerIds);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Cards.WindowHandle = hwnd;
        Cards.Printing = new Platform.CardPrinting(hwnd, DispatcherQueue);
        Cards.Closed += (_, _) => (TimelineView as UIElement)?.Focus(FocusState.Programmatic);
        // 编辑器开着时快捷键都给它：「换照片」的面板关掉以后焦点可能落到编辑器外面（标题栏的搜索框里打字除外）
        Content.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (Cards.IsOpen && FocusManager.GetFocusedElement(Content.XamlRoot) is not AutoSuggestBox) Cards.HandleKey(e);
        }), false);
        Viewer.CardRequested += (_, id) =>
        {
            Viewer.Close();
            _ = OpenCardsAsync([id]);
        };
        // 大图主体模式的「用在贺卡」：用这张照片做贺卡，贴纸放上去（docs/design/subject-cutout.md 第 9 节）
        Viewer.StickerCardRequested += async (_, e) =>
        {
            Viewer.Close();
            await OpenCardsAsync([e.PhotoId]);
            if (Cards.IsOpen) Cards.AddSticker(e.Sticker);
        };
        // 卡通化模型下载完：下载要很久，对话框多半早就关了
        ViewModels.CartoonModelInstaller.Instance.Finished += error =>
        {
            var text = error is null ? L("卡通化模型已就绪，可在大图的右键菜单中使用「卡通化」。") : L($"卡通化模型下载失败：{error}");
            if (Viewer.IsOpen) Viewer.ShowMessage(text); else ShowResult(text);
        };
        Viewer.OpenSettingsRequested += (_, _) =>
        {
            Viewer.Close();
            NavSettings.IsChecked = true;
        };
    }

    /// <summary>「换照片」里列出来的：当前页面里的照片（不含视频），新的在前。</summary>
    private IReadOnlyList<long> CardPickerIds() =>
        CurrentViewIndex().Photos.Where(p => !p.IsVideo && !p.IsTrashed)
            .OrderByDescending(p => p.TakenAtTicks).Select(p => p.Id).Take(240).ToList();

    private async Task OpenCardsAsync(IReadOnlyList<long> ids)
    {
        var photos = await Vm.GetComparePhotosAsync(ids);
        if (photos.Count == 0) return;
        Cards.Open(photos.Take(CardMaxPhotos).ToList());
    }

    /// <summary>左侧栏的「做贺卡」：打开贺卡编辑器，框是空的（点框从当前页面的照片里挑）。</summary>
    private void NavCard_Click(object sender, RoutedEventArgs e)
    {
        if (Cards.IsOpen) return;
        Cards.Open([]);
    }

    /// <summary>选中的照片（视频不算）有 1–3 张时「做贺卡」才能点。</summary>
    private void UpdateCardButton()
    {
        var set = TimelineView.SelectedIds.ToHashSet();
        int photos = CurrentViewIndex().Photos.Count(p => !p.IsVideo && set.Contains(p.Id));
        string? why = photos switch
        {
            0 when set.Count > 0 => L("仅照片可用于制作贺卡，所选项目均为视频"),
            0 => L("请选择 1–3 张照片以制作贺卡"),
            > CardMaxPhotos => L("每张贺卡最多可放置 3 张照片"),
            _ => null,
        };
        SelCardButton.IsEnabled = why is null;
        ToolTipService.SetToolTip(SelCardButton, why ?? (photos < set.Count ? L("用所选照片制作贺卡（不含视频）") : L("用所选照片制作贺卡")));
    }

    private void SelCard_Click(object sender, RoutedEventArgs e)
    {
        if (!SelCardButton.IsEnabled) return;
        var set = TimelineView.SelectedIds.ToHashSet();
        // 按时间线上的顺序放进框
        var ids = CurrentViewIndex().Photos.Where(p => !p.IsVideo && set.Contains(p.Id)).Select(p => p.Id).ToList();
        _ = OpenCardsAsync(ids);
    }
}
