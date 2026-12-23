using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Backup;

namespace SmartPhoto.ViewModels;

/// <summary>一次备份的选项（备份页的三步）。</summary>
public sealed record BackupOptions(BackupSelection Selection, string Folder, long MaxArchiveBytes, bool IncludeVault);

/// <summary>选中的照片有多少（备份页实时显示）。</summary>
public sealed record BackupSelectionSummary(int Files, long Bytes, int OnlineOnly, long OnlineOnlyBytes, int Over4Gb);

/// <summary>备份文件夹里已经有的备份（读它的 backup.json）。</summary>
public sealed record BackupFolderInfo(DateTime UpdatedUtc, int Archives, long ArchiveBytes, int Files, int Deleted, long DeletedBytes);

/// <summary>照片备份（docs/design/backup.md）：后台打包、进度、暂停 / 继续。</summary>
public sealed partial class MainViewModel
{
    /// <summary>FAT32 的单个文件上限（4 GiB − 1），留一点余量。</summary>
    public const long Fat32MaxFile = 4_000_000_000;

    private CancellationTokenSource? _backupCts;
    private BackupOptions? _pausedBackup;

    [ObservableProperty] public partial bool BackupRunning { get; set; }
    [ObservableProperty] public partial bool BackupPaused { get; set; }
    [ObservableProperty] public partial double BackupPercent { get; set; }
    [ObservableProperty] public partial string BackupProgressText { get; set; } = "";
    /// <summary>左边栏「备份」旁边：正在备份时是百分比，暂停时「已暂停」。</summary>
    [ObservableProperty] public partial string BackupSidebarText { get; set; } = "";
    /// <summary>上次备份的结果（成功、出错、跳过了哪些）。</summary>
    [ObservableProperty] public partial string BackupResultText { get; set; } = "";

    /// <summary><see cref="BackupResultText"/> 是成功的结果（不按文字判断：文字会翻译）。</summary>
    public bool BackupResultOk { get; private set; }
    /// <summary>备份结束（成功、出错、暂停）时通知备份页刷新「上次备份」。</summary>
    public event Action? BackupFinished;

    public string BackupLutDirectory => Path.Combine(DataDirectory, "luts");

    /// <summary>图库里所有的文件（后台读）。</summary>
    public Task<List<BackupCandidate>> LoadBackupCandidatesAsync() => Task.Run(() => _library.Database.GetBackupCandidates());

    public IReadOnlyList<Core.LibraryFolder> BackupFolders() => _library.Database.GetFolders();

    public IReadOnlyList<Core.Album> BackupAlbums() => _library.Database.GetAlbums();

    public HashSet<long> BackupAlbumPhotoIds(IEnumerable<long> albumIds)
    {
        var ids = new HashSet<long>();
        foreach (var a in albumIds) ids.UnionWith(_library.Database.GetAlbumPhotoIds(a));
        return ids;
    }

    public static BackupSelectionSummary Summarize(IReadOnlyList<BackupCandidate> candidates, BackupSelection selection)
    {
        var files = BackupPlanner.Select(candidates, selection);
        var byId = candidates.ToDictionary(c => c.PhotoId);
        int online = 0;
        long onlineBytes = 0;
        foreach (var f in files)
            if (f.PhotoId is { } id && byId[id].OnlineOnly) { online++; onlineBytes += f.Size; }
        return new BackupSelectionSummary(files.Count, files.Sum(f => f.Size), online, onlineBytes, files.Count(f => f.Size > Fat32MaxFile));
    }

    /// <summary>读备份文件夹里的清单；没有、读不了时 null（<paramref name="error"/> 说明为什么读不了）。</summary>
    public static BackupFolderInfo? ReadBackupFolder(string folder, out string? error)
    {
        error = null;
        try
        {
            if (BackupManifest.Load(folder) is not { } m) return null;
            var live = m.Entries.Where(e => !e.Deleted && e.Kind is BackupFileKind.Photo).ToList();
            var gone = m.Entries.Where(e => e.Deleted && e.Kind is BackupFileKind.Photo).ToList();
            return new BackupFolderInfo(m.UpdatedUtc, m.Archives.Count, m.Archives.Sum(a => a.Size), live.Count, gone.Count, gone.Sum(e => e.Size));
        }
        catch (NotSupportedException ex) { error = ex.Message; }
        catch (FormatException ex) { error = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = L("无法读取此文件夹中的备份：") + ex.Message; }
        return null;
    }

