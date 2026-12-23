using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>重复项页面。逻辑在 <see cref="DuplicatesViewModel"/>，这里只管界面事件。</summary>
public sealed partial class DuplicatesPage : UserControl
{
    public DuplicatesPage()
    {
        InitializeComponent();
    }

    public DuplicatesViewModel Vm { get; private set; } = null!;

    /// <summary>点了一张照片：(这一组, 这一张)。主窗口用这一组打开大图。</summary>
    public event EventHandler<(DuplicateGroupItem Group, DuplicateMemberItem Photo)>? PhotoInvoked;

    /// <summary>点了一组的「对比」（docs/design/compare.md）。</summary>
    public event EventHandler<DuplicateGroupItem>? CompareRequested;

    public void Initialize(DuplicatesViewModel vm, ThumbnailService thumbnails)
    {
        Vm = vm;
        DuplicateCard.Thumbnails = thumbnails;
        vm.ResultReady += (_, r) => ShowResult(r.Message, r.CanUndo);
        Bindings.Update();
    }

    /// <summary>每次切到这个页面时调用：用后台分析的最近结果重建列表。</summary>
    public void OnShown()
    {
        if (Vm.IsBusy) return;
        Vm.Load();
    }

    private void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (Vm is null) return;
        var item = sender.SelectedItem;
        Vm.Tab = item == TabIdentical ? DuplicateTab.Identical
               : item == TabVersion ? DuplicateTab.Version
               : item == TabSimilar ? DuplicateTab.Similar
               : DuplicateTab.All;
    }

    private static DuplicateGroupItem? GroupOf(object sender) => (sender as FrameworkElement)?.DataContext as DuplicateGroupItem;

    private async void Merge_Click(object sender, RoutedEventArgs e)
    {
        if (GroupOf(sender) is { } g) await Vm.MergeAsync(g);
    }

    private void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (GroupOf(sender) is { } g) CompareRequested?.Invoke(this, g);
    }

    private async void Ignore_Click(object sender, RoutedEventArgs e)
    {
        if (GroupOf(sender) is { } g) await Vm.IgnoreAsync(g);
    }

    private void Card_Invoked(object? sender, DuplicateMemberItem photo) => PhotoInvoked?.Invoke(this, (photo.Group, photo));

    private async void MergeAll_Click(object sender, RoutedEventArgs e)
    {
        var (groups, photos) = Vm.MergeAllCounts();
        if (groups == 0) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L($"是否合并 {groups:N0} 组「完全相同」的照片？"),
            Content = L($"{photos:N0} 张将移至「最近删除」，{LibraryDatabase.TrashRetentionDays} 天内可恢复。\n\n") +
                      L("合并前将逐字节确认文件完全相同，文件较多时需要几分钟，可随时取消。「不同版本」和「相似」不会被合并。"),
            PrimaryButtonText = L("合并"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await Vm.MergeAllAsync();
    }

    private void CancelBusy_Click(object sender, RoutedEventArgs e) => Vm.CancelBusy();

    private void Refresh_Click(object sender, RoutedEventArgs e) => Vm.Load();

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        ResultBar.IsOpen = false;
        await Vm.UndoAsync();
    }

    private void ShowResult(string message, bool canUndo)
    {
        ResultBar.Message = message;
        UndoButton.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
        ResultBar.IsOpen = true;
    }
}
