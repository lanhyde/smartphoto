using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 查看器里的删除和相簿：
///   · 平常：「删除」(Delete) 移到最近删除（不用确认，30 天内可恢复），接着显示下一张；「添加到相簿」菜单。
///   · 最近删除里打开（<see cref="IsTrashMode"/>）：顶栏只有「恢复」和「删除」（立即删除，要确认）。
/// 实际的数据库操作由外面提供。
/// </summary>
public sealed partial class PhotoViewer
{
    /// <summary>当前列表是「最近删除」。</summary>
    public bool IsTrashMode { get; private set; }

    /// <summary>移到最近删除。</summary>
    public Func<long, Task>? TrashPhoto { get; set; }

    /// <summary>从最近删除恢复。</summary>
    public Func<long, Task>? RestorePhoto { get; set; }

    /// <summary>立即删除（移到 Windows 回收站），返回提示文字。</summary>
    public Func<long, Task<string>>? DeletePhotoNow { get; set; }

    /// <summary>打开「添加到相簿」菜单时由外面填菜单项（参数：菜单、照片 id）。</summary>
    public Action<MenuFlyout, long>? FillAlbumMenu { get; set; }

    private bool CanTrash => IsOpen && !_closing && _current >= 0 && _current < _index.Count && !IsLoose(_current);

    /// <summary>按模式决定顶栏显示哪些按钮（UpdateInfo 里调用）。</summary>
    private void UpdateLibraryButtons(in TimelinePhoto p)
    {
        bool loose = FolderView.IsLoose(p);
        bool trash = IsTrashMode;
        var normal = !trash && !loose;
        DeleteButton.Visibility = normal && TrashPhoto is not null ? Visibility.Visible : Visibility.Collapsed;
        AlbumButton.Visibility = normal && FillAlbumMenu is not null ? Visibility.Visible : Visibility.Collapsed;
        ShareButton.Visibility = normal && ShareRequested is not null ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.Visibility = trash ? Visibility.Visible : Visibility.Collapsed;
        DeleteNowButton.Visibility = trash ? Visibility.Visible : Visibility.Collapsed;
        if (trash)
        {
            FavoriteButton.Visibility = Visibility.Collapsed;
            EditButton.Visibility = Visibility.Collapsed;
            ExportButton.Visibility = Visibility.Collapsed;
            RevertButton.Visibility = Visibility.Collapsed;
            int days = DaysLeft(p);
            DateText.Text += days > 0 ? L($"  ·  {days} 天后删除") : L("  ·  即将删除");
        }
    }

    private static int DaysLeft(in TimelinePhoto p)
    {
        var expires = new DateTime(p.TrashedAtTicks, DateTimeKind.Utc).AddDays(LibraryDatabase.TrashRetentionDays);
        return Math.Max(0, (int)Math.Ceiling((expires - DateTime.UtcNow).TotalDays));
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        _ = TrashCurrentAsync();
        Focus(FocusState.Programmatic);
    }

    private async Task TrashCurrentAsync()
    {
        if (!CanTrash || TrashPhoto is null) return;
        long id = _index.Photos[_current].Id;
        RemoveCurrentFromList();
        try
        {
            await TrashPhoto(id);
            ShowToast(L("已移至「最近删除」，30 天内可恢复"));
        }
        catch (Exception ex)
        {
            ShowToast(L($"删除失败：{ex.Message}"));
        }
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (!IsOpen || _current < 0 || _current >= _index.Count || RestorePhoto is null) return;
        long id = _index.Photos[_current].Id;
        RemoveCurrentFromList();
        try
        {
            await RestorePhoto(id);
            ShowToast(L("已恢复到图库"));
        }
        catch (Exception ex)
        {
            ShowToast(L($"恢复失败：{ex.Message}"));
        }
        Focus(FocusState.Programmatic);
    }

    private async void DeleteNowConfirm_Click(object sender, RoutedEventArgs e)
    {
        DeleteNowFlyout.Hide();
        if (!IsOpen || _current < 0 || _current >= _index.Count || DeletePhotoNow is null) return;
        long id = _index.Photos[_current].Id;
        RemoveCurrentFromList();
        try
        {
            ShowToast(await DeletePhotoNow(id));
        }
        catch (Exception ex)
        {
            ShowToast(L($"删除失败：{ex.Message}"));
        }
        Focus(FocusState.Programmatic);
    }

    /// <summary>当前这张不再属于这个列表了：接着显示下一张（最后一张就显示上一张），列表空了就关闭。</summary>
    private void RemoveCurrentFromList()
    {
        long id = _index.Photos[_current].Id;
        var next = _index.Filter(p => p.Id != id);
        if (next.Count == 0)
        {
            Close();
            return;
        }
        StopLive(immediate: true);
        if (_cache.Remove(id, out var old)) old.Bitmap.Dispose();
        _lru.Remove(id);
        int i = Math.Min(_current, next.Count - 1);
        _index = next;
        _ = ShowAtAsync(i, slideFrom: 1);
    }

    private void AlbumMenu_Opening(object? sender, object e)
    {
        AlbumMenu.Items.Clear();
        if (_current < 0 || _current >= _index.Count || FillAlbumMenu is null) return;
        FillAlbumMenu(AlbumMenu, _index.Photos[_current].Id);
    }
}
