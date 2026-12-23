using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SmartPhoto.ViewModels;

namespace SmartPhoto;

/// <summary>
/// 主窗口里和相簿、最近删除、多选有关的部分：
///   · 侧边栏的用户相簿（右键重命名 / 删除）和「新建相簿」；
///   · 标题栏「选择」进入多选，标题区出现「已选择 N 项 · 添加到相簿 · 删除」（相簿里多一个「从相簿移除」，
///     最近删除里是「恢复 · 删除」）；Ctrl+A 全选，Delete 删除，Esc 退出；
///   · 最近删除页的「全部恢复」「全部删除」。
/// </summary>
public sealed partial class MainWindow
{
    private long _albumId = -1;
    private string _albumName = "";
    private HashSet<long> _albumPhotoIds = [];

    private void InitializeLibraryActions()
    {
        Vm.AlbumsChanged += (_, _) => _ = OnAlbumsChangedAsync();
        TimelineView.SelectionChanged += (_, _) => UpdateSelectionBar();

        SyncTrashSortMenu();
        Viewer.TrashPhoto = id => Vm.TrashAsync([id]);
        Viewer.RestorePhoto = id => Vm.RestoreAsync([id]);
        Viewer.DeletePhotoNow = id => Vm.DeleteNowAsync([id]);
        Viewer.FillAlbumMenu = (menu, id) => FillAlbumMenu(menu, [id], fromViewer: true);
        InitializeDateLocation();
        InitializeCopyPaste();
        InitializeSlideshow();
        InitializeCompare();
        InitializeCards();
        InitializeLocalSend();
        InitializeVault();
        RebuildAlbumNav();
    }

    // ---------------- 侧边栏的相簿 ----------------

