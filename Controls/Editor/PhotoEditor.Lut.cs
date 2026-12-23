using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 滤镜页里「我的 LUT」（docs/design/lut-histogram.md）：导入 .cube、小样、右键删除；
/// 照片用的 LUT 不在这台电脑上时给一句提示。LUT 本身在 <see cref="LutCache.Library"/> 里。
/// </summary>
public sealed partial class PhotoEditor
{
    /// <summary>按库里现在的 LUT 重做「我的 LUT」那一排按钮（导入、删除之后）。</summary>
    private void RebuildLutButtons()
    {
        _filterButtons.RemoveAll(b => Filters.IsLut(b.Id));
        LutGrid.Children.Clear();
        var entries = LutCache.Library?.List() ?? [];
        foreach (var e in entries)
        {
            var button = MakeFilterButton(e.FilterName, e.Name);
            var delete = new MenuFlyoutItem { Text = L("删除此 LUT"), Icon = new FontIcon { Glyph = "" } };
            delete.Click += (_, _) => DeleteLut(e);
            button.ContextFlyout = new MenuFlyout { Items = { delete } };
            LutGrid.Children.Add(button);
        }
        LutGrid.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateFilterSelection();
        UpdateMissingLut();
    }

    /// <summary>照片用的 LUT 不在库里（换了电脑、删掉了）：提示重新导入。</summary>
    private void UpdateMissingLut()
    {
        if (Filters.LutId(_recipe.Filter.Name) is { } id && LutCache.Library?.Load(id) is null)
            ShowLutMessage(L("此照片使用的 LUT 不在本机上，当前按无滤镜显示。重新导入同一个 .cube 文件即可恢复。"));
        else if (LutMessageText.Tag is "missing")
            LutMessageText.Visibility = Visibility.Collapsed;
    }

    private void ShowLutMessage(string text, bool missing = true)
    {
        LutMessageText.Text = text;
        LutMessageText.Tag = missing ? "missing" : "info";
        LutMessageText.Visibility = Visibility.Visible;
    }

    private async void ImportLut_Click(object sender, RoutedEventArgs e)
    {
        if (LutCache.Library is not { } library || XamlRoot is null) return;
        IReadOnlyList<string> paths;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add(".cube");
            paths = (await picker.PickMultipleFilesAsync()).Select(f => f.Path).ToList();
        }
        catch (Exception ex)
        {
            ShowLutMessage(L($"无法打开文件对话框：{ex.Message}"), missing: false);
            return;
        }
        if (paths.Count == 0) return;

        var imported = new List<LutEntry>();
        var failed = new List<string>();
        foreach (var path in paths)
        {
            try { imported.Add(await System.Threading.Tasks.Task.Run(() => library.Import(path))); }
            catch (Exception ex) when (ex is FormatException or System.IO.IOException or UnauthorizedAccessException)
            {
                failed.Add(L($"{System.IO.Path.GetFileName(path)}：{ex.Message}"));
            }
        }
        LutCache.Invalidate();
        RebuildLutButtons();
        RefreshFilterPreviews();
        Preview.Invalidate();   // 照片用的 LUT 刚导进来：马上按它显示

        if (failed.Count > 0)
            ShowLutMessage(L($"有 {failed.Count} 个未导入：\n{string.Join("\n", failed)}"), missing: false);
        else if (imported.Count > 0)
        {
            // 导入一个：直接套上
            if (imported.Count == 1 && _recipe.Filter.Name != imported[0].FilterName)
            {
                Apply(null, _recipe with { Filter = new FilterSettings { Name = imported[0].FilterName, Intensity = 1 } });
                SyncControls();
                Changed();
            }
            ShowLutMessage(imported.Count == 1 ? L($"已导入「{imported[0].Name}」") : L($"已导入 {imported.Count} 个 LUT"), missing: false);
        }
    }

    private async void DeleteLut(LutEntry entry)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = L($"是否删除 LUT「{entry.Name}」？"),
            Content = L("使用它的照片将按无滤镜显示；之后重新导入同一个 .cube 文件即可恢复。"),
            PrimaryButtonText = L("删除"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { LutCache.Library?.Delete(entry.Id); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            ShowLutMessage(L($"删除失败：{ex.Message}"), missing: false);
            return;
        }
        LutCache.Invalidate();
        RebuildLutButtons();
        RefreshFilterPreviews();
        Preview.Invalidate();
    }
}
