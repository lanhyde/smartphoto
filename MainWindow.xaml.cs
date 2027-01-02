using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.ViewModels;
using Windows.Graphics;

namespace SmartPhoto;

public sealed partial class MainWindow : Window
{
    public MainViewModel Vm { get; }

    /// <summary>导入页和侧边栏设备卡片共用。</summary>
    public ImportViewModel Import { get; }

    private readonly Import.DeviceMonitor _deviceMonitor;

    public MainWindow(MainViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        // 不打包（MSI 版）时没有 ms-appx:///，标题栏图标改从 exe 旁边的文件读
        if (!SmartPhoto.Platform.AppInfo.IsPackaged)
            TitleIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(System.IO.Path.Combine(
                AppContext.BaseDirectory, "Assets", "Square44x44Logo.targetsize-32_altform-unplated.png")));
        AppWindow.Resize(new SizeInt32(1280, 820));
        // 标题栏 / 任务栏 / Alt+Tab 图标
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        SetUpTitleBar();
        SetUpAppearance();

        TimelineView.Initialize(vm.Thumbnails, vm.FindLiveVideo, vm.GetEdit);
        TimelineView.SetIndex(vm.Timeline);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Timeline) ||
                (e.PropertyName == nameof(MainViewModel.Trash) && _section == Section.Trash))
            {
                var index = CurrentViewIndex();
                TimelineView.SetIndex(index);
                if (Viewer.IsFolderMode) _ = RefreshFolderViewAsync();
                else if (Viewer.IsTrashMode == (_section == Section.Trash)) Viewer.ReplaceIndex(index);
                ApplyHeader();
                UpdateSelectionBar();
            }
        };
        vm.TimelineThumbnailsInvalidated += (_, _) => TimelineView.ResetThumbnails();
        vm.OcrResultsChanged += Vm_OcrResultsChanged;
        vm.SceneResultsChanged += Vm_OcrResultsChanged;   // 内容分析出了新结果：同样重新搜一次
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.OcrSearchNote) or nameof(MainViewModel.SceneSearchNote) && _section == Section.Search) ApplyHeader();
        };
        TimelineView.HeaderChanged += (_, h) =>
        {
            _timelineHeader = h;
            ApplyHeader();
        };

        // 点格子打开大图；关闭后时间线滚到最后看的那张
        Viewer.Initialize(vm.Thumbnails, vm.FindLiveVideo);
        Viewer.InitializeEditing(vm.GetEdit, vm.SaveEditAsync);
        Viewer.InitializeFavorites(vm.SetFavoriteAsync);
        Viewer.InitializeText(vm.GetOcrAsync, vm.PrioritizeOcr);
        // 视觉查询（docs/design/visual-lookup.md）：「找相同的」关掉大图、搜这个名字
        Viewer.InitializeLookup(vm.LookupForViewerAsync, vm.GetLookupLabelsAsync, vm.RejectLookupAsync, vm.UndoLookupRejectAsync);
        Viewer.LookupSearchRequested += (_, name) => SearchFromViewer(name);
        SettingsPage.Initialize(vm, AppWindow.Id);
        InitializePurpose();
        BackupPageView.Initialize(vm, AppWindow.Id);
        SettingsPage.ColorModeChanged += (_, mode) => ApplyColorMode(mode);
        SettingsPage.RestartRequested += (_, _) => _ = RestartAsync();
        Closed += (_, _) => { if (_restartOnClose) App.Restart(); };
        Import = new ImportViewModel(vm, DispatcherQueue);
        vm.ImportBusy = () => Import.IsImporting;
        DuplicatesPageView.Initialize(new DuplicatesViewModel(vm), vm.Thumbnails);
        MapPageView.Initialize(vm);
        MapPageView.PhotosOpened += (_, ids) => OpenMapPlace(ids);
        InitializeMemories();
        InitializePeople();
        MapPageView.SuggestionsRequested += (_, _) => ShowSection(Section.LocationSuggest);
        LocationSuggestPageView.Initialize(vm, vm.Thumbnails);
        LocationSuggestPageView.BackRequested += (_, _) => ShowSection(Section.Map);
        LocationSuggestPageView.PhotoInvoked += (_, e) => OpenPhotoSet(e.Ids, e.PhotoId);
        Viewer.ShowOnMapRequested += (_, id) => ShowOnMap(id);
        DuplicatesPageView.PhotoInvoked += (_, e) => OpenDuplicateGroup(e.Group, e.Photo);
        ImportPageView.Initialize(Import, AppWindow.Id);
        Bindings.Update();   // 侧边栏设备卡片绑定的是 Import，它在 InitializeComponent 之后才有
        // 插上 / 拔掉手机：重新找设备（同一台已经在列的不会重来），侧边栏卡片跟着变
        _deviceMonitor = new Import.DeviceMonitor(DispatcherQueue);
        _deviceMonitor.DevicesChanged += async (_, _) => await Import.RefreshDevicesAsync(automatic: true);
        _deviceMonitor.DeviceRemoved += (_, id) => Import.OnDeviceRemoved(id);
        _deviceMonitor.Start();
        Closed += (_, _) => _deviceMonitor.Dispose();
        Closed += (_, _) => Imaging.CutoutClipboard.CleanupOnExit();   // 拷贝抠图留下的临时 PNG（docs/design/subject-cutout.md 第 14 节）
        AppWindow.Closing += AppWindow_Closing;
        Viewer.HostWindowId = AppWindow.Id;
        TimelineView.PhotoInvoked += (_, e) => Viewer.Open(e.Index, e.PhotoIndex, e.Cell, trash: _section == Section.Trash);
        InitializeLibraryActions();
        // 关闭时：先把时间线滚到最后看的那张，再告诉查看器它的格子在哪，好飞回去
        Viewer.AddToLibrary = vm.AddToLibraryAsync;
        Viewer.CloseTargetResolver = photoId =>
        {
            if (Viewer.IsFolderMode) return null;   // 看图模式：照片不一定在时间线上，只做淡出
            if (_section == Section.Duplicates) return null;   // 从重复项打开的：时间线不在屏幕上，只做淡出
            TimelineView.ScrollPhotoIntoView(photoId);
            return TimelineView.TryGetCellBounds(photoId, Viewer);
        };
        Viewer.Closed += (_, photoId) =>
        {
            if (!Viewer.IsFolderMode) TimelineView.ScrollPhotoIntoView(photoId);
            TimelineView.Focus(FocusState.Programmatic);
        };
    }

    // ---------------- 看图模式 ----------------

    /// <summary>
    /// 双击文件打开（见 App）：查看器里是这个文件所在文件夹的照片，从它开始看。
    /// 图库还没载入时也能先显示，载入完由 <see cref="RefreshFolderViewAsync"/> 再对一次库。
    /// </summary>
    public async void OpenFile(string path)
    {
        var library = Vm.Timeline;
        Core.Timeline.TimelineIndex index;
        int start;
        try
        {
            (index, start) = await System.Threading.Tasks.Task.Run(() => Core.Timeline.FolderView.Build(path, library));
        }
        catch (Exception)
        {
            return;
        }
        if (index.Count == 0) return;
        // 刚启动时窗口内容还没排版，查看器量不到尺寸：等第一次布局
        if (Content is FrameworkElement root && !root.IsLoaded)
        {
            var tcs = new System.Threading.Tasks.TaskCompletionSource();
            root.Loaded += (_, _) => tcs.TrySetResult();
            await tcs.Task;
        }
        Viewer.OpenFolder(index, start);
    }

    /// <summary>看图模式下图库变了：重新对一次库（库外文件可能已经扫描入库）。</summary>
    private async System.Threading.Tasks.Task RefreshFolderViewAsync()
    {
        if (Viewer.CurrentFilePath is not { } path) return;
        var library = Vm.Timeline;
        try
        {
            var (index, _) = await System.Threading.Tasks.Task.Run(() => Core.Timeline.FolderView.Build(path, library));
            Viewer.ReplaceFolderIndex(index);
        }
        catch (Exception) { }
    }

    // ---------------- 导入中关闭 ----------------

    private bool _closeConfirmed;
    private bool _restartOnClose;

    /// <summary>
    /// 换了界面语言后「现在重新打开」。有没做完的事（贺卡没存、导出视频、备份、恢复、从手机导入）时不重开，
    /// 说一声让用户做完再来；新语言下次打开时照样生效。
    /// </summary>
    public async System.Threading.Tasks.Task RestartAsync()
    {
        string? busy = Cards.IsDirty ? L("贺卡尚未保存")
                     : _videoJob is { Done: false } ? L("正在导出视频")
                     : Vm.RestoreRunning ? L("正在从备份恢复")
                     : Vm.BackupRunning ? L("正在备份")
                     : Import is { IsImporting: true } ? L("正在从手机导入")
                     : null;
        if (busy is not null)
        {
            await new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                RequestedTheme = CurrentTheme(Content.XamlRoot),
                Title = L("暂时无法重新启动"),
                Content = L($"{busy}。请在完成后点击「立即重新启动」，或在下次启动 SmartPhoto 时使新语言生效。"),
                CloseButtonText = L("确定"),
            }.ShowAsync();
            return;
        }
        _restartOnClose = true;
        _closeConfirmed = true;
        Close();
    }

    /// <summary>正在从手机导入时关窗口：先问；确定就取消导入（临时目录会清掉，已完成的项保留），等它停下再关。</summary>
    private async void AppWindow_Closing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed) return;
        // 贺卡改过还没存：先问（式样书 greeting-cards.md 第 2 节第 6 条）
        if (Cards.IsDirty)
        {
            args.Cancel = true;
            if (!await Cards.ConfirmCloseAsync()) return;
            Close();
            return;
        }
        if (_videoJob is { Done: false })
        {
            args.Cancel = true;
            if (!await ConfirmCloseDuringVideoAsync()) return;
            _closeConfirmed = true;
            Close();
            return;
        }
        if (Vm.RestoreRunning)
        {
            args.Cancel = true;
            var ask = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                RequestedTheme = CurrentTheme(Content.XamlRoot),
                Title = L("正在从备份恢复"),
                Content = L("现在退出将停止恢复。已恢复的照片将保留，再次恢复时会从中断处继续。"),
                PrimaryButtonText = L("停止并退出"),
                CloseButtonText = L("继续恢复"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await ask.ShowAsync() != ContentDialogResult.Primary) return;
            Vm.StopRestore();
            for (int i = 0; i < 100 && Vm.RestoreRunning; i++) await System.Threading.Tasks.Task.Delay(100);
            _closeConfirmed = true;
            Close();
            return;
        }
        if (Vm.BackupRunning)
        {
            args.Cancel = true;
            var ask = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                RequestedTheme = CurrentTheme(Content.XamlRoot),
                Title = L("正在备份"),
                Content = L("现在退出将停止备份。已写入并校验的包将保留，下次备份到同一文件夹时会从中断处继续。"),
                PrimaryButtonText = L("停止并退出"),
                CloseButtonText = L("继续备份"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await ask.ShowAsync() != ContentDialogResult.Primary) return;
            Vm.PauseBackup();
            for (int i = 0; i < 100 && Vm.BackupRunning; i++) await System.Threading.Tasks.Task.Delay(100);   // 最多等 10 秒（正在写的包会删掉）
            _closeConfirmed = true;
            Close();
            return;
        }
        if (Import is not { IsImporting: true }) return;
        args.Cancel = true;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = CurrentTheme(Content.XamlRoot),
            Title = L("正在从手机导入"),
            Content = L("现在退出将停止导入。已导入的照片将保留，未导入的照片下次仍显示为新照片。"),
            PrimaryButtonText = L("停止并退出"),
            CloseButtonText = L("继续导入"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        Import.CancelImport();
        for (int i = 0; i < 100 && Import.IsImporting; i++) await System.Threading.Tasks.Task.Delay(100);   // 最多等 10 秒
        _closeConfirmed = true;
        Close();
    }

    // ---------------- 侧边栏 ----------------

    private enum Section { Library, Memories, Map, People, Favorites, Live, Videos, Edited, Screenshots, Album, Trash, Settings, Search, Import, Duplicates, MapPlace, LocationSuggest, Private, MemoryPhotos, PersonPhotos, Backup }

    private Section _section = Section.Library;

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        // InitializeComponent 期间「图库」默认选中也会触发，那时 Vm 还没接好时间线
        if (TimelineView is null) return;
        var b = sender as RadioButton;
        if (b?.Tag is long albumId)
        {
            // 先离开「搜索」再清空搜索框：清空会触发「回到图库」，而相簿要等读完照片 id 才切过去
            if (_section == Section.Search) { _section = Section.Library; SearchBox.Text = ""; }
            _ = ShowAlbumAsync(albumId);
            return;
        }
        Section s = b == NavMemories ? Section.Memories
                  : b == NavTrash ? Section.Trash
                  : b == NavMap ? Section.Map
                  : b == NavPeople ? Section.People
                  : b == NavFavorites ? Section.Favorites
                  : b == NavLive ? Section.Live
                  : b == NavVideos ? Section.Videos
                  : b == NavEdited ? Section.Edited
                  : b == NavScreenshots ? Section.Screenshots
                  : b == NavDuplicates ? Section.Duplicates
                  : b == NavSettings ? Section.Settings
                  : b == NavPrivate ? Section.Private
                  : b == NavBackup ? Section.Backup
                  : Section.Library;
        if (_section == Section.Search) SearchBox.Text = "";   // 离开搜索结果
        ShowSection(s);
    }

    /// <summary>重复项页面点了一张照片：只在这一组里左右切换（按拍摄时间排）。</summary>
    private void OpenDuplicateGroup(DuplicateGroupItem group, DuplicateMemberItem photo)
    {
        var ids = group.Members.Select(m => m.Photo.Id).ToHashSet();
        var index = Vm.Timeline.Filter(p => ids.Contains(p.Id));
        int i = index.IndexOf(photo.Photo.Id);
        if (i >= 0) Viewer.Open(index, i);
    }

    /// <summary>补位置建议页点了一张照片：只在这一组（参照 + 要补的）里左右切换。</summary>
    private void OpenPhotoSet(IReadOnlyList<long> photoIds, long photoId)
    {
        var ids = photoIds.ToHashSet();
        var index = Vm.Timeline.Filter(p => ids.Contains(p.Id));
        int i = index.IndexOf(photoId);
        if (i >= 0) Viewer.Open(index, i);
    }

    // ---------------- 地图 ----------------

    private HashSet<long> _mapPlaceIds = [];
    private string _mapPlaceName = "";

    /// <summary>
    /// 地图上点了一个圆点：主区域换成这些照片的网格，标题是其中最多的地名（「松户市」），副标题是张数。
    /// 侧边栏仍然选着「地图」，标题上方有「← 地图」。
    /// </summary>
    private void OpenMapPlace(IReadOnlyList<long> ids)
    {
        _mapPlaceIds = ids.ToHashSet();
        var index = Vm.Timeline.Filter(p => _mapPlaceIds.Contains(p.Id));
        _mapPlaceName = index.TopPlaces(0, index.Count, 1) is [var place, ..] ? place : L("地图上的照片");
        ShowSection(Section.MapPlace);
    }

    private void BackToMap_Click(object sender, RoutedEventArgs e) =>
        ShowSection(_section switch { Section.MemoryPhotos => Section.Memories, Section.PersonPhotos => Section.People, _ => Section.Map });

    /// <summary>大图里点了地名：关掉大图，打开地图并飞到这张照片的位置。</summary>
    private void ShowOnMap(long photoId)
    {
        Viewer.Close();
        if (_section == Section.Search) SearchBox.Text = "";
        MapPageView.FocusPhoto(photoId);
        if (NavMap.IsChecked == true) ShowSection(Section.Map);
        else NavMap.IsChecked = true;   // Nav_Checked 会切到地图
    }

    private void ShowSection(Section s)
    {
        bool changed = s != _section || s is Section.Album or Section.MapPlace or Section.MemoryPhotos or Section.PersonPhotos;
        if (changed) EndSelection();
        bool wasPrivate = _section == Section.Private;
        _section = s;
        if (wasPrivate != (s == Section.Private)) OnVaultSectionChanged(s == Section.Private);
        UpdateSelectionBar();
        TimelineView.EmptyMessage = s switch
        {
            Section.Trash => L("暂无最近删除的照片"),
            Section.Album => L("此相簿暂无照片。请在大图或多选中点击「添加到相簿」。"),
            Section.MapPlace => L("此处的照片已不在图库中。"),
            Section.MemoryPhotos => L("此回忆中的照片已不在图库中。"),
            Section.PersonPhotos => L("这些照片已不在图库中。"),
            Section.Library => L("暂无照片。请在「设置 › 照片文件夹」中添加文件夹。"),
            _ => L("无照片"),
        };
        LibraryArea.Visibility = s is Section.Settings or Section.Import or Section.Duplicates or Section.Map or Section.LocationSuggest or Section.Private or Section.Memories or Section.People or Section.Backup
            ? Visibility.Collapsed : Visibility.Visible;
        MapPageView.Visibility = s == Section.Map ? Visibility.Visible : Visibility.Collapsed;
        if (s == Section.Map) _ = MapPageView.ShowAsync(); else MapPageView.Hide();
        SettingsPage.Visibility = s == Section.Settings ? Visibility.Visible : Visibility.Collapsed;
        ImportPageView.Visibility = s == Section.Import ? Visibility.Visible : Visibility.Collapsed;
        DuplicatesPageView.Visibility = s == Section.Duplicates ? Visibility.Visible : Visibility.Collapsed;
        LocationSuggestPageView.Visibility = s == Section.LocationSuggest ? Visibility.Visible : Visibility.Collapsed;
        VaultPageView.Visibility = s == Section.Private ? Visibility.Visible : Visibility.Collapsed;
        if (s == Section.LocationSuggest && changed) LocationSuggestPageView.OnShown();
        MemoriesPageView.Visibility = s == Section.Memories ? Visibility.Visible : Visibility.Collapsed;
        if (s == Section.Memories) MemoriesPageView.OnShown();
        PeoplePageView.Visibility = s == Section.People ? Visibility.Visible : Visibility.Collapsed;
        if (s == Section.People) PeoplePageView.OnShown();
        BackupPageView.Visibility = s == Section.Backup ? Visibility.Visible : Visibility.Collapsed;
        if (s == Section.Backup && changed) BackupPageView.OnShown();
        PersonBar.Visibility = s == Section.PersonPhotos ? Visibility.Visible : Visibility.Collapsed;
        BackToMapButton.Visibility = s is Section.MapPlace or Section.MemoryPhotos or Section.PersonPhotos ? Visibility.Visible : Visibility.Collapsed;
        BackLinkText.Text = s switch { Section.MemoryPhotos => L("精选回忆"), Section.PersonPhotos => L("人物"), _ => L("地图") };
        MemoryPicksToggle.Visibility = s == Section.MemoryPhotos ? Visibility.Visible : Visibility.Collapsed;
        if (s == Section.Duplicates && changed) DuplicatesPageView.OnShown();
        if (s is Section.Settings or Section.Import or Section.Duplicates or Section.Map or Section.LocationSuggest or Section.Private or Section.Memories or Section.People or Section.Backup) return;
        // 回忆的「看全部照片」：精选的标出来（只看精选时不用标）
        TimelineView.HighlightedPhotos = s == Section.MemoryPhotos ? MemoryPicksToMark() : null;
        // 换了相簿：从最上面开始看
        if (changed) TimelineView.SetIndex(CurrentViewIndex(), resetScroll: true);
        ApplyHeader();
        UpdatePlayButton();   // 「放映」要等 LibraryArea 的可见性定了再算
    }

    private (string Title, string Subtitle, string Summary) _timelineHeader = (L("图库"), "", "");

    /// <summary>
    /// 标题区：图库跟着时间线走（「2026年5月」「年」「所有照片」）；
    /// 智能相簿的大标题是相簿名，副标题是相簿里的张数。
    /// </summary>
    private void ApplyHeader()
    {
        string? album = _section switch
        {
            Section.Favorites => L("收藏"),
            Section.Live => L("实况照片"),
            Section.Videos => L("视频"),
            Section.Edited => L("已编辑"),
            Section.Screenshots => L("屏幕截图"),
            Section.Search => L("搜索"),
            Section.Album => _albumName,
            Section.MapPlace => _mapPlaceName,
            Section.MemoryPhotos => _memoryShown?.Title,
            Section.PersonPhotos => PersonTitle(),
            Section.Trash => L("最近删除"),
            _ => null,
        };
        if (album is null)
        {
            HeaderTitle.Text = _timelineHeader.Title;
            HeaderSubtitle.Text = _timelineHeader.Subtitle;
        }
        else
        {
            HeaderTitle.Text = album;
            HeaderSubtitle.Text = _section switch
            {
                Section.Search => (_timelineHeader.Summary.Length > 0 ? $"“{_searchText}” · {_timelineHeader.Summary}" : L($"未找到“{_searchText}”"))
                                  + (Vm.SceneSearchNote.Length > 0 ? $" · {Vm.SceneSearchNote}" : "")
                                  + (Vm.OcrSearchNote.Length > 0 ? $" · {Vm.OcrSearchNote}" : ""),
                Section.Trash => _timelineHeader.Summary.Length > 0
                    ? L($"{_timelineHeader.Summary} · 删除 {Core.Storage.LibraryDatabase.TrashRetentionDays} 天后移到 Windows 回收站")
                    : L($"删除的照片将在此保留 {Core.Storage.LibraryDatabase.TrashRetentionDays} 天"),
                Section.MemoryPhotos => MemoryPhotosSubtitle(),
                Section.PersonPhotos => _timelineHeader.Summary,
                _ => _timelineHeader.Summary.Length > 0 ? _timelineHeader.Summary : L("暂无照片"),
            };
        }
    }

    /// <summary>当前侧边栏选中项对应的照片：图库是全部，智能相簿是过滤后的子集。</summary>
    private Core.Timeline.TimelineIndex CurrentViewIndex() => _section switch
    {
        Section.Favorites => Vm.Timeline.Filter(p => p.IsFavorite),
        Section.Live => Vm.Timeline.Filter(p => p.IsLive && !p.IsVideo),
        Section.Videos => Vm.Timeline.Filter(p => p.IsVideo),
        Section.Edited => Vm.Timeline.Filter(p => p.IsEdited),
        Section.Screenshots => Vm.Timeline.Filter(p => p.IsScreenshot),
        Section.Search when _searchFilter is { } f => Vm.Timeline.Filter(f),
        Section.Album => Vm.Timeline.Filter(p => _albumPhotoIds.Contains(p.Id)),
        Section.MapPlace => Vm.Timeline.Filter(p => _mapPlaceIds.Contains(p.Id)),
        Section.MemoryPhotos => Vm.Timeline.Filter(p => _memoryPhotoIds.Contains(p.Id)),
        Section.PersonPhotos => Vm.Timeline.Filter(p => _personPhotoIds.Contains(p.Id)),
        Section.Trash => Vm.Trash.Sort(AppSettings.TrashSortKey, AppSettings.TrashSortAscending),
        _ => Vm.Timeline,
    };

    // ---------------- 标题栏 ----------------

    /// <summary>
    /// 内容延伸进标题栏：AppTitleBar 整条可拖动，搜索框和右侧按钮设为可点击（Passthrough）区域。
    /// 系统的最小化/最大化/关闭按钮画在最右边，给它们留出 RightInset 的宽度。
    /// </summary>
    private void SetUpTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        var tb = AppWindow.TitleBar;
        tb.PreferredHeightOption = TitleBarHeightOption.Tall;
        // 最小化 / 最大化 / 关闭按钮的颜色跟主题走，见 MainWindow.Theme.cs

        AppTitleBar.Loaded += (_, _) => UpdateTitleBarRegions();
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        SearchHost.SizeChanged += (_, _) => UpdateTitleBarRegions();
        TitleBarButtons.SizeChanged += (_, _) => UpdateTitleBarRegions();
    }

    private void UpdateTitleBarRegions()
    {
        if (AppTitleBar.XamlRoot is not { } root) return;
        double scale = root.RasterizationScale;
        CaptionButtonsColumn.Width = new GridLength(AppWindow.TitleBar.RightInset / scale);

        var source = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        source.SetRegionRects(NonClientRegionKind.Passthrough, [PhysicalRect(SearchHost, scale), PhysicalRect(TitleBarButtons, scale)]);
    }

    private static RectInt32 PhysicalRect(FrameworkElement e, double scale)
    {
        var b = e.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight));
        return new RectInt32((int)Math.Round(b.X * scale), (int)Math.Round(b.Y * scale),
                             (int)Math.Round(b.Width * scale), (int)Math.Round(b.Height * scale));
    }

    // ---------------- 搜索 ----------------

    private void FocusSearch_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Viewer.IsOpen || Slideshow.IsOpen || Compare.IsOpen || Cards.IsOpen) return;
        args.Handled = true;
        SearchBox.Focus(FocusState.Keyboard);
    }

    private void SearchBox_FocusChanged(object sender, RoutedEventArgs e) => UpdateSearchHint();

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        UpdateSearchHint();
        // 清空搜索框（删光或点 ×）就回到图库
        if (sender.Text.Length == 0 && _section == Section.Search) NavLibrary.IsChecked = true;
    }

    /// <summary>有输入或正在输入时，藏起「Ctrl K」提示。</summary>
    private void UpdateSearchHint()
    {
        bool focused = SearchBox.FocusState != FocusState.Unfocused;
        SearchKeyHint.Visibility = focused || SearchBox.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private Func<Core.Timeline.TimelinePhoto, bool>? _searchFilter;
    private string _searchText = "";

    private int _searchSeq;

    /// <summary>解析搜索词：要查照片里的文字（数据库）、按内容匹配（模型），放到后台线程。</summary>
    private Task<Func<Core.Timeline.TimelinePhoto, bool>?> ParseSearchAsync(string text)
    {
        var places = Vm.Timeline.Places;
        if (AppPurpose.IsSimple) return Task.Run(() => Core.Timeline.PhotoSearch.Parse(text, places));   // 只按日期、地点、文件名
        return Task.Run(() => Core.Timeline.PhotoSearch.Parse(text, places, Vm.SearchPhotoText, Vm.SearchPersonNames, Vm.SearchScene, Vm.SearchLookup,
            Vm.SearchScenePhrase));
    }

    /// <summary>
    /// 回车：按日期 / 文件名 / 关键词 / 照片里的文字过滤（见 PhotoSearch），结果在主区域显示，侧边栏不选中任何项。
    /// </summary>
    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        _ = RunSearchAsync(args.QueryText.Trim());

    /// <summary>大图里「找相同的」：关掉大图，搜索框填上这个名字搜。</summary>
    private void SearchFromViewer(string text)
    {
        Viewer.Close();
        SearchBox.Text = text;
        _ = RunSearchAsync(text);
    }

    private async Task RunSearchAsync(string text)
    {
        int seq = ++_searchSeq;
        var filter = await ParseSearchAsync(text);
        if (seq != _searchSeq) return;   // 等的时候又搜了别的
        if (filter is null)
        {
            if (_section == Section.Search) NavLibrary.IsChecked = true;
            return;
        }
        _searchFilter = filter;
        _searchText = text;
        foreach (var b in new[] { NavLibrary, NavMemories, NavMap, NavPeople, NavFavorites, NavLive, NavVideos, NavEdited, NavScreenshots, NavDuplicates, NavTrash, NavPrivate, NavSettings })
            b.IsChecked = false;
        foreach (var b in AlbumNavList.Children) if (b is RadioButton rb) rb.IsChecked = false;
        _section = Section.Library;   // 让 ShowSection 认为换了页面，从最上面开始
        ShowSection(Section.Search);
    }

    /// <summary>文字识别、内容分析出了新结果：正在看搜索结果时，重新搜一次（不回到最上面）。</summary>
    private async void Vm_OcrResultsChanged(object? sender, EventArgs e)
    {
        if (_section != Section.Search || _searchText.Length == 0) return;
        int seq = ++_searchSeq;
        var filter = await ParseSearchAsync(_searchText);
        if (seq != _searchSeq || _section != Section.Search || filter is null) return;
        _searchFilter = filter;
        TimelineView.SetIndex(CurrentViewIndex());
        ApplyHeader();
    }

    // ---------------- 其他 ----------------

    private async void GetHeifCodec_Click(object sender, RoutedEventArgs e) =>
        await Windows.System.Launcher.LaunchUriAsync(new Uri(Vm.HeifStoreUri));

    private async void RecheckHeif_Click(object sender, RoutedEventArgs e) => await Vm.RefreshHeifSupportAsync();

    private async void GetRawCodec_Click(object sender, RoutedEventArgs e) =>
        await Windows.System.Launcher.LaunchUriAsync(new Uri(Imaging.RawSupport.StoreUri));

    private async void RecheckRaw_Click(object sender, RoutedEventArgs e) => await Vm.RefreshRawSupportAsync();

    public static bool IsUnknown(double? percent) => percent is null;
    public static double OrZero(double? percent) => percent ?? 0;
}
