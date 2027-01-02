using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Localization;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>
/// 设置页：照片文件夹（添加 / 移除 / 重新扫描）、诊断（扫描和缩略图统计、缓存、数据库路径、崩溃日志）、
/// 索引列表（调试用）。这些原来都摆在首页上，首页现在只放照片。
/// </summary>
public sealed partial class SettingsView : UserControl
{
    private WindowId _windowId;

    public SettingsView()
    {
        InitializeComponent();
        Tabs.SelectedItem = FoldersTab;
    }

    public MainViewModel Vm { get; private set; } = null!;
    public CartoonModelInstaller Cartoon => CartoonModelInstaller.Instance;

    public void Initialize(MainViewModel vm, WindowId windowId)
    {
        Vm = vm;
        _windowId = windowId;
        Bindings.Update();
        _syncingSidecar = true;
        SidecarSwitch.IsOn = Vm.SaveSidecars;
        _syncingSidecar = false;
        ColorModeButtons.SelectedIndex = AppSettings.ColorMode;
        SceneModelLink.NavigateUri = new Uri(MainViewModel.SceneModelPageUrl);
        RetouchModelLink.NavigateUri = new Uri(MainViewModel.RetouchModelPageUrl);
        CutoutModelLink.NavigateUri = new Uri(MainViewModel.CutoutModelPageUrl);
        ColorizeModelLink.NavigateUri = new Uri(MainViewModel.ColorizeModelPageUrl);
        CartoonModelLink.NavigateUri = new Uri(CartoonModelInstaller.PageUrl);
        ToolTipService.SetToolTip(CartoonImportButton,
            L("无法下载时：请在 Hugging Face 的模型包页面手动下载以下文件，放入同一文件夹，然后从此处导入。") + "\n\n" + CartoonModelInstaller.FileNames);
        Cartoon.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CartoonModelInstaller.Installed) or nameof(CartoonModelInstaller.Busy)) _ = UpdateCartoonModelUiAsync();
        };
        Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.SceneModelInstalled) or nameof(MainViewModel.SceneModelBusy)) UpdateSceneModelUi();
            if (e.PropertyName is nameof(MainViewModel.RetouchModelInstalled) or nameof(MainViewModel.RetouchModelBusy)) UpdateRetouchModelUi();
            if (e.PropertyName is nameof(MainViewModel.CutoutModelInstalled) or nameof(MainViewModel.CutoutModelBusy)) UpdateCutoutModelUi();
            if (e.PropertyName is nameof(MainViewModel.ColorizeModelInstalled) or nameof(MainViewModel.ColorizeModelBusy)) UpdateColorizeModelUi();
        };
    }

    // ---------------- 外观 ----------------

    /// <summary>颜色模式改了（0 跟随系统 / 1 浅色 / 2 深色）。设置已保存，窗口负责立即换主题。</summary>
    public event EventHandler<int>? ColorModeChanged;

    private void ColorMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int mode = ColorModeButtons.SelectedIndex;
        if (mode < 0 || mode == AppSettings.ColorMode) return;
        AppSettings.ColorMode = mode;
        ColorModeChanged?.Invoke(this, mode);
    }

    // ---------------- 照片旁边的 sidecar ----------------

    private bool _syncingSidecar;

    private async void SidecarSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingSidecar) return;
        bool on = SidecarSwitch.IsOn;
        try
        {
            await Vm.SetSaveSidecarsAsync(on);
            if (!on && await Task.Run(Vm.CountWrittenSidecars) is var n and > 0)
                await ShowMessageAsync(L("已关闭"), L($"此后不再写入或读取。照片旁已有的 {n:N0} 个 .smartphoto.json 文件保留在原处，未删除。"));
        }
        catch (Exception ex) { App.LogCrash("sidecar 开关", ex); }
    }

    private async Task UpdateSidecarStatusAsync()
    {
        try { SidecarStatusText.Text = await Task.Run(Vm.SidecarStatus); }
        catch (Exception ex) { SidecarStatusText.Text = ex.Message; }
    }

    // ---------------- LocalSend 无线接收（docs/design/localsend.md） ----------------

    private bool _syncingLocalSend, _localSendHooked;

    private void UpdateLocalSend()
    {
        if (!_localSendHooked)
        {
            _localSendHooked = true;
            Vm.LocalSend.StatusChanged += () => DispatcherQueue.TryEnqueue(UpdateLocalSend);
        }
        _syncingLocalSend = true;
        LocalSendSwitch.IsOn = AppSettings.LocalSendEnabled;
        _syncingLocalSend = false;
        var ls = Vm.LocalSend;
        LocalSendStatusText.Text = ls.Status ?? L("已关闭：手机上的 LocalSend 无法发现此电脑。");
        LocalSendStatusText.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
            AppSettings.LocalSendEnabled && !ls.IsRunning ? "SystemFillColorCautionBrush" : "AppTextSecondaryBrush"];

        LocalSendTrustedList.Children.Clear();
        var trusted = AppSettings.LocalSendTrusted;
        LocalSendNoTrustedText.Visibility = trusted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (fingerprint, alias) in trusted)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock { Text = alias, VerticalAlignment = VerticalAlignment.Center };
            ToolTipService.SetToolTip(name, fingerprint);
            row.Children.Add(name);
            var remove = new Button { Content = L("移除") };
            Grid.SetColumn(remove, 1);
            remove.Click += (_, _) => { Platform.LocalSendService.Untrust(fingerprint); UpdateLocalSend(); };
            row.Children.Add(remove);
            LocalSendTrustedList.Children.Add(row);
        }
    }

    private async void LocalSendSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingLocalSend) return;
        bool on = LocalSendSwitch.IsOn;
        AppSettings.LocalSendEnabled = on;
        if (on) await Vm.LocalSend.StartAsync();
        else Vm.LocalSend.Stop();
        UpdateLocalSend();
    }

    // ---------------- 用途（docs/design/update-and-purpose.md 第 4、5 节） ----------------

    private bool _syncingPurpose;

    /// <summary>选了另一种用途（true = 简单）。主窗口去换；要先问功能、又取消了的，由 <see cref="ApplyPurpose"/> 选回来。</summary>
    public event EventHandler<bool>? PurposeRequested;

    /// <summary>跟着现在的用途：选中哪一个，哪些页和哪几块显示。</summary>
    public void ApplyPurpose()
    {
        _syncingPurpose = true;
        PurposeButtons.SelectedIndex = AppPurpose.IsSimple ? 1 : 0;
        _syncingPurpose = false;
        var full = AppPurpose.IsFull ? Visibility.Visible : Visibility.Collapsed;
        OcrTab.Visibility = PeopleTab.Visibility = MapTab.Visibility = SceneSection.Visibility = full;
        SearchTab.Content = AppPurpose.IsFull ? L("搜索") : L("AI 模型");   // 简单用途里这一页只剩编辑器用的模型
        CartoonPanel.Visibility = Imaging.CartoonService.IsAvailable ? full : Visibility.Collapsed;
    }

    private void Purpose_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPurpose || Vm is null || PurposeButtons.SelectedIndex < 0) return;
        bool simple = PurposeButtons.SelectedIndex == 1;
        if (simple != AppPurpose.IsSimple) PurposeRequested?.Invoke(this, simple);
    }

    private void Tabs_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var item = sender.SelectedItem;
        FoldersPanel.Visibility = item == FoldersTab ? Visibility.Visible : Visibility.Collapsed;
        AppearancePanel.Visibility = item == AppearanceTab ? Visibility.Visible : Visibility.Collapsed;
        DefaultAppPanel.Visibility = item == DefaultAppTab ? Visibility.Visible : Visibility.Collapsed;
        ImportPanel.Visibility = item == ImportTab ? Visibility.Visible : Visibility.Collapsed;
        if (item == ImportTab) ImportRootText.Text = AppSettings.ImportRoot;
        LocalSendPanel.Visibility = item == LocalSendTab ? Visibility.Visible : Visibility.Collapsed;
        if (item == LocalSendTab) UpdateLocalSend();
        if (item == DiagnosticsTab) { _ = UpdateImportHistoryAsync(); _ = UpdateSidecarStatusAsync(); UpdateAddressBookText(); UpdateLanguageStatus(); }
        DiagnosticsPanel.Visibility = item == DiagnosticsTab ? Visibility.Visible : Visibility.Collapsed;
        OcrPanel.Visibility = item == OcrTab ? Visibility.Visible : Visibility.Collapsed;
        PeoplePanel.Visibility = item == PeopleTab ? Visibility.Visible : Visibility.Collapsed;
        if (item == PeopleTab) SyncPeopleSwitch();
        SearchPanel.Visibility = item == SearchTab ? Visibility.Visible : Visibility.Collapsed;
        if (item == SearchTab) { LookupWikiCheck.IsChecked = AppSettings.LookupWikipediaButton; SyncSceneSwitch(); UpdateSceneModelUi(); Vm.RefreshRetouchModelState(); UpdateRetouchModelUi(); Vm.RefreshCutoutModelState(); UpdateCutoutModelUi(); Vm.RefreshColorizeModelState(); UpdateColorizeModelUi(); if (Imaging.CartoonService.IsAvailable) { Cartoon.Refresh(); _ = UpdateCartoonModelUiAsync(); } }
        MapPanel.Visibility = item == MapTab ? Visibility.Visible : Visibility.Collapsed;
        if (item == MapTab)
        {
            _syncingMapMode = true;
            // 还没问过（没打开过地图）时两个都不选；打开地图时会问
            MapModeButtons.SelectedIndex = AppSettings.MapOnline switch { true => 0, false => 1, null => -1 };
            _syncingMapMode = false;
        }
        if (item == OcrTab) BuildOcrLanguageList();
        IndexPanel.Visibility = item == IndexTab ? Visibility.Visible : Visibility.Collapsed;
        AboutPanel.Visibility = item == AboutTab ? Visibility.Visible : Visibility.Collapsed;
        if (item == AboutTab) ShowAbout();
        if (item == AppearanceTab) BuildLanguageList();
    }

    // ---------------- 界面语言（docs/design/i18n-setup-wizard.md 第 2 节、第 3.5 节） ----------------

    private bool _syncingLanguage;

    private void BuildLanguageList()
    {
        _syncingLanguage = true;
        LanguageBox.Items.Clear();
        var stored = AppSettings.UiLanguage ?? Loc.Language;
        var langs = Loc.Supported.ToList();
#if DEBUG
        langs.Add((Loc.PseudoLanguage, L("伪语言（调试用）")));
#endif
        foreach (var (tag, name) in langs)
        {
            var item = new ComboBoxItem { Content = name, Tag = tag };
            LanguageBox.Items.Add(item);
            if (tag == stored) LanguageBox.SelectedItem = item;
        }
        _syncingLanguage = false;
        LanguageRestartPanel.Visibility = stored != Loc.Language ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLanguage || LanguageBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        AppSettings.UiLanguage = tag;
        // 选回正在用的语言：不用重新打开
        LanguageRestartPanel.Visibility = tag != Loc.Language ? Visibility.Visible : Visibility.Collapsed;
    }

    private const int MissingShown = 300;

    private void UpdateLanguageStatus()
    {
        var name = Loc.Supported.FirstOrDefault(s => s.Tag == Loc.Language).NativeName ?? Loc.Language;
        var missing = Loc.Missing.OrderBy(k => k, StringComparer.Ordinal).ToList();
        LanguageStatusText.Text = Loc.Language == Loc.Source || Loc.Language == Loc.PseudoLanguage
            ? L($"{name}（{Loc.Language}）：界面文字原本即为此语言，无需翻译表。")
            : L($"{name}（{Loc.Language}）：翻译表共 {Loc.Count:N0} 句；本次启动后用到但未翻译（显示为中文）的有 {missing.Count:N0} 句。");
        bool any = missing.Count > 0;
        MissingTranslationsText.Visibility = CopyMissingButton.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        MissingTranslationsText.Text = string.Join("\n", missing.Take(MissingShown))
            + (missing.Count > MissingShown ? L($"\n……另有 {missing.Count - MissingShown:N0} 句（「复制」将复制全部）") : "");
    }

    private void CopyMissing_Click(object sender, RoutedEventArgs e)
    {
        var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
        data.SetText(string.Join(Environment.NewLine, Loc.Missing.OrderBy(k => k, StringComparer.Ordinal)));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
    }

    private void RestartNow_Click(object sender, RoutedEventArgs e) => RestartRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>「现在重新打开」：主窗口先看有没有正在做的事，再重新打开。</summary>
    public event EventHandler? RestartRequested;

    // ---------------- 人物与宠物（docs/design/people-pets.md 第 7 节） ----------------

    private bool _syncingPeople;

    private void SyncPeopleSwitch()
    {
        _syncingPeople = true;
        PeopleSwitch.IsOn = Vm.PeopleEnabled;
        _syncingPeople = false;
    }

    private async void PeopleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingPeople) return;
        bool on = PeopleSwitch.IsOn;
        try
        {
            if (!on)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
                    Title = L("是否关闭人物识别？"),
                    Content = L("将删除全部人脸、宠物数据和已设置的名字。重新开启后需要从头识别，名字也需重新设置。"),
                    PrimaryButtonText = L("关闭并删除"),
                    CloseButtonText = L("取消"),
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) { SyncPeopleSwitch(); return; }
            }
            PeopleSwitch.IsEnabled = false;
            await Vm.SetPeopleEnabledAsync(on);
        }
        catch (Exception ex) { App.LogCrash("人物识别开关", ex); }
        finally
        {
            PeopleSwitch.IsEnabled = true;
            SyncPeopleSwitch();
        }
    }

    // ---------------- 搜索：按照片内容搜索（docs/design/scene-search.md 第 7 节） ----------------

    private void LookupWikiCheck_Click(object sender, RoutedEventArgs e) =>
        AppSettings.LookupWikipediaButton = LookupWikiCheck.IsChecked == true;

    private bool _syncingScene;

    private void SyncSceneSwitch()
    {
        _syncingScene = true;
        SceneSwitch.IsOn = Vm.SceneSearchEnabled;
        _syncingScene = false;
    }

    /// <summary>按模型包的状态显示按钮：没下载时「下载」「从文件导入」，下载中「取消」，关着且已下载时「删除模型包」。</summary>
    private void UpdateSceneModelUi()
    {
        bool busy = Vm.SceneModelBusy, installed = Vm.SceneModelInstalled;
        SceneModelProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SceneDownloadButton.Content = L($"下载（{MainViewModel.SceneModelSizeText}）");
        SceneDownloadButton.Visibility = !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
        SceneImportButton.Visibility = !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
        SceneCancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SceneDeleteButton.Visibility = !busy && installed && !Vm.SceneSearchEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SceneSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingScene) return;
        bool on = SceneSwitch.IsOn;
        try
        {
            if (!on)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
                    Title = L("是否关闭按内容搜索？"),
                    Content = L("将删除所有照片的内容分析结果，搜索时仅按地名、文件夹名、照片中的文字和名字查找。重新开启后需要从头分析（模型包将保留，可单独删除）。"),
                    PrimaryButtonText = L("关闭并删除"),
                    CloseButtonText = L("取消"),
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) { SyncSceneSwitch(); return; }
            }
            SceneSwitch.IsEnabled = false;
            await Vm.SetSceneSearchEnabledAsync(on);
        }
        catch (Exception ex) { App.LogCrash("按内容搜索开关", ex); }
        finally
        {
            SceneSwitch.IsEnabled = true;
            SyncSceneSwitch();
            UpdateSceneModelUi();
        }
    }

    private async void SceneDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var error = await Vm.DownloadSceneModelsAsync();
            if (error is not null)
                await ShowMessageAsync(L("模型包下载失败"),
                    L($"{error}\n\n再次点击「下载」将从中断处继续下载。如果始终无法下载，可在模型包页面手动下载以下文件，然后使用「从文件导入」。"));
        }
        catch (Exception ex) { App.LogCrash("下载模型包", ex); }
    }

    private async void SceneImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.Downloads };
            var result = await picker.PickSingleFolderAsync();
            if (result is null) return;
            var error = await Vm.ImportSceneModelsAsync(result.Path);
            if (error is not null) await ShowMessageAsync(L("模型包导入失败"), error);
        }
        catch (Exception ex) { App.LogCrash("导入模型包", ex); }
    }

    private void SceneCancel_Click(object sender, RoutedEventArgs e) => Vm.CancelSceneModelJob();

    private async void SceneDelete_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
                Title = L("是否删除模型包？"),
                Content = L($"将删除按内容搜索使用的模型包（{MainViewModel.SceneModelSizeText}）。重新开启按内容搜索时需要重新下载。"),
                PrimaryButtonText = L("删除"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var error = await Vm.DeleteSceneModelsAsync();
            if (error is not null) await ShowMessageAsync(L("模型包删除失败"), error);
        }
        catch (Exception ex) { App.LogCrash("删除模型包", ex); }
    }

    // ---------------- 修补模型（docs/design/retouch.md） ----------------

    private void UpdateRetouchModelUi()
    {
        bool busy = Vm.RetouchModelBusy, installed = Vm.RetouchModelInstalled;
        RetouchModelProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RetouchDownloadButton.Content = L($"下载（{MainViewModel.RetouchModelSizeText}）");
        RetouchDownloadButton.Visibility = !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
        // 模型还没上传到 Hugging Face（地址没锁到提交）时下载不了，只能导入
        RetouchDownloadButton.IsEnabled = MainViewModel.RetouchModelCanDownload;
        ToolTipService.SetToolTip(RetouchDownloadButton, MainViewModel.RetouchModelCanDownload ? null : L("下载地址尚未就绪，请改用「从文件导入」"));
        RetouchImportButton.Visibility = !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
        RetouchCancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RetouchDeleteButton.Visibility = !busy && installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RetouchDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var error = await Vm.DownloadRetouchModelsAsync();
            if (error is not null)
                await ShowMessageAsync(L("修补模型下载失败"),
                    L($"{error}\n\n再次点击「下载」将从中断处继续下载。如果始终无法下载，可在模型页面手动下载以下两个文件，然后使用「从文件导入」。"));
        }
        catch (Exception ex) { App.LogCrash("下载修补模型", ex); }
    }

    private async void RetouchImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.Downloads };
            var result = await picker.PickSingleFolderAsync();
            if (result is null) return;
            var error = await Vm.ImportRetouchModelsAsync(result.Path);
            if (error is not null) await ShowMessageAsync(L("修补模型导入失败"), error);
        }
        catch (Exception ex) { App.LogCrash("导入修补模型", ex); }
    }

    private void RetouchCancel_Click(object sender, RoutedEventArgs e) => Vm.CancelRetouchModelJob();

    private async void RetouchDelete_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
                Title = L("是否删除修补模型？"),
                Content = L($"将删除修补使用的模型（{MainViewModel.RetouchModelSizeText}）。已修补的照片仍会保留；没有模型时将以程序内置的修补方式显示（大面积区域效果稍差），重新下载后即可恢复。"),
                PrimaryButtonText = L("删除"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var error = await Vm.DeleteRetouchModelsAsync();
            if (error is not null) await ShowMessageAsync(L("修补模型删除失败"), error);
        }
        catch (Exception ex) { App.LogCrash("删除修补模型", ex); }
    }

    // ---------------- 上色模型（docs/design/colorize.md） ----------------

    private void UpdateColorizeModelUi()
    {
        bool busy = Vm.ColorizeModelBusy, installed = Vm.ColorizeModelInstalled;
        ColorizeModelProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ColorizeDownloadButton.Content = L($"下载（{MainViewModel.ColorizeModelSizeText}）");
        ColorizeDownloadButton.Visibility = !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
        // 模型还没上传到 Hugging Face（地址没锁到提交）时下载不了，只能导入
        ColorizeDownloadButton.IsEnabled = MainViewModel.ColorizeModelCanDownload;
        ToolTipService.SetToolTip(ColorizeDownloadButton, MainViewModel.ColorizeModelCanDownload ? null : L("下载地址尚未就绪，请改用「从文件导入」"));
        ColorizeImportButton.Visibility = !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
        ColorizeCancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ColorizeDeleteButton.Visibility = !busy && installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ColorizeDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var error = await Vm.DownloadColorizeModelsAsync();
            if (error is not null)
                await ShowMessageAsync(L("上色模型下载失败"),
                    L($"{error}\n\n再次点击「下载」将从中断处继续下载。如果始终无法下载，可在模型页面手动下载以下两个文件，然后使用「从文件导入」。"));
        }
        catch (Exception ex) { App.LogCrash("下载上色模型", ex); }
    }

    private async void ColorizeImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.Downloads };
            var result = await picker.PickSingleFolderAsync();
            if (result is null) return;
            var error = await Vm.ImportColorizeModelsAsync(result.Path);
            if (error is not null) await ShowMessageAsync(L("上色模型导入失败"), error);
        }
        catch (Exception ex) { App.LogCrash("导入上色模型", ex); }
    }

    private void ColorizeCancel_Click(object sender, RoutedEventArgs e) => Vm.CancelColorizeModelJob();

    private async void ColorizeDelete_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
                Title = L("是否删除上色模型？"),
                Content = L($"将删除上色使用的模型（{MainViewModel.ColorizeModelSizeText}）。已上色的照片中，颜色已存入缓存的仍照常显示；未缓存的将显示为原本的黑白照片，重新下载后即可恢复。"),
                PrimaryButtonText = L("删除"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var error = await Vm.DeleteColorizeModelsAsync();
            if (error is not null) await ShowMessageAsync(L("上色模型删除失败"), error);
        }
        catch (Exception ex) { App.LogCrash("删除上色模型", ex); }
    }

    // ---------------- 卡通化模型（docs/design/cartoon-generative.md） ----------------

    private async Task UpdateCartoonModelUiAsync()
    {
        try
        {
            // 显卡不合适就不让人白下几 GB；已经下载的照样能删
            var gpu = await Imaging.CartoonService.CheckGpuAsync();
            bool busy = Cartoon.Busy, installed = Cartoon.Installed, ok = gpu.Support == Core.Cartoon.CartoonSupport.Ok;
            CartoonGpuText.Text = CartoonModelInstaller.Describe(gpu);
            CartoonGpuText.Visibility = Visibility.Visible;
            CartoonModelProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            CartoonDownloadButton.Content = L($"下载（{CartoonModelInstaller.SizeText}）");
            CartoonDownloadButton.Visibility = CartoonImportButton.Visibility = ok && !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
            CartoonDownloadButton.IsEnabled = CartoonModelInstaller.CanDownload;
            ToolTipService.SetToolTip(CartoonDownloadButton, CartoonModelInstaller.CanDownload ? null : L("下载地址尚未就绪，请改用「从文件导入」"));
            CartoonCancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            CartoonDeleteButton.Visibility = !busy && installed ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { App.LogCrash("卡通化模型的设置", ex); }
    }

    private async void CartoonDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await Cartoon.DownloadAsync(announceFailure: false) is { } error)
                await ShowMessageAsync(L("卡通化模型下载失败"),
                    L($"{error}\n\n再次点击「下载」将从中断处继续下载。如果始终无法下载，可在模型包页面手动下载以下文件，然后使用「从文件导入」。")
                        + "\n\n" + CartoonModelInstaller.FileNames);
        }
        catch (Exception ex) { App.LogCrash("下载卡通化模型", ex); }
    }

    private async void CartoonImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.Downloads };
            if (await picker.PickSingleFolderAsync() is not { } result) return;
            if (await Cartoon.ImportAsync(result.Path) is { } error) await ShowMessageAsync(L("卡通化模型导入失败"), error);
        }
        catch (Exception ex) { App.LogCrash("导入卡通化模型", ex); }
    }

    private void CartoonCancel_Click(object sender, RoutedEventArgs e) => Cartoon.Cancel();

    private async void CartoonDelete_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
                Title = L("是否删除卡通化模型？"),
                Content = L($"将删除卡通化使用的模型（{CartoonModelInstaller.SizeText}）。已保存的照片不受影响。再次使用卡通化时需要重新下载。"),
                PrimaryButtonText = L("删除"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (await Cartoon.DeleteAsync() is { } error) await ShowMessageAsync(L("卡通化模型删除失败"), error);
        }
        catch (Exception ex) { App.LogCrash("删除卡通化模型", ex); }
    }

    // ---------------- 抠图模型（docs/design/subject-cutout.md） ----------------

    private void UpdateCutoutModelUi()
    {
        bool busy = Vm.CutoutModelBusy, installed = Vm.CutoutModelInstalled;
        CutoutModelProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CutoutDownloadButton.Content = L($"下载（{MainViewModel.CutoutModelSizeText}）");
        CutoutDownloadButton.Visibility = !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
        // 模型还没上传到 Hugging Face（地址没锁到提交）时下载不了，只能导入
        CutoutDownloadButton.IsEnabled = MainViewModel.CutoutModelCanDownload;
        ToolTipService.SetToolTip(CutoutDownloadButton, MainViewModel.CutoutModelCanDownload ? null : L("下载地址尚未就绪，请改用「从文件导入」"));
        CutoutImportButton.Visibility = !busy && !installed ? Visibility.Visible : Visibility.Collapsed;
        CutoutCancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CutoutDeleteButton.Visibility = !busy && installed ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CutoutDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var error = await Vm.DownloadCutoutModelsAsync();
            if (error is not null)
                await ShowMessageAsync(L("主体提取模型下载失败"),
                    L($"{error}\n\n再次点击「下载」将从中断处继续下载。如果始终无法下载，可在模型页面手动下载以下两个文件，然后使用「从文件导入」。"));
        }
        catch (Exception ex) { App.LogCrash("下载抠图模型", ex); }
    }

    private async void CutoutImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.Downloads };
            var result = await picker.PickSingleFolderAsync();
            if (result is null) return;
            var error = await Vm.ImportCutoutModelsAsync(result.Path);
            if (error is not null) await ShowMessageAsync(L("主体提取模型导入失败"), error);
        }
        catch (Exception ex) { App.LogCrash("导入抠图模型", ex); }
    }

    private void CutoutCancel_Click(object sender, RoutedEventArgs e) => Vm.CancelCutoutModelJob();

    private async void CutoutDelete_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
                Title = L("是否删除主体提取模型？"),
                Content = L($"将删除主体提取使用的模型（{MainViewModel.CutoutModelSizeText}）。大图「主体」和修补页「点选」需重新下载模型后才能使用；已用点选修补的照片不受影响。"),
                PrimaryButtonText = L("删除"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var error = await Vm.DeleteCutoutModelsAsync();
            if (error is not null) await ShowMessageAsync(L("主体提取模型删除失败"), error);
        }
        catch (Exception ex) { App.LogCrash("删除抠图模型", ex); }
    }

    // ---------------- 地图 ----------------

    private bool _syncingMapMode;

    /// <summary>改了底图：下次切到地图页时按新的设置重新打开页面（MapPage.ShowAsync 会比较）。</summary>
    private void MapMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingMapMode || MapModeButtons.SelectedIndex < 0) return;
        AppSettings.MapOnline = MapModeButtons.SelectedIndex == 0;
    }

    // ---------------- 文字识别 ----------------

    /// <summary>每种装了的语言一个勾选框，勾选状态 = 当前的识别语言。</summary>
    private void BuildOcrLanguageList()
    {
        OcrLanguageList.Children.Clear();
        var installed = Imaging.WinRtOcrRecognizer.InstalledLanguages();
        OcrNoLanguages.Visibility = installed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var current = Vm.OcrLanguages;
        foreach (var (tag, name) in installed)
        {
            var box = new CheckBox { Content = L($"{name}（{tag}）"), Tag = tag, IsChecked = current.Contains(tag) };
            box.Click += (_, _) => ApplyOcrLanguages();
            OcrLanguageList.Children.Add(box);
        }
    }

    private void ApplyOcrLanguages()
    {
        // 按系统列出的顺序存（和数据库里的 langs 比较时顺序要稳定）
        var picked = OcrLanguageList.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
        Vm.SetOcrLanguages(picked);
    }

    private async void ResetOcr_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L("是否重新识别全部照片？"),
            Content = L("将清除所有识别结果，并在后台从头识别（整个图库需要一小时以上）。识别完成前，按文字搜索的结果将不完整。"),
            PrimaryButtonText = L("重新识别"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await Vm.ResetOcrAsync();
    }

    private async void OpenLanguageSettings_Click(object sender, RoutedEventArgs e) =>
        await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:regionlanguage"));

    // ---------------- 默认应用 ----------------

    /// <summary>
    /// 打开系统「默认应用」里 SmartPhoto 自己的那一页（Windows 11 认 registeredAUMID 参数）；
    /// 不打包（MSI 版）按安装时登记的应用名打开。
    /// </summary>
    private async void SetDefaultApp_Click(object sender, RoutedEventArgs e)
    {
        var uri = "ms-settings:defaultapps";
        if (SmartPhoto.Platform.AppInfo.Aumid is { } aumid) uri += "?registeredAUMID=" + Uri.EscapeDataString(aumid);
        else uri += "?registeredAppUser=SmartPhoto";   // MSI 版：安装时写在 HKCU\Software\RegisteredApplications 的名字（tools/installer/Package.wxs）
        await Windows.System.Launcher.LaunchUriAsync(new Uri(uri));
    }

    // ---------------- 从手机导入 ----------------

    private async void ChangeImportRoot_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        var result = await picker.PickSingleFolderAsync();
        if (result is null) return;
        AppSettings.ImportRoot = result.Path;
        AppSettings.ImportRootConfirmed = true;
        ImportRootText.Text = result.Path;
    }

    private void ResetImportRoot_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.ImportRoot = AppSettings.DefaultImportRoot;
        ImportRootText.Text = AppSettings.ImportRoot;
    }

    private async Task UpdateImportHistoryAsync()
    {
        try
        {
            var n = await Task.Run(Vm.CountImportHistory);
            ImportHistoryText.Text = n == 0 ? L("尚未导入。") : L($"{n:N0} 个文件（用于判断手机上的照片是否已导入）");
        }
        catch (Exception ex) { ImportHistoryText.Text = ex.Message; }
    }

    private void UpdateAddressBookText()
    {
        var path = System.IO.Path.Combine(App.GetDataDirectory(), "addresses.json");
        bool exists = System.IO.File.Exists(path);
        int n = 0;
        bool sender = false;
        if (exists)
        {
            try
            {
                var book = Controls.Cards.AddressPanel.EnsureBook(null);
                n = book.Recipients.Count;
                sender = book.Data.Sender is not null;
            }
            catch (Exception) { }
        }
        AddressBookText.Text = !exists
            ? L("暂无地址簿。")
            : L($"{n:N0} 个收件人{(sender ? L("和寄件人") : "")}，仅保存在本机（addresses.json），不会上传。");
        DeleteAddressBookButton.IsEnabled = exists;
    }

    private async void DeleteAddressBook_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L("是否删除地址簿？"),
            Content = L("贺卡收件人面的收件人、寄件人和打印位置设置将全部删除，且无法恢复。\n\n如有需要，请先在贺卡编辑器的收件人面中「导出为 CSV」。"),
            PrimaryButtonText = L("删除"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { Controls.Cards.AddressPanel.DeleteAddressBook(); }
        catch (Exception ex)
        {
            App.LogCrash("删除地址簿失败", ex);
            AddressBookText.Text = L($"无法删除：{ex.Message}");
            return;
        }
        UpdateAddressBookText();
    }

    private async void ClearImportHistory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L("是否清除导入记录？"),
            Content = L("清除后，手机上的照片将全部重新视为「新的」（图库中已有的同名、同大小文件仍可识别，不会重复导入）。\n\n电脑上已导入的照片不受影响。下次读取手机时生效。"),
            PrimaryButtonText = L("清除"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await Vm.ClearImportHistoryAsync();
        await UpdateImportHistoryAsync();
    }

    // ---------------- 照片文件夹 ----------------

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker(_windowId)
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
        };
        var result = await picker.PickSingleFolderAsync();
        if (result is null) return;

        var error = await Vm.AddFolderAsync(result.Path);
        if (error is not null)
            await ShowMessageAsync(L("无法添加文件夹"), error);
    }

    private void Rescan_Click(object sender, RoutedEventArgs e) => Vm.RequestScan();

    private void CancelScan_Click(object sender, RoutedEventArgs e) => Vm.CancelScan();

    private async void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FolderItem folder) return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L("是否移除文件夹？"),
            Content = L($"{folder.Path}\n\n仅从图库中移除索引，不会删除磁盘上的照片。"),
            PrimaryButtonText = L("移除"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await Vm.RemoveFolderAsync(folder);
    }

    // ---------------- 诊断 ----------------

    private async void ClearThumbs_Click(object sender, RoutedEventArgs e) => await Vm.ClearThumbnailCacheAsync();

    // ---------------- 重复项 ----------------

    private async void ReanalyzeDuplicates_Click(object sender, RoutedEventArgs e) => await Vm.ReanalyzeDuplicatesAsync();

    private async void ClearIgnoredDuplicates_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L("是否清除「不是重复」记录？"),
            Content = L("标记为「不是重复」的照片将重新出现在重复项中。照片本身不受影响。"),
            PrimaryButtonText = L("清除"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await Vm.ClearIgnoredDuplicatesAsync();
    }

    private async void OpenCrashLog_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(Vm.CrashLogPath))
        {
            await ShowMessageAsync(L("无崩溃记录"), L($"尚未生成 crash.log。\n\n{Vm.CrashLogPath}"));
            return;
        }
        OpenWithShell(Vm.CrashLogPath);
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => OpenWithShell(Vm.DataDirectory);

    // 隐私政策、支持页（GitHub Pages，smartphoto-site 仓库）：隐私政策有 11 种语言；支持页只有简体中文、日文、英文，其余语言打开英文
    private const string SiteBase = "https://lanhyde.github.io/smartphoto-site/";

    private void PrivacyPolicy_Click(Microsoft.UI.Xaml.Documents.Hyperlink sender, Microsoft.UI.Xaml.Documents.HyperlinkClickEventArgs args) =>
        OpenWithShell($"{SiteBase}privacy/{SitePageLanguage(all: true)}.html");

    private void SupportPage_Click(Microsoft.UI.Xaml.Documents.Hyperlink sender, Microsoft.UI.Xaml.Documents.HyperlinkClickEventArgs args) =>
        OpenWithShell($"{SiteBase}support/{SitePageLanguage(all: false)}.html");

    /// <summary>用浏览器打开下载页。网址写在应用里，不用 GitHub 返回的（docs/design/update-and-purpose.md 第 3 节）。</summary>
    internal static void OpenDownloadPage() => OpenWithShell($"{SiteBase}download/{SitePageLanguage(all: false)}.html");

    private void UpdateOpen_Click(object sender, RoutedEventArgs e) => OpenDownloadPage();

    private void UpdateSwitch_Toggled(object sender, RoutedEventArgs e) => AppSettings.UpdateCheckEnabled = UpdateSwitch.IsOn;

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateOpenLink.Visibility = Visibility.Collapsed;
        UpdateResultText.Text = L("正在检查…");
        try
        {
            var (ok, newer) = await Platform.UpdateService.CheckNowAsync();
            UpdateResultText.Text = !ok ? L("无法连接到 GitHub，请稍后重试。") : newer is { } v ? L($"有新版本 {v}。") : L("已是最新版本。");
            UpdateOpenLink.Visibility = !ok || newer is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            App.LogCrash("检查新版本", ex);
            UpdateResultText.Text = "";
        }
        finally { CheckUpdateButton.IsEnabled = true; }
    }

    // 支持开发：用浏览器打开 GitHub Sponsors（docs/design/open-source.md 第 6 节）
    private void Sponsor_Click(object sender, RoutedEventArgs e) =>
        OpenWithShell("https://github.com/sponsors/lanhyde");

    private static string SitePageLanguage(bool all)
    {
        var lang = Loc.Language;
        if (all) return Loc.Supported.Any(l => l.Tag == lang) ? lang : "en";
        return lang is "zh-Hans" or "ja" ? lang : "en";
    }

    // 第三方许可证清单（Assets/THIRD-PARTY-NOTICES.txt，tools/licenses/build_notices.py 生成）用系统的文本编辑器打开
    private void ThirdPartyNotices_Click(object sender, RoutedEventArgs e) =>
        OpenWithShell(Path.Combine(AppContext.BaseDirectory, "Assets", "THIRD-PARTY-NOTICES.txt"));

    private async void OpenImportLog_Click(object sender, RoutedEventArgs e)
    {
        var path = SmartPhoto.Import.ImportLog.FilePath;
        if (!File.Exists(path))
        {
            await ShowMessageAsync(L("无导入日志"), L($"尚未生成 import.log。\n\n{path}"));
            return;
        }
        OpenWithShell(path);
    }

    private static void OpenWithShell(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception) { }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = title,
            Content = message,
            CloseButtonText = L("确定"),
        };
        await dialog.ShowAsync();
    }

    /// <summary>关于：版本号、配乐的署名（每首一行，tracks.json 里的 credit 第一行）。</summary>
    private void ShowAbout()
    {
        var v = SmartPhoto.Platform.AppInfo.Version;   // 不打包（MSI 版）时读 exe 的文件版本
        VersionText.Text = L($"版本 {v.Major}.{v.Minor}.{v.Build}.{v.Revision}");
        if (Platform.UpdateService.IsAvailable)
        {
            UpdatePanel.Visibility = Visibility.Visible;
            UpdateSwitch.IsOn = AppSettings.UpdateCheckEnabled;
        }
        if (MusicCreditsList.Children.Count > 0) return;
        foreach (var t in MainViewModel.MusicTracks)
        {
            var line = t.Credit.Split('\n')[0].Trim();
            MusicCreditsList.Children.Add(new TextBlock
            {
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppTextSecondaryBrush"],
                Text = $"“{t.Title}” {line[t.Title.Length..].Trim()} · {Core.Music.MusicLibrary.MoodName(t.Mood)}",
            });
        }
    }
}
