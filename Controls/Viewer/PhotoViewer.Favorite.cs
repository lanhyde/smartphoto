using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SmartPhoto.Controls.Viewer;

/// <summary>大图里的收藏按钮（心形）。</summary>
public sealed partial class PhotoViewer
{
    private const string HeartGlyph = "\uEB51";
    private const string HeartFillGlyph = "\uEB52";

    private Func<long, bool, Task>? _favoriteSetter;

    /// <summary>
    /// 刚点过、还没反映到照片快照里的收藏状态。保存后外面会刷新时间线并调 <see cref="ReplaceIndex"/>，
    /// 但在「收藏」相簿里取消收藏时，新快照里已经没有这张了，快照换不过来，就靠这里记住。
    /// </summary>
    private readonly Dictionary<long, bool> _favoriteOverrides = new();

    /// <param name="setter">设置收藏状态（照片 id, 是否收藏），完成后外面刷新时间线。</param>
    public void InitializeFavorites(Func<long, bool, Task> setter) => _favoriteSetter = setter;

    private bool CanFavorite => IsOpen && !_closing && _current >= 0 && _current < _index.Count && _favoriteSetter is not null
                                && !IsLoose(_current);

    private bool IsCurrentFavorite()
    {
        var p = _index.Photos[_current];
        return _favoriteOverrides.TryGetValue(p.Id, out var f) ? f : p.IsFavorite;
    }

    private void UpdateFavoriteButton()
    {
        if (_current < 0 || _current >= _index.Count) return;
        bool fav = IsCurrentFavorite();
        FavoriteIcon.Glyph = fav ? HeartFillGlyph : HeartGlyph;
        ToolTipService.SetToolTip(FavoriteButton, fav ? L("取消收藏 (.)") : L("收藏 (.)"));
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        ToggleFavorite();
        Focus(FocusState.Programmatic);   // 方向键继续翻页
    }

    private async void ToggleFavorite()
    {
        if (!CanFavorite) return;
        long id = _index.Photos[_current].Id;
        bool fav = !IsCurrentFavorite();
        _favoriteOverrides[id] = fav;
        UpdateFavoriteButton();
        try
        {
            await _favoriteSetter!(id, fav);
        }
        catch (Exception ex)
        {
            _favoriteOverrides.Remove(id);
            UpdateFavoriteButton();
            ShowToast(L($"收藏失败：{ex.Message}"));
        }
    }
}
