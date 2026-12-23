using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Backup;

namespace SmartPhoto.ViewModels;

/// <summary>从备份恢复（docs/design/backup.md 第 2、4 节）：后台拿出文件、加进图库扫描、合并用户数据。</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _restoreCts;

    [ObservableProperty] public partial bool RestoreRunning { get; set; }
    [ObservableProperty] public partial double RestorePercent { get; set; }
    [ObservableProperty] public partial string RestoreProgressText { get; set; } = "";
    /// <summary>上次恢复的结果。</summary>
    [ObservableProperty] public partial string RestoreResultText { get; set; } = "";
    public bool RestoreSucceeded { get; private set; }
    public event Action? RestoreFinished;

    /// <summary>读备份文件夹里的清单（可以选文件夹，也可以选其中一个 zip）。</summary>
    public static (string Folder, BackupManifest? Manifest, string? Error) LoadBackup(string path)
    {
        var folder = File.Exists(path) ? Path.GetDirectoryName(path)! : path;
        try
        {
            if (BackupManifest.Load(folder) is { } m) return (folder, m, null);
            return (folder, null, L("此文件夹中没有 SmartPhoto 的备份（未找到 backup.json）。"));
        }
        catch (NotSupportedException ex) { return (folder, null, ex.Message); }
        catch (FormatException ex) { return (folder, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (folder, null, L("无法读取此文件夹：") + ex.Message); }
    }

    /// <summary>按选项算恢复计划（看现在的图库和目标位置，不写盘）。</summary>
    public Task<RestorePlan> PlanRestoreAsync(string folder, BackupManifest manifest, RestoreOptions options) =>
        Task.Run(() => RestorePlanner.Plan(folder, manifest, options, _library.Database.GetBackupCandidates(), BackupLutDirectory, AppSettings.VaultRoot));

    /// <summary>
    /// 开始恢复：拿出文件 → 目标文件夹加进图库、扫描 → 合并相簿、人物名字等。
    /// 停下以后再恢复一次会认出已经拿出来的文件，接着做。
    /// </summary>
    public async Task StartRestoreAsync(string folder, BackupManifest manifest, RestoreOptions options)
    {
        if (RestoreRunning || BackupRunning) return;
        _restoreCts = new CancellationTokenSource();
        var ct = _restoreCts.Token;
        RestoreRunning = true;
        RestoreSucceeded = false;
        RestorePercent = 0;
        RestoreProgressText = L("正在准备…");
        RestoreResultText = "";
        BackupSidebarText = L("恢复 0%");
        var snapshot = Path.Combine(DataDirectory, "restore-snapshot.db");
        var lines = new List<string>();
        try
        {
            var plan = await PlanRestoreAsync(folder, manifest, options);
            var progress = new Progress<RestoreProgress>(p =>
            {
                if (!RestoreRunning) return;
                double pct = p.BytesTotal > 0 ? 90.0 * p.BytesDone / p.BytesTotal : 90;   // 最后 10% 留给扫描和合并
                RestorePercent = pct;
                BackupSidebarText = L($"恢复 {pct:0}%");
                RestoreProgressText = L($"正在解压 {Gb(p.BytesDone)} / {Gb(p.BytesTotal)} · {p.FilesDone:N0} / {p.FilesTotal:N0} 个文件 · {p.Archive}");
            });
            var result = await Task.Run(() => RestoreRunner.Run(plan, plan.Database is null ? null : snapshot, progress, ct), ct);
            bool vaultRestored = result.Copied.Any(i => i.Entry.Kind == BackupFileKind.Vault);
            if (vaultRestored) AppSettings.VaultConfigured = true;

            // 恢复到的文件夹要在图库里：已经在某个图库文件夹里面就只扫描，不然加进去
            RestoreProgressText = L("正在将照片添加到图库（扫描）…");
            RestorePercent = 92;
            var notAdded = new List<string>();
            foreach (var root in plan.LibraryRoots)
            {
                if (!Directory.Exists(root)) continue;
                if (await Task.Run(() => _library.FindFolderCovering(root)) is not null) continue;
                var (_, error) = await Task.Run(() => _library.TryAddFolder(root));
                if (error is not null) notAdded.Add(L($"{root}（{error}）"));
            }
            await RefreshFoldersAsync();
            RequestScan();
            if (_scanLoop is { } loop) { try { await loop; } catch (Exception) { } }
            ct.ThrowIfCancellationRequested();

            // 合并用户数据：备份里的照片 id → 现在的
            RestoreProgressText = L("正在合并相簿、人物名字、编辑…");
            RestorePercent = 96;
            Core.Storage.RestoreMergeResult? merged = null;
            string? mergeError = null;
            if (result.DatabaseExtracted)
            {
                (merged, mergeError) = await Task.Run(() =>
                {
                    var db = _library.Database;
                    if (db.PrepareBackupDatabase(snapshot) is { } err) return ((Core.Storage.RestoreMergeResult?)null, err);
                    var restoredPaths = plan.Photos.Where(i => i.Action is not RestoreAction.InLibrary).Select(i => i.Target).ToList();
                    var byPath = db.GetPhotoIdsByPath(restoredPaths);
                    var map = new Dictionary<long, long>();
                    foreach (var i in plan.Photos)
                    {
                        if (i.Entry.PhotoId is not { } b) continue;
                        if (i.CurrentPhotoId is { } cur) map[b] = cur;
                        else if (byPath.TryGetValue(i.Target, out var id)) map[b] = id;
                    }
                    return (db.MergeFromBackup(snapshot, map), (string?)null);
                });
            }
            else if (plan.Database is not null) mergeError = L("无法读取备份中的图库数据（相簿、人物名字未恢复）。");

            await RefreshPhotosAsync();
            await RefreshAlbumsAsync();
            NotifyPeopleChanged();
            _library.Sidecars.RetryFailedNow();

            int photosCopied = result.Copied.Count(i => i.Entry.Kind == BackupFileKind.Photo);
            lines.Add(L($"恢复完成：已恢复 {photosCopied:N0} 张照片 / 视频") +
                      (plan.PhotosInLibrary > 0 ? L($"，{plan.PhotosInLibrary:N0} 张已在图库中（已跳过）") : "") + L("。"));
            int renamed = result.Copied.Count(i => i.Entry.Kind == BackupFileKind.Photo && i.Action == RestoreAction.CopyRenamed);
            if (renamed > 0) lines.Add(L($"{renamed:N0} 张与现有文件同名但内容不同，已重命名并添加「(恢复)」。"));
            if (merged is { } m)
            {
                var parts = new List<string>();
                if (m.AlbumPhotos > 0) parts.Add(L($"相簿 {m.AlbumPhotos:N0} 张") + (m.AlbumsCreated > 0 ? L($"（新建 {m.AlbumsCreated} 个相簿）") : ""));
                if (m.PeopleNamed > 0) parts.Add(L($"人物名字 {m.PeopleNamed} 个"));
                if (m.FacesCopied > 0) parts.Add(L($"人脸 {m.FacesCopied:N0} 张（无需重新识别）"));
                if (m.Edits > 0) parts.Add(L($"编辑 {m.Edits:N0} 张"));
                if (m.PhotosWithUserData > 0) parts.Add(L($"收藏、日期、位置 {m.PhotosWithUserData:N0} 张"));
                if (parts.Count > 0) lines.Add(L("已合并回图库：") + string.Join(L("，"), parts) + L("。"));
            }
            if (mergeError is not null) lines.Add(mergeError);
            if (vaultRestored) lines.Add(L("私密相册已恢复，请使用原密码打开。"));
            else if (RestorePlanner.VaultSkipped(plan, options)) lines.Add(L("备份中的私密相册未恢复：本机已有私密相册（不会覆盖）。"));
            if (result.Failed.Count > 0)
            {
                var (item, reason) = result.Failed[0];
                lines.Add(L($"有 {result.Failed.Count:N0} 个文件未能恢复（第一个：{Path.GetFileName(item.Target)}，{reason}）。"));
            }
            if (notAdded.Count > 0) lines.Add(L("以下文件夹未能添加到图库，请在设置中手动添加：") + string.Join(L("；"), notAdded));
            RestoreSucceeded = result.Failed.Count == 0 && mergeError is null && notAdded.Count == 0;
        }
        catch (OperationCanceledException)
        {
            lines.Clear();
            lines.Add(L("恢复已停止。已解压的文件均已保留；再次恢复时将识别这些文件并继续。"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lines.Clear();
            lines.Add(L("恢复未完成：") + ex.Message + L("\n已解压的文件均已保留，再次恢复时将从中断处继续。"));
        }
        catch (Exception ex)
        {
            App.LogCrash("恢复", ex);
            lines.Clear();
            lines.Add(L("恢复出错：") + ex.Message);
        }
        finally
        {
            try { foreach (var f in new[] { snapshot, snapshot + "-wal", snapshot + "-shm" }) if (File.Exists(f)) File.Delete(f); }
            catch (IOException) { }
            RestoreRunning = false;
            BackupSidebarText = BackupPaused ? L("已暂停") : "";
            _restoreCts.Dispose();
            _restoreCts = null;
        }
        RestoreResultText = string.Join("\n", lines);
        RestoreFinished?.Invoke();
    }

    public void StopRestore() => _restoreCts?.Cancel();
}
