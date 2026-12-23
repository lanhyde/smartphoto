using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Core.Vault;

namespace SmartPhoto.ViewModels;

/// <summary>私密相册：图库这边的移进 / 移出（docs/design/private-album.md 3）。界面在 Views/VaultPage。</summary>
public sealed partial class MainViewModel
{
    /// <summary>正在移进私密相册：后台的文字识别、重复分析暂停（见 IsPaused）。</summary>
    private volatile bool _vaultBusy;

    /// <summary>
    /// 移进私密相册：先停下扫描（扫描器拿着数据库连接时清不了空闲空间，也可能正读到要删的文件），
    /// 加密、核对、删原文件和图库记录，最后刷新时间线、恢复扫描。取消时已经移进去的保留。
    /// </summary>
    public async Task<VaultMoveResult> MoveToVaultAsync(PhotoVault vault, IReadOnlyList<long> photoIds,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        bool wasScanning = IsScanning;
        await StopScanAsync();
        // 后台的文字识别、重复分析、补缩略图先停：它们开着读事务时，最后清数据库（VACUUM 写回主文件）做不完
        _vaultBusy = true;
        Thumbnails.StopBackgroundFill();
        VaultMoveResult result;
        try
        {
            var mover = new VaultMover(vault, _library.Database, Thumbnails.CacheDirectory);
            // 停止时 MoveInAsync 不抛异常（已经移进去的照样清理），见 VaultMoveResult.Cancelled
            result = await Task.Run(() => mover.MoveInAsync(photoIds, progress, ct), CancellationToken.None);
        }
        finally
        {
            _vaultBusy = false;
            Thumbnails.StartBackgroundFill();
        }

        if (result.Done > 0)
        {
            // 时间线网格的内存缓存里还有这些照片的缩略图字节
            TimelineThumbnailsInvalidated?.Invoke(this, EventArgs.Empty);
            // 重复项的分组在内存里：含有移走的照片的组马上去掉（侧边栏数字、重复项页面）
            Duplicates?.Forget(photoIds);
            Memories.Forget(photoIds);   // 回忆里也马上拿掉
            // 先刷新时间线（移走的不在里面了），清缩略图时用它认出图库里还看得到的副本
            await RefreshPhotosAsync();
            var timeline = Timeline;
            await Task.Run(() => CleanTraces(result.Moved, timeline));
            bool scrubbed = result.DatabaseScrubbed || await Task.Run(_library.Database.ScrubFreeSpace);
            AppSettings.VaultScrubPending = !scrubbed;
            // 后台补缩略图可能正好在做其中一张（大的 RAW、视频要几秒）：30 秒后再扫一遍缓存
            var moved = result.Moved;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                var now = Timeline;
                VaultTraces.SweepThumbnails(Thumbnails.CacheDirectory, moved, id => now.IndexOf(id) >= 0);
            });
        }
        else await RefreshPhotosAsync();
        // 「拷贝编辑」是从移走的那张拷的：文件名忘掉（拷的调节还能粘贴）
        if (photoIds.Contains(_copiedLookFromId) && Timeline.IndexOf(_copiedLookFromId) < 0)
        {
            CopiedLookFrom = null;
            _copiedLookFromId = -1;
        }
        if (wasScanning || result.Done > 0) RequestScan(quiet: true);
        return result;
    }

    /// <summary>
    /// 数据库以外的痕迹（docs/design/private-album.md 3.3）：缩略图缓存（按版本戳，连以前的 id 留下的）、
    /// 分享 / 拖出的临时文件、日志里的路径。后台线程调用。
    /// </summary>
    private void CleanTraces(IReadOnlyList<MovedFile> moved, TimelineIndex timeline)
    {
        try
        {
            VaultTraces.SweepThumbnails(Thumbnails.CacheDirectory, moved, id => timeline.IndexOf(id) >= 0);
            VaultTraces.SweepTempExports(Platform.TempExports.AllRoots(), moved);
            var paths = moved.SelectMany(m => new[] { m.Path, Core.Sidecar.SidecarFile.PathFor(m.Path) });
            var logs = new[] { "crash.log", "sidecar.log", "import.log", "map.log" }.Select(n => Path.Combine(DataDirectory, n));
            VaultTraces.ScrubLogs(logs, paths);
            // 实况效果的缓存文件（循环、来回、长曝光）：按视频路径删（docs/design/live-effects.md 第 8 节）
            foreach (var m in moved) Imaging.LiveEffectCache.Forget(m.Path);
            // 找到的主体（抠图缓存，docs/design/subject-cutout.md 第 7、14 节）
            foreach (var m in moved) Imaging.CutoutService.Cache.Forget(m.Path);
            // 人脸裁剪的头像：移走的照片的脸已经跟着照片删了，留下的头像文件没主了
            FaceAvatars.SweepOrphans();
        }
        catch (Exception ex) { App.LogCrash("私密相册：清理痕迹", ex); }
    }

    /// <summary>
    /// 移出私密相册：解密回原来的文件夹（不在了就放进导入文件夹），然后把这些文件夹加进图库 / 扫描。
    /// 返回结果和要提示的话。
    /// </summary>
    public async Task<VaultMoveResult> MoveOutOfVaultAsync(PhotoVault vault, IReadOnlyList<VaultItem> items,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var fallback = AppSettings.ImportRoot;
        var mover = new VaultMover(vault, _library.Database, Thumbnails.CacheDirectory);
        VaultMoveResult result;
        try
        {
            result = await Task.Run(() => mover.MoveOutAsync(items, fallback, progress, ct), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            result = VaultMoveResult.Empty;
        }
        // 文件夹已经在图库里就只扫描，不在（原来的图库文件夹被移除了、或者放进了导入文件夹）就加进来
        foreach (var folder in result.RestoredPaths.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            await AddToLibraryAsync(folder);
        if (result.RestoredPaths.Count > 0) RequestScan();
        return result;
    }

    /// <summary>上次移进私密相册后没清成数据库的空闲空间：启动时再清一次（这时还没开始扫描）。</summary>
    private async Task ScrubIfPendingAsync()
    {
        if (!AppSettings.VaultScrubPending) return;
        try
        {
            if (await Task.Run(_library.Database.ScrubFreeSpace)) AppSettings.VaultScrubPending = false;
        }
        catch (Exception ex) { App.LogCrash("清理数据库空闲空间", ex); }
    }

}
