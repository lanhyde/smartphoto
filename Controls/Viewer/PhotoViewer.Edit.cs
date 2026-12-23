using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 查看器里和编辑有关的部分：
///   · 「编辑」(E)：打开编辑器；「完成」后保存配方，重新按配方显示；
///   · 「复原」：编辑过的照片才显示，确认后删掉配方（原图从没被改过）；
///   · 「导出」：原分辨率按配方渲染成 JPEG，保留 EXIF。
/// 配方存在数据库里，由外面通过 <see cref="InitializeEditing"/> 提供读写方法。
/// </summary>
public sealed partial class PhotoViewer
{
    private Func<long, EditRecipe?>? _editGetter;
    private Func<long, EditRecipe, Task<string?>>? _editSaver;
    private EditRecipe? _currentRecipe;     // 当前显示的这张用的配方
    private DispatcherQueueTimer? _toastTimer;
    private bool _editorWired;

    /// <summary>
    /// 导出时要写进 EXIF 的、用户改过的拍摄时间和位置（docs/design/date-location.md 3.6）；后台线程调用。
    /// 主窗口从数据库读；没改过返回 null。
    /// </summary>
    public Func<long, ExifOverrides?>? ExportOverrides { get; set; }

    /// <summary>
    /// 视频的拍摄时间（本地时间）和位置，用户改过的优先、去掉了位置就没有位置；后台线程调用。
    /// 「存这一帧为照片」和导出编辑过的视频时写进新文件（docs/design/video-edit.md 第 8、9 节）。
    /// </summary>
    public Func<long, (DateTime? TakenAt, (double Latitude, double Longitude)? Location)>? TakenInfo { get; set; }

    /// <summary>照片里认出来的文字的字数（还没识别为 0）：编辑器判断要不要提示上色用（docs/design/colorize.md 第 2 节）。</summary>
    public Func<long, int>? TextLength { get; set; }

    /// <summary>照片上的人脸框（0–1，转正后的原图坐标；后台线程调）：编辑器的自动增强用。</summary>
    public Func<long, IReadOnlyList<(double X, double Y, double W, double H)>>? FaceBoxes { get; set; }

    /// <summary>导出时文件对话框要挂在哪个窗口上。</summary>
    public Microsoft.UI.WindowId HostWindowId { get; set; }

    /// <param name="getter">读配方（后台线程调用；没编辑过返回 null；版本太新时抛 NotSupportedException）。</param>
    /// <param name="saver">保存配方（空配方 = 复原），返回新哈希。保存后外面会刷新时间线并调 <see cref="ReplaceIndex"/>。</param>
    public void InitializeEditing(Func<long, EditRecipe?> getter, Func<long, EditRecipe, Task<string?>> saver)
    {
        _editGetter = getter;
        _editSaver = saver;
        if (_editorWired) return;
        _editorWired = true;
        Editor.Saved += Editor_Saved;
        Editor.Cancelled += (_, _) => CloseEditor();
    }

    // 视频：图库外的不能编辑（编辑存在数据库里，照片那样「另存一份」对视频太慢）
    private bool CanEdit => IsOpen && !_closing && _current >= 0 && _current < _index.Count
                            && !(_index.Photos[_current].IsVideo && IsLoose(_current)) && _editGetter is not null;

    /// <summary>读配方；读不了（版本比程序新）时当作没编辑，显示原图。</summary>
    private EditRecipe? GetRecipe(long photoId)
    {
        if (_editGetter is null) return null;
        try { return _editGetter(photoId); }
        catch (NotSupportedException) { return null; }
        catch (FormatException) { return null; }
    }

    /// <summary>配方要用实况视频（主照片是视频帧、长曝光）时，找这张照片的实况视频（查数据库，后台线程调用）。</summary>
    private string? LiveVideoFor(long photoId, EditRecipe? recipe)
    {
        if (recipe?.UsesLiveVideo != true || _liveResolver is null) return null;
        try { return _liveResolver(photoId); }
        catch (Exception) { return null; }
    }

