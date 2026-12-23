using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Platform;

namespace SmartPhoto.ViewModels;

/// <summary>最近删除（应用自己的回收站）和用户相簿。</summary>
public sealed partial class MainViewModel
{
    // ---------------- 最近删除 ----------------

    /// <summary>「最近删除」里的照片（按拍摄时间倒序，和时间线一样）。</summary>
    [ObservableProperty]
    public partial TimelineIndex Trash { get; set; } = TimelineIndex.Empty;

    [ObservableProperty]
    public partial string TrashCountText { get; set; } = "";

    partial void OnTrashChanged(TimelineIndex value) =>
        TrashCountText = value.Count > 0 ? value.Count.ToString("N0", Loc.Culture) : "";

    /// <summary>删除：移到「最近删除」，30 天内可以恢复。文件原地不动。</summary>
    public async Task TrashAsync(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return;
        await Task.Run(() => _library.Database.TrashPhotos(ids, DateTime.UtcNow));
        await RefreshPhotosAsync();
    }

    public async Task RestoreAsync(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return;
        await Task.Run(() => _library.Database.RestorePhotos(ids));
        await RefreshPhotosAsync();
    }

    /// <summary>
    /// 从「最近删除」里立即删除（ids 为 null = 全部）：文件（连同实况视频）移到 Windows 回收站，删掉记录。
    /// 返回给用户看的结果。
    /// </summary>
    public async Task<string> DeleteNowAsync(IReadOnlyCollection<long>? ids)
    {
        var all = ids ?? Trash.Photos.Select(p => p.Id).ToList();
        var (done, kept) = await Task.Run(() => Purge(_library.Database.GetTrashToPurge(DateTime.MaxValue, all)));
        await RefreshPhotosAsync();
        return kept == 0
            ? L($"已将 {done:N0} 项移至 Windows 回收站")
            : L($"已将 {done:N0} 项移至 Windows 回收站；{kept:N0} 项无法删除（不在本地磁盘或文件正被占用），仍保留在「最近删除」中");
    }

