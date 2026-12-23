using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 看图模式：双击文件打开时，查看器里是那个文件所在文件夹的照片（<see cref="FolderView"/>），而不是图库。
///   · 不在图库里的文件（负数 id）：没有缩略图缓存、不能收藏；编辑后「另存为」一个新文件（原图不动）；
///     顶栏有「加入图库」，把文件夹加进图库并扫描，扫描完自动换成库里的记录。
///   · 已在图库里的文件和平常一样（收藏、保存编辑配方）。
/// </summary>
public sealed partial class PhotoViewer
{
    /// <summary>当前是看图模式（列表来自文件夹）。</summary>
    public bool IsFolderMode { get; private set; }

    /// <summary>「加入图库」：参数是文件夹路径，返回要提示给用户的话。</summary>
    public Func<string, Task<string>>? AddToLibrary { get; set; }

    /// <summary>正在看的文件（没打开时为 null）。</summary>
    public string? CurrentFilePath => IsOpen && _current >= 0 && _current < _index.Count ? _index.GetFullPath(_current) : null;

    private bool IsLoose(int i) => i >= 0 && i < _index.Count && FolderView.IsLoose(_index.Photos[i]);

    /// <summary>以看图模式打开：<paramref name="index"/> 来自 <see cref="FolderView.Build"/>。</summary>
    public void OpenFolder(TimelineIndex index, int start)
    {
        if (index.Count == 0) return;
        if (IsOpen && !_closing)
        {
            // 已经开着（比如又双击了一个文件）：直接换列表，不重放打开动画
            StopLive(immediate: true);
            DropLooseCache();
            _index = index;
            IsFolderMode = true;
            IsTrashMode = false;
            _ = ShowAtAsync(Math.Clamp(start, 0, index.Count - 1));
            return;
        }
        DropLooseCache();
        Open(index, start);
        IsFolderMode = true;
    }

    /// <summary>
    /// 看图模式下图库有变化（启动时载入完、加入图库后扫描完）：换成重新对过库的列表，当前文件不变。
    /// </summary>
    public void ReplaceFolderIndex(TimelineIndex index)
    {
        if (!IsOpen || _closing || !IsFolderMode || _current < 0 || _current >= _index.Count) return;
        var path = _index.GetFullPath(_current);
        int j = -1;
        for (int k = 0; k < index.Count; k++)
            if (string.Equals(index.GetFullPath(k), path, StringComparison.OrdinalIgnoreCase)) { j = k; break; }
        if (j < 0) return;
        bool becameKnown = IsLoose(_current) && !FolderView.IsLoose(index.Photos[j]);
        DropLooseCache();
        _index = index;
        _current = j;
        UpdateInfo(j);
        SetEditedState(_currentRecipe is not null);
        if (becameKnown) ShowToast(L("已加入图库"));
    }

    /// <summary>负数 id 只在一份列表里有意义：换列表时丢掉它们的解码缓存，免得对错文件。</summary>
    private void DropLooseCache()
    {
        foreach (var id in _cache.Keys.Where(id => id < 0).ToList())
        {
            _cache.Remove(id, out var d);
            d?.Bitmap.Dispose();
            _lru.Remove(id);
        }
    }

    private async void AddToLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (AddToLibrary is null || _current < 0 || _current >= _index.Count) return;
        var dir = Path.GetDirectoryName(_index.GetFullPath(_current));
        if (string.IsNullOrEmpty(dir)) return;
        AddToLibraryButton.IsEnabled = false;
        try
        {
            ShowToast(await AddToLibrary(dir));
        }
        catch (Exception ex)
        {
            ShowToast(L($"加入图库失败：{ex.Message}"));
        }
        finally
        {
            AddToLibraryButton.IsEnabled = true;
            Focus(FocusState.Programmatic);
        }
    }

    /// <summary>不在图库里的文件没有地方存配方：编辑结果另存为一个 JPEG（原图不动）。</summary>
    private async Task SaveLooseEditAsCopyAsync(EditRecipe recipe)
    {
        if (recipe.Normalized().IsIdentity) return;
        var source = _index.GetFullPath(_current);
        string? dest;
        try
        {
            var picker = new FileSavePicker(HostWindowId)
            {
                SuggestedFileName = L($"{Path.GetFileNameWithoutExtension(source)}_编辑"),
                DefaultFileExtension = ".jpg",
                SuggestedFolder = Path.GetDirectoryName(source) ?? "",
            };
            picker.FileTypeChoices.Add(L("JPEG 图像"), new List<string> { ".jpg" });
            dest = (await picker.PickSaveFileAsync())?.Path;
        }
        catch (Exception ex)
        {
            ShowToast(L($"无法打开保存对话框：{ex.Message}"));
            return;
        }
        Focus(FocusState.Programmatic);
        if (string.IsNullOrEmpty(dest)) return;

        LoadingRing.IsActive = true;
        ShowToast(L("正在保存副本…"), autoHide: false);
        try
        {
            var r = await Task.Run(() => EditExporter.ExportAsync(source, null, recipe, dest, CancellationToken.None));
            ShowToast(L($"已另存为 {r.Width} × {r.Height}（原图未修改）\n{dest}"));
        }
        catch (Exception ex)
        {
            ShowToast(L($"保存失败：{ex.Message}"));
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }
}