    private void SetEditedState(bool edited)
    {
        RevertButton.Visibility = edited && _editSaver is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>时间线数据刷新了（比如刚保存了编辑）：换成新的快照，当前照片不变。</summary>
    public void ReplaceIndex(TimelineIndex index)
    {
        if (!IsOpen || _closing || _current < 0 || _current >= _index.Count) return;
        int j = index.IndexOf(_index.Photos[_current].Id);
        if (j < 0) return;   // 这张已经不在库里了，保持旧快照
        _index = index;
        _current = j;
        UpdateInfo(j);
        SetEditedState(_currentRecipe is not null);
    }

    // ---------------- 编辑 ----------------

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        ExitSubjectMode();
        var photo = _index.Photos[_current];
        var path = _index.GetFullPath(_current);
        EditRecipe? recipe;
        try
        {
            recipe = await Task.Run(() => _editGetter!(photo.Id));
        }
        catch (NotSupportedException)
        {
            // 不能按旧理解去改、更不能覆盖新版本的配方
            ShowToast(L("此照片的编辑由更高版本的 SmartPhoto 创建，请使用新版本修改。"));
            return;
        }
        catch (FormatException)
        {
            recipe = null;
        }

        StopLive(immediate: true);
        double rs = XamlRoot?.RasterizationScale ?? 1.0;
        double maxSide = Math.Clamp(Math.Max(ActualWidth, ActualHeight) * rs * 1.5, 1600, 4096);
        if (photo.IsVideo)
        {
            // 视频：查看器这边先停下；预览用 1080 左右就够了（播放器每帧要拷一次）
            _videoPlayer?.Pause();
            UpdateVideoChrome();
            long id = photo.Id;
            Editor.SaveFrameHandler = (ms, r) => SaveVideoFrameAsync(id, path, ms, r);
            await Editor.OpenVideoAsync(path, L($"编辑 · {Path.GetFileName(photo.RelativePath)}"), recipe, Math.Min(maxSide, 1920));
            return;
        }
        // 实况照片：编辑器里多一个「实况」页，可以从视频里挑一帧当主照片
        var live = _liveResolver is null ? null : await Task.Run(() => _liveResolver(photo.Id));
        if (!VideoFrames.Exists(live)) live = null;
        int textLength = 0;
        if (TextLength is { } tl)
        {
            try { textLength = await Task.Run(() => tl(photo.Id)); }
            catch (Exception ex) { App.LogCrash("编辑器读文字", ex); }
        }
        IReadOnlyList<(double X, double Y, double W, double H)>? faces = null;
        if (FaceBoxes is { } fb)
        {
            try { faces = await Task.Run(() => fb(photo.Id)); }
            catch (Exception ex) { App.LogCrash("编辑器读人脸", ex); }
        }
        await Editor.OpenAsync(path, live, L($"编辑 · {Path.GetFileName(photo.RelativePath)}"), recipe, maxSide, textLength, faces);
    }

    /// <summary>「存这一帧为照片」：原尺寸 JPEG 放在视频旁边，写视频的拍摄时间（加上这一帧的位置）和位置。返回文件名。</summary>
    private async Task<string> SaveVideoFrameAsync(long id, string path, int ms, EditRecipe recipe)
    {
        var info = TakenInfo is { } f ? await Task.Run(() => f(id)) : (null, null);
        var saved = await VideoFrameSaver.SaveAsync(path, recipe, ms, info.TakenAt, info.Location, CancellationToken.None);
        return Path.GetFileName(saved);
    }

    private void CloseEditor()
    {
        Editor.Close();
        Focus(FocusState.Programmatic);
        // 循环、来回：编辑前停了，回来接着放（保存了的话下面按新配方重来）
        if (IsEffectLoop && !_effectPaused) PlayLive();
    }

    private async void Editor_Saved(object? sender, EditRecipe recipe)
    {
        if (_current < 0 || _current >= _index.Count || _editSaver is null) { CloseEditor(); return; }
        long id = _index.Photos[_current].Id;
        CloseEditor();
        if (IsLoose(_current))
        {
            await SaveLooseEditAsCopyAsync(recipe);
            return;
        }
        try
        {
            await _editSaver(id, recipe);
            AfterRecipeChanged(id);
            ShowToast(recipe.Normalized().IsIdentity ? L("已复原为原始照片") : L("已保存编辑（原图未修改）"));
        }
        catch (Exception ex)
        {
            ShowToast(L($"保存编辑失败：{ex.Message}"));
        }
    }

    private async void RevertConfirm_Click(object sender, RoutedEventArgs e)
    {
        RevertFlyout.Hide();
        if (_current < 0 || _current >= _index.Count || _editSaver is null) return;
        long id = _index.Photos[_current].Id;
        try
        {
            await _editSaver(id, EditRecipe.Identity);
            AfterRecipeChanged(id);
            ShowToast(L("已复原为原始照片"));
        }
        catch (Exception ex)
        {
            ShowToast(L($"复原失败：{ex.Message}"));
        }
        Focus(FocusState.Programmatic);
    }

