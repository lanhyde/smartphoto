using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Import;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>从手机导入页。逻辑在 <see cref="ImportViewModel"/>，这里只管界面事件。</summary>
public sealed partial class ImportPage : UserControl
{
    private WindowId _windowId;
    private bool _syncingPicker;

    public ImportPage()
    {
        InitializeComponent();
    }

    public ImportViewModel Vm { get; private set; } = null!;

    public void Initialize(ImportViewModel vm, WindowId windowId)
    {
        Vm = vm;
        _windowId = windowId;
        DaysSource.Source = vm.Days;
        vm.PropertyChanged += Vm_PropertyChanged;
        vm.Devices.CollectionChanged += (_, _) => DevicePicker.Visibility = vm.Devices.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        vm.ResultReady += (_, r) => ShowResult(r.Message, r.Success);
        vm.Days.CollectionChanged += (_, _) => KeepTopWhileListing();
        Grid.Loaded += (_, _) => HookScroller();
        Bindings.Update();
        ApplyState();
    }

    // ---------------- 列出时停在最上面 ----------------
    // 4 个文件夹并行读，较新的月份可能后读完、插到当前看到的内容上面；GridView 的滚动锚定会把视图往下推，
    // 打开时就停在了中间。没手动滚过之前，一直停在最上面（最新的照片）。

    private ScrollViewer? _scroller;
    private bool _userScrolled;

    private void HookScroller()
    {
        if (_scroller is not null) return;
        _scroller = FindScroller(Grid);
        if (_scroller is null) return;
        // 拖滚动条、触摸是中间态；滚轮在 PointerWheelChanged 里
        _scroller.ViewChanged += (_, e) => { if (e.IsIntermediate) _userScrolled = true; };
        _scroller.AddHandler(PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => _userScrolled = true), true);
    }

    private void KeepTopWhileListing()
    {
        if (!Vm.IsListing) return;
        if (Vm.Days.Count == 0) _userScrolled = false;   // 换了设备 / 重新列
        HookScroller();   // 网格一开始是隐藏的，模板还没加载：显示出来以后才找得到里面的 ScrollViewer
        if (_userScrolled || _scroller is null) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => { if (!_userScrolled) _scroller?.ChangeView(null, 0, null, disableAnimation: true); });
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            if (FindScroller(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>每次切到导入页时调用：重新找设备（同一台已经列过的不会重列）。</summary>
    public Task OnShownAsync()
    {
        Vm.ReloadSettings();
        return Vm.RefreshDevicesAsync();
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImportViewModel.State)) ApplyState();
        if (e.PropertyName == nameof(ImportViewModel.SelectedDevice))
        {
            _syncingPicker = true;
            DevicePicker.SelectedItem = Vm.SelectedDevice;
            _syncingPicker = false;
        }
    }

    private void ApplyState()
    {
        var s = Vm.State;
        bool grid = s == ImportPageState.Ready;
        Grid.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        MessagePanel.Visibility = grid ? Visibility.Collapsed : Visibility.Visible;
        MessageRing.IsActive = s == ImportPageState.Loading;
        MessageRing.Visibility = s == ImportPageState.Loading ? Visibility.Visible : Visibility.Collapsed;
        MessageIcon.Visibility = s == ImportPageState.Loading ? Visibility.Collapsed : Visibility.Visible;
        MessageIcon.Glyph = s switch
        {
            ImportPageState.NeedsPermission => "",   // 锁
            ImportPageState.Error => "",             // 警告
            _ => "",                                  // 手机
        };
    }

    private void DevicePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPicker) return;
        if (DevicePicker.SelectedItem is WpdDeviceSource d && d != Vm.SelectedDevice) Vm.SelectedDevice = d;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Vm.RefreshDevicesAsync();

    private void SelectAllNew_Click(object sender, RoutedEventArgs e) => Vm.SelectAllNew();

    private void SelectNone_Click(object sender, RoutedEventArgs e) => Vm.SelectNone();

    private void SelectDay_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ImportDayGroup day) Vm.SelectDay(day);
    }

    private void Grid_ItemClick(object sender, ItemClickEventArgs e) => (e.ClickedItem as ImportItem)?.Toggle();

    /// <summary>格子出现 / 被回收：按需读缩略图（MTP 上每张约 80 ms，不能一次全读）。</summary>
    private void Grid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not ImportItem item) return;
        if (args.InRecycleQueue)
        {
            item.IsRealized = false;
            return;
        }
        item.IsRealized = true;
        Vm.EnsureThumbnail(item);
    }

    private async void ChangeRoot_Click(object sender, RoutedEventArgs e) => await PickRootAsync();

    private async Task<bool> PickRootAsync()
    {
        var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        var result = await picker.PickSingleFolderAsync();
        if (result is null) return false;
        Vm.SetImportRoot(result.Path);
        return true;
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        // 第一次导入：确认目标文件夹（式样书：默认「图片\SmartPhoto」，之后记住）
        if (!AppSettings.ImportRootConfirmed)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
                Title = L("导入到何处？"),
                Content = L($"照片将按「年\\月」存放到\n{Vm.ImportRoot}\n\n此文件夹将自动添加到图库。之后可在导入页面顶部点击「更改」进行修改。"),
                PrimaryButtonText = L("导入到此处"),
                SecondaryButtonText = L("选择其他文件夹…"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            var answer = await dialog.ShowAsync();
            if (answer == ContentDialogResult.None) return;
            if (answer == ContentDialogResult.Secondary && !await PickRootAsync()) return;
            if (answer == ContentDialogResult.Primary) Vm.SetImportRoot(Vm.ImportRoot);
        }
        ResultBar.IsOpen = false;
        await Vm.ImportAsync(ConfirmDeleteAsync);
    }

    /// <summary>导入后删除的二次确认（默认按钮是「不删除」）。</summary>
    private async Task<bool> ConfirmDeleteAsync(string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L($"是否从「{Vm.SelectedDevice?.DisplayName ?? L("手机")}」删除？"),
            Content = message,
            PrimaryButtonText = L("从手机删除"),
            CloseButtonText = L("不删除"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void CancelImport_Click(object sender, RoutedEventArgs e) => Vm.CancelImport();

    private void ShowResult(string message, bool success)
    {
        ResultBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
    }
}