    /// <summary>启动时：放进「最近删除」超过 30 天的，移到 Windows 回收站。</summary>
    private async Task PurgeExpiredTrashAsync()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-LibraryDatabase.TrashRetentionDays);
            var (done, _) = await Task.Run(() => Purge(_library.Database.GetTrashToPurge(cutoff)));
            if (done > 0) await RefreshPhotosAsync();
        }
        catch (Exception) { }
    }

    /// <summary>逐个移到 Windows 回收站；成功（或文件本来就不在）的删记录，失败的留在「最近删除」里下次再试。</summary>
    private (int Done, int Kept) Purge(IReadOnlyList<(long Id, string Path, string? LiveVideoPath, string? RawPath)> items)
    {
        var gone = new List<long>();
        int kept = 0;
        foreach (var (id, path, live, raw) in items)
        {
            var r = RecycleBin.Send(path);
            if (r is RecycleBin.Result.Recycled or RecycleBin.Result.Missing)
            {
                gone.Add(id);
                if (live is not null) RecycleBin.Send(live);   // 视频部分失败了也无妨：下次扫描它会作为普通视频出现
                Imaging.LiveEffectCache.Forget(live);           // 循环、来回、长曝光的缓存文件（docs/design/live-effects.md 第 8 节）
                Imaging.CutoutService.Cache.Forget(path);       // 找到的主体（docs/design/subject-cutout.md 第 7 节）
                if (raw is not null) RecycleBin.Send(raw);     // RAW+JPEG 的 RAW（docs/design/raw.md）；失败了下次扫描它单独出现
                // 照片旁边的 sidecar 一起走（docs/design/sidecar.md 3.3）；没有就是 Missing
                RecycleBin.Send(Core.Sidecar.SidecarFile.PathFor(path));
            }
            else kept++;
        }
        _library.Database.DeletePhotoRecords(gone);
        // 删掉的照片的脸跟着没了：人脸裁剪的头像也删（docs/design/people-pets.md 第 7 节）
        if (gone.Count > 0) FaceAvatars.SweepOrphans();
        return (gone.Count, kept);
    }

    // ---------------- 拷贝编辑 / 粘贴编辑（docs/design/copy-paste-edits.md） ----------------

    /// <summary>拷下来的配方（只用它的调节和滤镜）；null = 还没拷过。只在内存里。</summary>
    public Core.Editing.EditRecipe? CopiedLook { get; private set; }

    /// <summary>从哪张拷的（文件名，提示里用）。</summary>
    public string? CopiedLookFrom { get; private set; }

    /// <summary>从哪张拷的（照片 id）：那张移进私密相册时把 <see cref="CopiedLookFrom"/> 忘掉。</summary>
    private long _copiedLookFromId = -1;

    /// <summary>拷的是视频的编辑：粘到视频上时连转、翻一起粘。</summary>
    private bool _copiedLookFromVideo;

    /// <summary>拷贝这张照片的调节和滤镜。没有可拷的（没编辑过、只裁剪旋转过、配方是新版本写的）返回 false。</summary>
    public async Task<bool> CopyLookAsync(long photoId)
    {
        Core.Editing.EditRecipe? recipe;
        try { recipe = await Task.Run(() => _library.Database.GetEdit(photoId)); }
        catch (Exception ex) when (ex is NotSupportedException or FormatException) { return false; }
        int i = Timeline.IndexOf(photoId);
        bool video = i >= 0 && Timeline.Photos[i].IsVideo;
        if (recipe is null || !(video ? recipe.HasVideoLook : recipe.HasLook)) return false;
        CopiedLook = recipe;
        _copiedLookFromVideo = video;
        CopiedLookFrom = i >= 0 ? System.IO.Path.GetFileName(Timeline.Photos[i].RelativePath) : null;
        _copiedLookFromId = photoId;
        return true;
    }

    /// <summary>
    /// 把拷来的调节和滤镜粘到这些照片和视频上（视频之间连转、翻一起粘；跳过最近删除里的、不在图库里的），刷新时间线。
    /// 返回结果（撤销用）和没粘的张数。
    /// </summary>
    public async Task<(Core.Editing.EditPaste.Result Result, int NotApplicable)> PasteLookAsync(IReadOnlyCollection<long> photoIds)
    {
        if (CopiedLook is not { } look) return (new Core.Editing.EditPaste.Result([], 0), 0);
        var timeline = Timeline;
        var targets = photoIds.Where(id => timeline.IndexOf(id) >= 0).ToList();
        var videos = targets.Where(id => timeline.Photos[timeline.IndexOf(id)].IsVideo).ToHashSet();
        bool fromVideo = _copiedLookFromVideo;
        var result = await Task.Run(() => Core.Editing.EditPaste.Apply(_library.Database, targets, look, videos.Contains, fromVideo));
        await RefreshPhotosAsync();
        return (result, photoIds.Count - targets.Count);
    }

    public async Task UndoPasteLookAsync(Core.Editing.EditPaste.Result result)
    {
        await Task.Run(() => Core.Editing.EditPaste.Undo(_library.Database, result));
        await RefreshPhotosAsync();
    }

    // ---------------- 批量导出 / 分享（docs/design/export-share.md） ----------------

    /// <summary>
    /// 要导出的照片（按时间线顺序）：原图路径、配方、实况视频（配方选了视频帧时）、改过的日期位置。
    /// 视频、最近删除里的、不在图库里的不导出，返回它们的张数。在 UI 线程调用，读库放在后台。
    /// </summary>
    internal async Task<(IReadOnlyList<Imaging.ExportItem> Items, int Skipped)> GetExportItemsAsync(IReadOnlyCollection<long> photoIds)
    {
        var timeline = Timeline;
        var picks = photoIds
            .Select(id => (Id: id, Index: timeline.IndexOf(id)))
            .Where(p => p.Index >= 0)
            .OrderBy(p => p.Index)
            .Select(p => (p.Id, Path: timeline.GetFullPath(p.Index), timeline.Photos[p.Index].IsVideo))
            .ToList();
        var items = await Task.Run(() =>
        {
            var states = _library.Database.GetDateLocation(picks.Select(p => p.Id)).ToDictionary(s => s.Id);
            var list = new List<Imaging.ExportItem>(picks.Count);
            foreach (var (id, path, isVideo) in picks)
            {
                Core.Editing.EditRecipe? recipe;
                try { recipe = _library.Database.GetEdit(id); }
                catch (Exception ex) when (ex is NotSupportedException or FormatException) { recipe = null; }   // 新版本的配方：导出原图
                var state = states.GetValueOrDefault(id);
                if (isVideo)
                {
                    // 视频：改过的重新做（写最终的拍摄时间和位置），没改过的给原文件
                    list.Add(new Imaging.ExportItem(id, path, null, recipe, null, IsVideo: true, Taken: state?.Effective() ?? default));
                    continue;
                }
                var live = recipe?.UsesLiveVideo == true ? _library.Database.FindLiveVideo(id) : null;
                var overrides = state is not null ? Core.Metadata.ExifOverrides.From(state) : null;
                list.Add(new Imaging.ExportItem(id, path, live, recipe, overrides));
            }
            return list;
        });
        return (items, photoIds.Count - items.Count);
    }

    /// <summary>
    /// 拖出去的文件（docs/design/drag-out.md）：没改过的给原文件（视频也是）；编辑过、改过日期位置的要渲染。
    /// 不在时间线上的（最近删除里的）不拖。
    /// </summary>
    internal async Task<IReadOnlyList<Imaging.DragSource>> GetDragSourcesAsync(IReadOnlyList<long> photoIds)
    {
        var timeline = Timeline;
        var picks = photoIds
            .Select(id => (Id: id, Index: timeline.IndexOf(id)))
            .Where(p => p.Index >= 0)
            .Select(p => (p.Id, Path: timeline.GetFullPath(p.Index), timeline.Photos[p.Index].IsVideo, timeline.Photos[p.Index].IsEdited))
            .ToList();
        return await Task.Run(() =>
        {
            var states = _library.Database.GetDateLocation(picks.Select(p => p.Id)).ToDictionary(s => s.Id);
            var list = new List<Imaging.DragSource>(picks.Count);
            foreach (var (id, path, isVideo, isEdited) in picks)
            {
                Core.Editing.EditRecipe? recipe = null;
                if (isEdited)
                {
                    try { recipe = _library.Database.GetEdit(id); }
                    catch (Exception ex) when (ex is NotSupportedException or FormatException) { }   // 新版本的配方：给原图
                }
                var overrides = !isVideo && states.TryGetValue(id, out var s) ? Core.Metadata.ExifOverrides.From(s) : null;
                if (!Core.Editing.DragOutPolicy.NeedsRender(isVideo, recipe, overrides))
                {
                    list.Add(new Imaging.DragSource(path, null));
                    continue;
                }
                if (isVideo)
                {
                    var taken = states.TryGetValue(id, out var vs) ? vs.Effective() : default;
                    list.Add(new Imaging.DragSource(path, new Imaging.ExportItem(id, path, null, recipe, null, IsVideo: true, Taken: taken)));
                    continue;
                }
                var live = recipe?.UsesLiveVideo == true ? _library.Database.FindLiveVideo(id) : null;
                list.Add(new Imaging.DragSource(path, new Imaging.ExportItem(id, path, live, recipe, overrides)));
            }
            return (IReadOnlyList<Imaging.DragSource>)list;
        });
    }

    // ---------------- 照片旁边的 sidecar（docs/design/sidecar.md） ----------------

    public bool SaveSidecars => AppSettings.SaveSidecars;

    /// <summary>设置里的开关：写和读一起开关；从关到开时已有的用户数据都重新写一遍。</summary>
    public async Task SetSaveSidecarsAsync(bool on)
    {
        AppSettings.SaveSidecars = on;
        await Task.Run(() => _library.SetSidecarsEnabled(on));
    }

    /// <summary>诊断页：「已写 N 个，待写 M 个（写不进去的文件夹：…）」。</summary>
    public string SidecarStatus()
    {
        if (!AppSettings.SaveSidecars) return L("已关闭：不写入也不读取。已写出的文件保留在原处。");
        var (pending, written) = _library.Database.CountSidecars();
        var text = L($"照片所在目录中已有 {written:N0} 个 .smartphoto.json，待写入 {pending:N0} 个。");
        var failed = _library.Sidecars.FailedFolders;
        if (failed.Count > 0) text += L($"\n暂时无法写入（只读、已拔出或离线，扫描后将重试）：{string.Join(L("、"), failed.Take(5))}{(failed.Count > 5 ? L(" 等") : "")}");
        return text;
    }

    /// <summary>已经写出去的 sidecar 数（关掉开关时提示用）。</summary>
    public int CountWrittenSidecars() => _library.Database.CountSidecars().Written;

    /// <summary>还剩几天会被移到 Windows 回收站（查看器、网格副标题用）。</summary>
    public static int DaysLeft(in TimelinePhoto p)
    {
        if (!p.IsTrashed) return LibraryDatabase.TrashRetentionDays;
        var expires = new DateTime(p.TrashedAtTicks, DateTimeKind.Utc).AddDays(LibraryDatabase.TrashRetentionDays);
        return Math.Max(0, (int)Math.Ceiling((expires - DateTime.UtcNow).TotalDays));
    }

    // ---------------- 用户相簿 ----------------

    public ObservableCollection<AlbumItem> Albums { get; } = new();

    /// <summary>相簿（数量、名字）变了：侧边栏要重建。</summary>
    public event EventHandler? AlbumsChanged;

    private async Task RefreshAlbumsAsync()
    {
        var albums = await Task.Run(_library.Database.GetAlbums);
        Albums.Clear();
        foreach (var a in albums) Albums.Add(new AlbumItem(a));
        AlbumsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>相簿里的照片 id（后台线程调用也可以）。</summary>
    public HashSet<long> GetAlbumPhotoIds(long albumId) => _library.Database.GetAlbumPhotoIds(albumId);

    public async Task<long> CreateAlbumAsync(string name, IReadOnlyCollection<long>? photoIds = null)
    {
        var id = await Task.Run(() =>
        {
            var albumId = _library.Database.CreateAlbum(name);
            if (photoIds is { Count: > 0 }) _library.Database.AddToAlbum(albumId, photoIds);
            return albumId;
        });
        await RefreshAlbumsAsync();
        return id;
    }

    public async Task RenameAlbumAsync(long albumId, string name)
    {
        await Task.Run(() => _library.Database.RenameAlbum(albumId, name));
        await RefreshAlbumsAsync();
    }

    public async Task DeleteAlbumAsync(long albumId)
    {
        await Task.Run(() => _library.Database.DeleteAlbum(albumId));
        await RefreshAlbumsAsync();
    }

    public async Task AddToAlbumAsync(long albumId, IReadOnlyCollection<long> photoIds)
    {
        await Task.Run(() => _library.Database.AddToAlbum(albumId, photoIds));
        await RefreshAlbumsAsync();
    }

    public async Task RemoveFromAlbumAsync(long albumId, IReadOnlyCollection<long> photoIds)
    {
        await Task.Run(() => _library.Database.RemoveFromAlbum(albumId, photoIds));
        await RefreshAlbumsAsync();
    }
}

public sealed class AlbumItem(Album album)
{
    public long Id { get; } = album.Id;
    public string Name { get; } = album.Name;
    public int Count { get; } = album.Count;
    public string CountText => Count > 0 ? Count.ToString("N0", Loc.Culture) : "";
}