    /// <summary>配方变了：丢掉这张的解码缓存，按新配方重新显示。</summary>
    private void AfterRecipeChanged(long photoId)
    {
        if (_cache.Remove(photoId, out var old)) old.Bitmap.Dispose();
        _lru.Remove(photoId);
        // 效果可能变了（循环、来回的小视频套了编辑）：实况标记和播放按新配方重来
        if (_livePhotoId == photoId) { StopLive(immediate: true); _livePhotoId = null; }
        if (_videoPhotoId == photoId) UnloadVideo();   // 视频按新配方从头放
        if (IsOpen && _current >= 0 && _current < _index.Count && _index.Photos[_current].Id == photoId)
            _ = ShowAtAsync(_current);
    }

    // ---------------- 导出 ----------------

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        if (_index.Photos[_current].IsVideo) { ExportVideoFile_Click(ExportButton); return; }
        // 循环、来回的照片：问导出照片还是视频
        if (sender == ExportButton && CanExportVideo)
        {
            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
            var photoItem = new MenuFlyoutItem { Text = L("导出为照片（JPEG）…") };
            photoItem.Click += (_, _) => Export_Click(photoItem, new RoutedEventArgs());
            var videoItem = new MenuFlyoutItem { Text = L($"导出为视频（{EffectLabel(_liveEffect)}，MP4）…") };
            videoItem.Click += ExportVideo_Click;
            menu.Items.Add(photoItem);
            menu.Items.Add(videoItem);
            menu.ShowAt(ExportButton);
            return;
        }
        var photo = _index.Photos[_current];
        var source = _index.GetFullPath(_current);
        var folder = Path.GetDirectoryName(source) ?? "";

        // 尺寸、质量、去掉位置 / 设备信息（docs/design/export-share.md）
        var options = await Controls.ExportOptionsDialog.ShowAsync(XamlRoot, L("导出"), L("选择位置…"), ViewModels.AppSettings.ExportOptions);
        Focus(FocusState.Programmatic);
        if (options is null) return;
        ViewModels.AppSettings.ExportOptions = options;