    private void RebuildAlbumNav()
    {
        AlbumNavList.Children.Clear();
        foreach (var a in Vm.Albums)
        {
            var name = new TextBlock { Text = a.Name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 36, 0) };
            var count = new TextBlock
            {
                Text = a.CountText,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppTextSecondaryBrush"],
            };
            var content = new Grid();
            content.Children.Add(name);
            content.Children.Add(count);
            var rb = new RadioButton
            {
                GroupName = "Nav",
                Style = (Style)Application.Current.Resources["SidebarItemStyle"],
                Content = content,
                Tag = a.Id,
                IsChecked = _section == Section.Album && _albumId == a.Id,
            };
            ToolTipService.SetToolTip(rb, a.Name);
            rb.Checked += Nav_Checked;

            var menu = new MenuFlyout();
            var rename = new MenuFlyoutItem { Text = L("重命名…"), Icon = new FontIcon { Glyph = "" } };
            rename.Click += async (_, _) => await RenameAlbumAsync(a);
            var delete = new MenuFlyoutItem { Text = L("删除相簿…"), Icon = new FontIcon { Glyph = "" } };
            delete.Click += async (_, _) => await DeleteAlbumAsync(a);
            menu.Items.Add(rename);
            menu.Items.Add(delete);
            rb.ContextFlyout = menu;

            AlbumNavList.Children.Add(rb);
        }
    }

    private async Task OnAlbumsChangedAsync()
    {
        RebuildAlbumNav();
        if (_section != Section.Album) return;
        var album = Vm.Albums.FirstOrDefault(a => a.Id == _albumId);
        if (album is null)
        {
            // 正在看的相簿被删了
            NavLibrary.IsChecked = true;
            return;
        }
        _albumName = album.Name;
        long id = _albumId;
        var ids = await Task.Run(() => Vm.GetAlbumPhotoIds(id));
        if (_section != Section.Album || _albumId != id) return;
        _albumPhotoIds = ids;
        var index = CurrentViewIndex();
        TimelineView.SetIndex(index);
        if (!Viewer.IsFolderMode && !Viewer.IsTrashMode) Viewer.ReplaceIndex(index);
        ApplyHeader();
    }

    private async Task ShowAlbumAsync(long albumId)
    {
        var album = Vm.Albums.FirstOrDefault(a => a.Id == albumId);
        if (album is null) return;
        var ids = await Task.Run(() => Vm.GetAlbumPhotoIds(albumId));
        _albumId = albumId;
        _albumName = album.Name;
        _albumPhotoIds = ids;
        ShowSection(Section.Album);
    }

    private async void NewAlbum_Click(object sender, RoutedEventArgs e)
    {
        var name = await AskAlbumNameAsync(L("新建相簿"), "", L("创建"));
        if (name is null) return;
        long id = await Vm.CreateAlbumAsync(name);
        // 新建后直接打开它
        foreach (var c in AlbumNavList.Children)
            if (c is RadioButton rb && rb.Tag is long t && t == id) rb.IsChecked = true;
    }

    private async Task RenameAlbumAsync(AlbumItem album)
    {
        var name = await AskAlbumNameAsync(L("重命名相簿"), album.Name, L("重命名"));
        if (name is null || name == album.Name) return;
        await Vm.RenameAlbumAsync(album.Id, name);
    }

    private async Task DeleteAlbumAsync(AlbumItem album)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = CurrentTheme(Content.XamlRoot),
            Title = L($"是否删除相簿「{album.Name}」？"),
            Content = L("仅删除相簿，其中的照片不会被删除，仍保留在图库中。"),
            PrimaryButtonText = L("删除相簿"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await Vm.DeleteAlbumAsync(album.Id);
    }

    /// <summary>问相簿名字。取消或名字为空时返回 null。</summary>
    private async Task<string?> AskAlbumNameAsync(string title, string initial, string confirm)
    {
        var box = new TextBox { Text = initial, PlaceholderText = L("相簿名称"), MaxLength = 100 };
        box.SelectAll();
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = CurrentTheme(Content.XamlRoot),
            Title = title,
            Content = box,
            PrimaryButtonText = confirm,
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = initial.Trim().Length > 0,
        };
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Text.Trim().Length > 0;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        var name = box.Text.Trim();
        return name.Length > 0 ? name : null;
    }

    // ---------------- 「添加到相簿」菜单（查看器和多选共用） ----------------

    private void FillAlbumMenu(MenuFlyout menu, IReadOnlyCollection<long> ids, bool fromViewer)
    {
        menu.Items.Clear();
        foreach (var a in Vm.Albums)
        {
            if (_section == Section.Album && a.Id == _albumId && !fromViewer) continue;   // 多选时当前相簿没意义
            var item = new MenuFlyoutItem { Text = a.Name };
            long albumId = a.Id;
            string albumName = a.Name;
            item.Click += async (_, _) =>
            {
                await Vm.AddToAlbumAsync(albumId, ids);
                AfterAlbumAction(L($"已添加到「{albumName}」"), fromViewer);
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());

        var create = new MenuFlyoutItem { Text = L("新建相簿…"), Icon = new FontIcon { Glyph = "" } };
        create.Click += async (_, _) =>
        {
            var name = await AskAlbumNameAsync(L("新建相簿"), "", L("创建并添加"));
            if (name is null) return;
            await Vm.CreateAlbumAsync(name, ids);
            AfterAlbumAction(L($"已添加到新相簿「{name}」"), fromViewer);
        };
        menu.Items.Add(create);

        // 在相簿里看大图时：可以把这张移出当前相簿
        if (fromViewer && _section == Section.Album && ids.All(_albumPhotoIds.Contains))
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var remove = new MenuFlyoutItem { Text = L($"从「{_albumName}」移除"), Icon = new FontIcon { Glyph = "" } };
            remove.Click += async (_, _) =>
            {
                await Vm.RemoveFromAlbumAsync(_albumId, ids);
                AfterAlbumAction(L($"已从「{_albumName}」移除"), fromViewer);
            };
            menu.Items.Add(remove);
        }
    }

    private void AfterAlbumAction(string message, bool fromViewer)
    {
        if (!fromViewer)
        {
            EndSelection();
            ShowResult(message);
        }
    }

    // ---------------- 多选 ----------------

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (TimelineView.IsSelecting) EndSelection();
        else StartSelection();
    }

    private void StartSelection()
    {
        if (LibraryArea.Visibility != Visibility.Visible) return;
        TimelineView.IsSelecting = true;
        SelectButton.Content = L("完成");
        UpdateSelectionBar();
    }

    private void EndSelection()
    {
        if (TimelineView is null) return;
        TimelineView.IsSelecting = false;
        SelectButton.Content = L("选择");
        UpdateSelectionBar();
    }

    private void UpdateSelectionBar()
    {
        bool selecting = TimelineView.IsSelecting;
        SelectionBar.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        TrashBar.Visibility = !selecting && _section == Section.Trash && Vm.Trash.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlayButton();
        if (!selecting) return;
        int n = TimelineView.SelectedIds.Count;
        bool trash = _section == Section.Trash;
        SelectionText.Text = n == 0 ? L("选择照片") : L($"已选择 {n:N0} 项");
        SelAlbumButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        SelExportButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        SelShareButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        SelPlayButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        SelCompareButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        UpdateCompareButton();
        SelCardButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        UpdateCardButton();
        SelAdjustButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        SelVaultButton.Visibility = trash ? Visibility.Collapsed : Visibility.Visible;
        SelVaultButton.IsEnabled = n > 0 && _vaultMoveCts is null;
        SelAdjustButton.IsEnabled = n > 0;
        SelRestoreButton.Visibility = trash ? Visibility.Visible : Visibility.Collapsed;
        SelRemoveFromAlbumButton.Visibility = _section == Section.Album ? Visibility.Visible : Visibility.Collapsed;
        SelNotPersonButton.Visibility = _section == Section.PersonPhotos ? Visibility.Visible : Visibility.Collapsed;
        SelNotPersonButton.IsEnabled = n > 0;
        if (_section == Section.PersonPhotos) SelNotPersonText.Text = NotPersonText();
        SelExportButton.IsEnabled = SelShareButton.IsEnabled = SelPlayButton.IsEnabled = n > 0;
        SelAlbumButton.IsEnabled = SelRestoreButton.IsEnabled = SelRemoveFromAlbumButton.IsEnabled = SelDeleteButton.IsEnabled = n > 0;
    }

    private void SelAlbumMenu_Opening(object? sender, object e) =>
        FillAlbumMenu(SelAlbumMenu, TimelineView.SelectedIds, fromViewer: false);

    private async void SelRemoveFromAlbum_Click(object sender, RoutedEventArgs e)
    {
        var ids = TimelineView.SelectedIds;
        if (ids.Count == 0 || _section != Section.Album) return;
        await Vm.RemoveFromAlbumAsync(_albumId, ids);
        EndSelection();
        ShowResult(L($"已从「{_albumName}」移除 {ids.Count:N0} 项"));
    }

    private async void SelRestore_Click(object sender, RoutedEventArgs e)
    {
        var ids = TimelineView.SelectedIds;
        if (ids.Count == 0) return;
        await Vm.RestoreAsync(ids);
        EndSelection();
        ShowResult(L($"已恢复 {ids.Count:N0} 项"));
    }

    private async void SelDelete_Click(object sender, RoutedEventArgs e) => await DeleteSelectionAsync();

    private async Task DeleteSelectionAsync()
    {
        var ids = TimelineView.SelectedIds;
        if (ids.Count == 0) return;
        if (_section == Section.Trash)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                RequestedTheme = CurrentTheme(Content.XamlRoot),
                Title = L($"是否立即删除 {ids.Count:N0} 项？"),
                Content = L("文件将移至 Windows 回收站，SmartPhoto 中的收藏、编辑和相簿记录将一并删除。"),
                PrimaryButtonText = L("删除"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var msg = await Vm.DeleteNowAsync(ids);
            EndSelection();
            ShowResult(msg);
            return;
        }
        await Vm.TrashAsync(ids);
        EndSelection();
        ShowResult(L($"已将 {ids.Count:N0} 项移至「最近删除」，{Core.Storage.LibraryDatabase.TrashRetentionDays} 天内可恢复"));
    }

    // ---------------- 最近删除页 ----------------

    private async void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        var ids = Vm.Trash.Photos.Select(p => p.Id).ToList();
        if (ids.Count == 0) return;
        await Vm.RestoreAsync(ids);
        ShowResult(L($"已恢复 {ids.Count:N0} 项"));
    }

    /// <summary>排序菜单和按钮上的字跟着设置走。</summary>
    private void SyncTrashSortMenu()
    {
        var key = AppSettings.TrashSortKey;
        bool asc = AppSettings.TrashSortAscending;
        TrashSortTaken.IsChecked = key == Core.Timeline.TimelineDateKey.TakenAt;
        TrashSortTrashed.IsChecked = key == Core.Timeline.TimelineDateKey.TrashedAt;
        TrashSortDesc.IsChecked = !asc;
        TrashSortAsc.IsChecked = asc;
        TrashSortText.Text = key == Core.Timeline.TimelineDateKey.TrashedAt ? L("删除日期") : L("拍摄日期");
        ToolTipService.SetToolTip(TrashSortButton, L($"排序：按{TrashSortText.Text}，{(asc ? L("从旧到新") : L("从新到旧"))}"));
    }

    private void TrashSort_Click(object sender, RoutedEventArgs e)
    {
        if (sender == TrashSortTaken) AppSettings.TrashSortKey = Core.Timeline.TimelineDateKey.TakenAt;
        else if (sender == TrashSortTrashed) AppSettings.TrashSortKey = Core.Timeline.TimelineDateKey.TrashedAt;
        else if (sender == TrashSortDesc) AppSettings.TrashSortAscending = false;
        else if (sender == TrashSortAsc) AppSettings.TrashSortAscending = true;
        SyncTrashSortMenu();
        if (_section != Section.Trash) return;
        var index = CurrentViewIndex();
        TimelineView.SetIndex(index, resetScroll: true);   // 顺序整个变了，回到最上面
        if (Viewer.IsTrashMode) Viewer.ReplaceIndex(index);
        ApplyHeader();
    }

    private async void DeleteAllConfirm_Click(object sender, RoutedEventArgs e)
    {
        DeleteAllFlyout.Hide();
        if (Vm.Trash.Count == 0) return;
        ShowResult(await Vm.DeleteNowAsync(null));
    }

    /// <summary>标题下面的结果提示，几秒后自动关掉；可以带一个按钮（「撤销」），带按钮时留 10 秒。</summary>
    private void ShowResult(string message, string? actionText = null, Func<Task>? action = null)
    {
        ResultBar.Message = message;
        if (actionText is not null && action is not null)
        {
            var button = new Button { Content = actionText };
            button.Click += async (_, _) =>
            {
                ResultBar.IsOpen = false;
                try { await action(); }
                catch (Exception ex) { App.LogCrash("提示条的按钮", ex); }
            };
            ResultBar.ActionButton = button;
        }
        else ResultBar.ActionButton = null;
        ResultBar.IsOpen = true;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(action is null ? 6 : 10);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => { if (ResultBar.Message == message) ResultBar.IsOpen = false; };
        timer.Start();
    }

    // ---------------- 从手机导入 ----------------

    /// <summary>标题栏「导入」：打开导入页（侧边栏不选中任何项，和搜索结果一样）。</summary>
    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        foreach (var b in new[] { NavLibrary, NavMemories, NavMap, NavPeople, NavFavorites, NavLive, NavVideos, NavEdited, NavScreenshots, NavDuplicates, NavTrash, NavPrivate, NavSettings })
            b.IsChecked = false;
        foreach (var c in AlbumNavList.Children) if (c is RadioButton rb) rb.IsChecked = false;
        if (_section == Section.Search) { _section = Section.Library; SearchBox.Text = ""; }
        ShowSection(Section.Import);
        await ImportPageView.OnShownAsync();
    }

    // ---------------- 快捷键 ----------------

    /// <summary>焦点在输入框里时，快捷键留给输入框（Ctrl+A 全选文字、Delete 删字）。</summary>
    private bool KeysBelongToTextInput() =>
        FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox or AutoSuggestBox or PasswordBox;

    private bool GridHasKeys => !Viewer.IsOpen && !Slideshow.IsOpen && !Compare.IsOpen && !Cards.IsOpen && LibraryArea.Visibility == Visibility.Visible && !KeysBelongToTextInput();

    private void SelectAll_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!GridHasKeys) return;
        args.Handled = true;
        if (!TimelineView.IsSelecting) StartSelection();
        TimelineView.SelectAll();
    }

    private void EndSelection_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!GridHasKeys || !TimelineView.IsSelecting) return;
        args.Handled = true;
        EndSelection();
    }

    private async void DeleteSelection_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!GridHasKeys || !TimelineView.IsSelecting) return;
        args.Handled = true;
        await DeleteSelectionAsync();
    }
}