    /// <summary>
    /// 开始备份（第 2 节）。整个过程在后台：做数据库快照 → 列文件、和文件夹里上次的清单比 → 看空间 → 打包、核对。
    /// 返回出错时给用户看的话；成功、暂停时 null（结果在 <see cref="BackupResultText"/>）。
    /// </summary>
    public async Task<string?> StartBackupAsync(BackupOptions options)
    {
        if (BackupRunning || RestoreRunning) return null;
        _backupCts = new CancellationTokenSource();
        var ct = _backupCts.Token;
        _pausedBackup = null;
        BackupPaused = false;
        BackupRunning = true;
        BackupPercent = 0;
        BackupProgressText = L("正在准备…");
        BackupSidebarText = "0%";
        BackupResultOk = false;
        BackupResultText = "";
        AppSettings.BackupFolder = options.Folder;

        var started = DateTime.UtcNow;
        long startedBytes = -1;
        var progress = new Progress<BackupProgress>(p =>
        {
            if (!BackupRunning) return;
            if (startedBytes < 0) { startedBytes = p.BytesDone; started = DateTime.UtcNow; }
            double pct = p.BytesTotal > 0 ? 100.0 * p.BytesDone / p.BytesTotal : 100;
            BackupPercent = pct;
            BackupSidebarText = $"{pct:0}%";
            if (p.Verifying) { BackupProgressText = L($"正在校验 {p.Archive}（从磁盘读回比对）…"); return; }
            var secs = (DateTime.UtcNow - started).TotalSeconds;
            double speed = secs > 2 ? (p.BytesDone - startedBytes) / secs : 0;
            string rest = speed > 0 ? L(" · 剩余约 ") + Duration((p.BytesTotal - p.BytesDone) / speed) : "";
            BackupProgressText = L($"已打包 {Gb(p.BytesDone)} / {Gb(p.BytesTotal)} · {p.FilesDone:N0} / {p.FilesTotal:N0} 个文件")
                                 + (speed > 0 ? $" · {speed / 1e6:0} MB/s" : "") + rest;
        });

        string snapshot = Path.Combine(DataDirectory, "backup-snapshot.db");
        string? error = null;
        try
        {
            var outcome = await Task.Run(() => RunBackup(options, snapshot, progress, ct), ct);
            if (outcome.Error is not null) error = outcome.Error;
            else { BackupResultOk = true; BackupResultText = outcome.Text; }
        }
        catch (OperationCanceledException)
        {
            _pausedBackup = options;
            BackupPaused = true;
            BackupResultText = L("备份已暂停。已写入的压缩包均已保留；点击「继续」将从中断处继续备份（正在写入的压缩包将重新写入）。");
            BackupProgressText = BackupResultText;
        }
        catch (BackupVerifyException ex)
        {
            error = L($"{ex.Archive} 写入磁盘后读回校验，有 {ex.BadEntries.Count} 个文件不一致（第一个：{ex.BadEntries[0]}）。") +
                    L("此压缩包已删除，未计入备份。磁盘可能存在问题，建议更换磁盘后重试；再次备份时将重新打包这些文件。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = L("备份未完成：") + ex.Message + L("\n已写入的压缩包均已保留，再次备份时将从中断处继续。");
        }
        catch (Exception ex)
        {
            App.LogCrash("备份", ex);
            error = L("备份出错：") + ex.Message;
        }
        finally
        {
            try { if (File.Exists(snapshot)) File.Delete(snapshot); } catch (IOException) { }
            BackupRunning = false;
            BackupSidebarText = BackupPaused ? L("已暂停") : "";
            _backupCts.Dispose();
            _backupCts = null;
            BackupFinished?.Invoke();
        }
        if (error is not null) BackupResultText = error;
        return error;
    }

    /// <summary>暂停 = 停下来；已经核对过的包都记在清单里，继续时按清单接着做。</summary>
    public void PauseBackup() => _backupCts?.Cancel();

    public Task<string?> ResumeBackupAsync() =>
        _pausedBackup is { } o ? StartBackupAsync(o) : Task.FromResult<string?>(null);

    /// <summary>放弃暂停的备份（不再显示「继续」）。</summary>
    public void DiscardPausedBackup()
    {
        _pausedBackup = null;
        BackupPaused = false;
        BackupSidebarText = "";
    }

    private sealed record BackupOutcome(string? Error, string Text);

    private BackupOutcome RunBackup(BackupOptions o, string snapshot, IProgress<BackupProgress> progress, CancellationToken ct)
    {
        var db = _library.Database;
        var now = DateTime.UtcNow;
        Directory.CreateDirectory(o.Folder);

        BackupManifest? previous;
        try { previous = BackupManifest.Load(o.Folder); }
        catch (NotSupportedException ex) { return new(ex.Message, ""); }
        catch (FormatException ex) { return new(ex.Message + L("\n请改用空文件夹进行备份，或移走此 backup.json。"), ""); }

        // FAT32（很多 U 盘）：单个文件不能超过 4 GB——包最大 4 GB，比这还大的视频放不下
        bool fat32 = IsFat32(o.Folder);
        long max = fat32 ? Math.Min(o.MaxArchiveBytes, Fat32MaxFile) : o.MaxArchiveBytes;

        var candidates = db.GetBackupCandidates();
        var photos = BackupPlanner.Select(candidates, o.Selection);
        var tooBig = fat32 ? photos.Where(f => f.Size > Fat32MaxFile - 1_000_000).ToList() : [];
        if (tooBig.Count > 0) photos = [.. photos.Except(tooBig)];
        var files = BackupPlanner.WithSidecars(photos);
        files.AddRange(BackupPlanner.FromDirectory(BackupLutDirectory, "SmartPhoto/luts", BackupFileKind.Lut));
        if (o.IncludeVault) files.AddRange(BackupPlanner.FromDirectory(AppSettings.VaultRoot, "SmartPhoto/private", BackupFileKind.Vault));
        ct.ThrowIfCancellationRequested();

        long dbSize = db.WriteBackupSnapshot(snapshot);
        files.Insert(0, new BackupFile(BackupFile.DatabaseSource, BackupFile.DatabaseEntry, dbSize, now.Ticks, HashFile(snapshot), BackupFileKind.Database));
        var plan = BackupPlanner.Plan(previous, files);

        long need = plan.BytesToPack + 64L * 1024 * 1024;
        long free = FreeSpace(o.Folder);
        if (free >= 0 && free < need)
            return new(L($"「{o.Folder}」所在磁盘剩余 {Gb(free)}，本次需要写入 {Gb(plan.BytesToPack)}。请更换空间更大的磁盘，或仅备份部分内容。"), "");

        var result = BackupRunner.Run(o.Folder, previous, plan, max, now, snapshot, AppVersion(), progress, ct);

        var packedNow = result.Manifest.Entries.Where(e => result.Archives.Contains(e.Archive)).ToList();
        int photosPacked = packedNow.Count(e => e.Kind == BackupFileKind.Photo);
        bool dbPacked = packedNow.Any(e => e.Kind == BackupFileKind.Database);
        var lines = new List<string>();
        lines.Add(result.Archives.Count == 0
            ? L("备份已是最新：自上次备份以来没有新增或修改的照片，相簿、人物名字等也未更改。")
            : photosPacked == 0
                ? L($"备份完成：无新照片；{(dbPacked ? L("相簿、人物名字、编辑等图库数据已更改，") : "")}已打包 {Gb(result.BytesPacked)}，位于 {o.Folder}。")
                : L($"备份完成：本次打包 {photosPacked:N0} 张照片 / 视频，共 {Gb(result.BytesPacked)}，{result.Archives.Count} 个 zip 文件，位于 {o.Folder}。"));
        if (plan.Moved > 0) lines.Add(L($"{plan.Moved:N0} 个文件仅位置变更，未重新打包。"));
        if (plan.Deleted > 0) lines.Add(L($"{plan.Deleted:N0} 个文件已不在图库中，备份中的副本仍保留（{Gb(plan.DeletedBytes)}）。"));
        if (result.Skipped.Count > 0)
            lines.Add(L($"有 {result.Skipped.Count} 个文件在打包时无法读取，已跳过（第一个：{Path.GetFileName(result.Skipped[0].Path)}，{result.Skipped[0].Reason}）；下次备份时将重试。"));
        if (tooBig.Count > 0)
            lines.Add(L($"此磁盘为 FAT32 格式，无法存放超过 4 GB 的文件：{tooBig.Count} 个视频未备份（第一个：{Path.GetFileName(tooBig[0].Source)}）。"));
        return new(null, string.Join("\n", lines));
    }

    /// <summary>数据库快照的内容指纹（XxHash128，十六进制）：和上次一样就不再打包。</summary>
    private static string HashFile(string path)
    {
        var h = new System.IO.Hashing.XxHash128();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20)) h.Append(fs);
        return Convert.ToHexStringLower(h.GetCurrentHash());
    }

    private static bool IsFat32(string folder)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root && new DriveInfo(root).DriveFormat.StartsWith("FAT", StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return false; }
    }

    /// <summary>盘的剩余空间；拿不到（网络位置等）时 -1。</summary>
    public static long FreeSpace(string folder)
    {
        try { return Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : -1; }
        catch (Exception) { return -1; }
    }

    public static bool IsFat32Folder(string folder) => IsFat32(folder);

    private static string? AppVersion()
    {
        try { var v = Platform.AppInfo.Version; return $"{v.Major}.{v.Minor}.{v.Build}"; }
        catch (Exception) { return null; }
    }

    public static string Gb(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{bytes / 1e6:0} MB";

    private static string Duration(double seconds) =>
        seconds < 90 ? L("1 分钟") : seconds < 3600 ? L($"{seconds / 60:0} 分钟") : L($"{seconds / 3600:0.0} 小时");
}