        string? dest;
        try
        {
            // 建议的名字不会是原图自己（同一个文件夹、同名时加「_导出」）
            var picker = new FileSavePicker(HostWindowId)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(ExportNaming.SuggestFileName(source, folder)),
                DefaultFileExtension = ".jpg",
                SuggestedFolder = folder,
            };
            picker.FileTypeChoices.Add(L("JPEG 图像"), new List<string> { ".jpg" });
            var result = await picker.PickSaveFileAsync();
            dest = result?.Path;
        }
        catch (Exception ex)
        {
            ShowToast(L($"无法打开保存对话框：{ex.Message}"));
            return;
        }
        Focus(FocusState.Programmatic);
        if (string.IsNullOrEmpty(dest)) return;

        LoadingRing.IsActive = true;
        ShowToast(L("正在导出…"), autoHide: false);
        try
        {
            var recipe = await Task.Run(() => GetRecipe(photo.Id));
            var live = await Task.Run(() => LiveVideoFor(photo.Id, recipe));
            var overrides = ExportOverrides is { } get ? await Task.Run(() => get(photo.Id)) : null;
            var r = await Task.Run(() => EditExporter.ExportAsync(source, live, recipe, dest, CancellationToken.None, overrides, options));
            ShowToast(L($"已导出 {r.Width} × {r.Height}{ExportNote(r, options.Combine(overrides), options)}\n{dest}"));
        }
        catch (Exception ex)
        {
            ShowToast(L($"导出失败：{ex.Message}"));
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    /// <summary>循环、来回、视频还在、在图库里：能导出为视频。</summary>
    private bool CanExportVideo => CanEdit && !IsTrashMode && !IsLoose(_current) && _livePath is not null
                                   && _liveEffect is LiveEffect.Loop or LiveEffect.Bounce && _livePhotoId == _index.Photos[_current].Id;

    /// <summary>
    /// 「导出为视频…」（docs/design/live-effects.md 第 10 节第 5 条）：MP4、无声，一遍重复到大约 6 秒，
    /// 大小和视频一样（套了裁剪、调色、滤镜）。
    /// </summary>
    private async void ExportVideo_Click(object sender, RoutedEventArgs e)
    {
        if (!CanExportVideo || _livePath is not { } video) return;
        var photo = _index.Photos[_current];
        var source = _index.GetFullPath(_current);
        var folder = Path.GetDirectoryName(source) ?? "";
        var effect = _liveEffect;
        string? dest;
        try
        {
            var picker = new FileSavePicker(HostWindowId)
            {
                SuggestedFileName = $"{Path.GetFileNameWithoutExtension(source)}_{EffectLabel(effect)}",
                DefaultFileExtension = ".mp4",
                SuggestedFolder = folder,
            };
            picker.FileTypeChoices.Add(L("MP4 视频"), new List<string> { ".mp4" });
            var result = await picker.PickSaveFileAsync();
            dest = result?.Path;
        }
        catch (Exception ex)
        {
            ShowToast(L($"无法打开保存对话框：{ex.Message}"));
            return;
        }
        Focus(FocusState.Programmatic);
        if (string.IsNullOrEmpty(dest)) return;

        LoadingRing.IsActive = true;
        ShowToast(L("正在导出视频…"), autoHide: false);
        try
        {
            var recipe = await Task.Run(() => GetRecipe(photo.Id)) ?? new EditRecipe { LiveEffect = effect };
            await LiveEffectCache.ExportVideoAsync(video, recipe with { LiveEffect = effect }, dest, null, CancellationToken.None);
            ShowToast(L($"已导出视频（{EffectLabel(effect)}，约 {LiveEffectCache.ExportSec:0} 秒，无声）\n{dest}"));
        }
        catch (Exception ex)
        {
            ShowToast(L($"导出视频失败：{ex.Message}"));
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    /// <summary>「（含 EXIF）」「（含 EXIF，写进了调整后的拍摄时间和位置）」「（含 EXIF，去掉了位置、相机和设备信息）」</summary>
    private static string ExportNote(EditExporter.Result r, ExifOverrides? o, ExportOptions? options = null)
    {
        if (r.ExifDroppedForPrivacy) return L("（无法仅移除所选信息，为防止泄露，未写入任何 EXIF）");
        if (r.ExifTooLarge) return L("（原图的 EXIF 过大，导出的文件中不含拍摄时间、位置等信息）");
        bool device = options?.RemoveDeviceInfo == true && r.ExifCopied;
        if (!r.DateLocationWritten || o is null)
            return r.ExifCopied ? device ? L("（含 EXIF，已移除相机和设备信息）") : L("（含 EXIF）") : "";
        var parts = new List<string>();
        var written = (o.TakenAt is not null, o.Location is not null) switch
        {
            (true, true) => L("拍摄时间和位置"),
            (true, false) => L("拍摄时间"),
            (false, true) => L("位置"),
            _ => null,
        };
        if (written is not null) parts.Add(L($"已写入调整后的{written}"));
        if (o.RemoveLocation) parts.Add(device ? L("已移除位置、相机和设备信息") : L("已移除位置"));
        else if (device) parts.Add(L("已移除相机和设备信息"));
        return L($"（{(r.ExifCopied ? L("含 EXIF，") : "")}{string.Join(L("，"), parts)}）");
    }

    // ---------------- 提示 ----------------

    private Func<Task>? _toastAction;

    private void ShowToast(string text, bool autoHide = true)
    {
        ToastText.Text = text;
        ToastAction.Visibility = Visibility.Collapsed;
        _toastAction = null;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer ??= CreateToastTimer();
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(4);
        if (autoHide) _toastTimer.Start();
    }

    /// <summary>主窗口用：在大图上显示一句提示（几秒后消失）。</summary>
    public void ShowMessage(string text) => ShowToast(text);

    /// <summary>带一个按钮的提示（「已调整日期 · 撤销」），10 秒后消失。主窗口在大图打开时用它。</summary>
    public void ShowActionToast(string text, string actionText, Func<Task> action)
    {
        ShowToast(text);
        ToastAction.Content = actionText;
        ToastAction.Visibility = Visibility.Visible;
        _toastAction = action;
        _toastTimer!.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(10);
        _toastTimer.Start();
    }

    private async void ToastAction_Click(object sender, RoutedEventArgs e)
    {
        var action = _toastAction;
        _toastAction = null;
        ToastBorder.Visibility = Visibility.Collapsed;
        Focus(FocusState.Programmatic);   // 按钮跟着提示一起隐藏了：焦点拿回来，否则 Esc、方向键都没反应
        if (action is null) return;
        try { await action(); }
        catch (Exception ex) { App.LogCrash("大图提示的按钮", ex); }
    }

    private DispatcherQueueTimer CreateToastTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromSeconds(4);
        t.IsRepeating = false;
        t.Tick += (_, _) => ToastBorder.Visibility = Visibility.Collapsed;
        return t;
    }
}
