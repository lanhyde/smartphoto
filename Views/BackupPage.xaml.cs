using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Backup;
using System.Threading.Tasks;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>照片备份页（docs/design/backup.md 第 2 节）。</summary>
public sealed partial class BackupPage : UserControl
{
    private static readonly int[] Sizes = [1, 4, 10, 25];

    public MainViewModel Vm { get; private set; } = null!;
    private WindowId _windowId;
    private List<BackupCandidate>? _candidates;
    private readonly List<(CheckBox Box, object Key)> _choices = [];
    private bool _ready;

    public BackupPage()
    {
        InitializeComponent();
    }

    public void Initialize(MainViewModel vm, WindowId windowId)
    {
        Vm = vm;
        _windowId = windowId;
        Bindings.Update();
        Vm.PropertyChanged += Vm_PropertyChanged;
        Vm.BackupFinished += () => DispatcherQueue.TryEnqueue(() => { ShowResult(); RefreshFolderInfo(); UpdateRunState(); });
        Vm.RestoreFinished += () => DispatcherQueue.TryEnqueue(() => { ShowRestoreResult(); UpdateRunState(); _ = UpdateRestorePreviewAsync(); });

        int gb = AppSettings.BackupMaxGb;
        OneFileRadio.IsChecked = gb == 0;
        SplitRadio.IsChecked = gb != 0;
        SizeCombo.SelectedIndex = Math.Max(0, Array.IndexOf(Sizes, gb == 0 ? 4 : gb));
        VaultCheck.IsChecked = AppSettings.BackupIncludeVault;
        ScopeChoice.SelectedIndex = 0;
        FolderBox.Text = AppSettings.BackupFolder;
        _ready = true;
        UpdateRunState();
    }

    /// <summary>每次打开这一页：重新读图库（照片可能变了）。</summary>
    public async void OnShown()
    {
        try
        {
            _candidates = await Vm.LoadBackupCandidatesAsync();
            BuildChoices();
            UpdateSummary();
            RefreshFolderInfo();
            UpdateRunState();
        }
        catch (Exception ex) { App.LogCrash("备份页", ex); }
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.BackupRunning) or nameof(MainViewModel.BackupPaused) or nameof(MainViewModel.RestoreRunning))
            UpdateRunState();
    }

    private void UpdateRunState()
    {
        if (Vm is null) return;
        bool running = Vm.BackupRunning, paused = Vm.BackupPaused;
        RunCard.Visibility = running || paused ? Visibility.Visible : Visibility.Collapsed;
        RunTitle.Text = running ? L("正在备份") : L("备份已暂停");
        PauseButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        ResumeButton.Visibility = paused && !running ? Visibility.Visible : Visibility.Collapsed;
        DiscardButton.Visibility = paused && !running ? Visibility.Visible : Visibility.Collapsed;
        RunHint.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        SetupPanel.Opacity = running || Vm.RestoreRunning ? 0.5 : 1;
        SetupPanel.IsHitTestVisible = !running && !Vm.RestoreRunning;
        RestoreRunCard.Visibility = Vm.RestoreRunning ? Visibility.Visible : Visibility.Collapsed;
        RestoreSetupPanel.Opacity = Vm.RestoreRunning || running ? 0.5 : 1;
        RestoreSetupPanel.IsHitTestVisible = !Vm.RestoreRunning && !running;
        if (Vm.RestoreRunning) ShowRestoreMode(true);
        UpdateRestoreStartEnabled();
        UpdateStartEnabled();
    }

    // ---------------- 1. 备份什么 ----------------

    private void Scope_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        BuildChoices();
        UpdateSummary();
    }

    private void BuildChoices()
    {
        _choices.Clear();
        ChoiceHost.Children.Clear();
        int scope = ScopeChoice.SelectedIndex;
        ChoiceHost.Visibility = scope > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (scope <= 0 || _candidates is null) return;

        IEnumerable<(object Key, string Text)> items = scope switch
        {
            1 => Vm.BackupFolders().Select(f =>
            {
                var inFolder = _candidates.Where(c => c.FolderId == f.Id && !c.Trashed).ToList();
                return ((object)f.Id, L($"{f.Path}（{inFolder.Count:N0} 个，{MainViewModel.Gb(inFolder.Sum(c => c.Size))}）"));
            }),
            2 => _candidates.Where(c => !c.Trashed).GroupBy(c => c.TakenAt.Year).OrderByDescending(g => g.Key)
                .Select(g => ((object)g.Key, L($"{g.Key} 年（{g.Count():N0} 个，{MainViewModel.Gb(g.Sum(c => c.Size))}）"))),
            _ => Vm.BackupAlbums().Select(a => ((object)a.Id, L($"{a.Name}（{a.Count:N0} 张）"))),
        };
        foreach (var (key, text) in items)
        {
            var box = new CheckBox { Content = text, IsChecked = true, Margin = new Thickness(0, 0, 8, 0) };
            ToolTipService.SetToolTip(box, text);
            box.Click += Option_Changed;
            _choices.Add((box, key));
            ChoiceHost.Children.Add(box);
        }
        if (_choices.Count == 0)
            ChoiceHost.Children.Add(new TextBlock { Text = scope == 3 ? L("暂无相簿。") : L("无可选项。"), Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppTextSecondaryBrush"] });
    }

    private BackupSelection Selection()
    {
        bool trash = TrashCheck.IsChecked == true;
        var picked = _choices.Where(c => c.Box.IsChecked == true).Select(c => c.Key).ToList();
        return ScopeChoice.SelectedIndex switch
        {
            1 => new BackupSelection(FolderIds: picked.Cast<long>().ToHashSet(), IncludeTrash: trash),
            2 => new BackupSelection(Years: picked.Cast<int>().ToHashSet(), IncludeTrash: trash),
            3 => new BackupSelection(PhotoIds: Vm.BackupAlbumPhotoIds(picked.Cast<long>()), IncludeTrash: trash),
            _ => new BackupSelection(IncludeTrash: trash),
        };
    }

    private BackupSelectionSummary? _summary;

    private void UpdateSummary()
    {
        if (_candidates is null) { SummaryText.Text = L("正在读取图库…"); return; }
        _summary = MainViewModel.Summarize(_candidates, Selection());
        SummaryText.Text = _summary.Files == 0 ? L("未选择照片。") : L($"{_summary.Files:N0} 个文件，{MainViewModel.Gb(_summary.Bytes)}");
        var notes = new List<string>();
        if (_summary.OnlineOnly > 0)
            notes.Add(L($"其中 {_summary.OnlineOnly:N0} 个仅存储在云端（网盘「仅在线」），备份时将先下载（约 {MainViewModel.Gb(_summary.OnlineOnlyBytes)}）。"));
        SummaryNote.Text = string.Join("\n", notes);
        SummaryNote.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateDriveInfo();
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        AppSettings.BackupIncludeVault = VaultCheck.IsChecked == true;
        AppSettings.BackupMaxGb = OneFileRadio.IsChecked == true ? 0 : Sizes[Math.Max(0, SizeCombo.SelectedIndex)];
        UpdateSummary();
    }

    private void Size_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        SplitRadio.IsChecked = true;
        Option_Changed(sender, e);
    }

    // ---------------- 3. 放在哪里 ----------------

    private async void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            var result = await picker.PickSingleFolderAsync();
            if (result is not null) FolderBox.Text = result.Path;
        }
        catch (Exception ex) { App.LogCrash("选备份文件夹", ex); }
    }

    private void Folder_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        ResultBar.IsOpen = false;   // 上次的结果是别的文件夹的
        RefreshFolderInfo();
        UpdateDriveInfo();
    }

    private string Folder => FolderBox.Text.Trim().Trim('"');

    private bool FolderValid => Folder.Length > 2 && Path.IsPathFullyQualified(Folder);

    private void RefreshFolderInfo()
    {
        if (!FolderValid) { LastCard.Visibility = Visibility.Collapsed; return; }
        var info = MainViewModel.ReadBackupFolder(Folder, out var error);
        if (info is null && error is null) { LastCard.Visibility = Visibility.Collapsed; return; }
        LastCard.Visibility = Visibility.Visible;
        if (error is not null) { LastText.Text = error; return; }
        var lines = new List<string>
        {
            L($"上次备份：{info!.UpdatedUtc.ToLocalTime():yyyy年M月d日 HH:mm} · {info.Files:N0} 个照片 / 视频 · {info.Archives} 个 zip，共 {MainViewModel.Gb(info.ArchiveBytes)}"),
        };
        if (_candidates is not null && _summary is not null)
            lines.Add(L("再次备份时仅打包上次备份后新增或修改的内容。"));
        if (info.Deleted > 0)
            lines.Add(L($"备份中有 {info.Deleted:N0} 个文件已不在图库中（{MainViewModel.Gb(info.DeletedBytes)}），将保留以备不时之需。"));
        LastText.Text = string.Join("\n", lines);
    }

    private void UpdateDriveInfo()
    {
        var warns = new List<string>();
        if (!FolderValid)
        {
            DriveText.Text = Folder.Length == 0 ? "" : L("请输入完整路径，例如 F:\\SmartPhoto 备份");
        }
        else
        {
            long free = MainViewModel.FreeSpace(Folder);
            string root = Path.GetPathRoot(Folder) ?? Folder;
            DriveText.Text = free >= 0 ? L($"{root.TrimEnd('\\')} 剩余 {MainViewModel.Gb(free)}") : "";
            if (_summary is not null && free >= 0 && free < _summary.Bytes)
                warns.Add(L($"空间可能不足：待备份内容共 {MainViewModel.Gb(_summary.Bytes)}（若此文件夹中已有备份，则仅打包新增内容，实际占用可能较少）。"));
            if (Vm.BackupFolders().Any(f => string.Equals(Path.GetPathRoot(f.Path), root, StringComparison.OrdinalIgnoreCase)))
                warns.Add(L("照片也在此磁盘上：若硬盘损坏，备份将与照片一同丢失。建议备份到另一块硬盘。"));
            if (Vm.BackupFolders().Any(f => Folder.StartsWith(f.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || string.Equals(Folder.TrimEnd('\\'), f.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                warns.Add(L("此文件夹位于图库的照片文件夹内，请选择图库以外的文件夹。"));
            if (MainViewModel.IsFat32Folder(Folder))
                warns.Add(L("此磁盘为 FAT32 格式：每个包最大 4 GB，超过 4 GB 的视频无法存放（将在结果中列出）。") +
                          (_summary is { Over4Gb: > 0 } s ? L($"所选照片中有 {s.Over4Gb} 个此类视频。") : ""));
        }
        WarnText.Text = string.Join("\n", warns);
        WarnText.Visibility = warns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateStartEnabled();
    }

    private bool InsideLibrary =>
        FolderValid && Vm.BackupFolders().Any(f => (Folder.TrimEnd('\\') + "\\").StartsWith(f.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));

    private void UpdateStartEnabled()
    {
        if (Vm is null) return;
        StartButton.IsEnabled = !Vm.BackupRunning && !Vm.RestoreRunning && FolderValid && !InsideLibrary && _summary is { Files: > 0 };
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(Folder) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { App.LogCrash("打开备份文件夹", ex); }
    }

    // ---------------- 开始 / 暂停 ----------------

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ResultBar.IsOpen = false;
            long max = OneFileRadio.IsChecked == true ? long.MaxValue : Sizes[Math.Max(0, SizeCombo.SelectedIndex)] * 1_000_000_000L;
            var options = new BackupOptions(Selection(), Folder, max, VaultCheck.IsChecked == true);
            await Vm.StartBackupAsync(options);
        }
        catch (Exception ex) { App.LogCrash("开始备份", ex); }
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => Vm.PauseBackup();

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        try { ResultBar.IsOpen = false; await Vm.ResumeBackupAsync(); }
        catch (Exception ex) { App.LogCrash("继续备份", ex); }
    }

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        Vm.DiscardPausedBackup();
        UpdateRunState();
    }

    private void ShowResult()
    {
        var text = Vm.BackupResultText;
        if (string.IsNullOrEmpty(text) || Vm.BackupPaused) { ResultBar.IsOpen = false; return; }
        bool ok = Vm.BackupResultOk;
        ResultBar.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ResultBar.Title = ok ? "" : L("备份未完成");
        ResultBar.Message = text;
        ResultBar.IsOpen = true;
    }

    // ---------------- 从备份恢复 ----------------

    private string? _restoreFolder;
    private BackupManifest? _restoreManifest;
    private readonly List<(CheckBox Box, RestoreFolder Folder)> _restoreChoices = [];
    private RestorePlan? _restorePlan;
    private int _previewVersion;

    private void RestoreMode_Click(object sender, RoutedEventArgs e) => ShowRestoreMode(true);

    private void BackMode_Click(object sender, RoutedEventArgs e) => ShowRestoreMode(false);

    private void ShowRestoreMode(bool restore)
    {
        bool was = RestoreModePanel.Visibility == Visibility.Visible;
        BackupModePanel.Visibility = restore ? Visibility.Collapsed : Visibility.Visible;
        RestoreModePanel.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        RestoreModeButton.Visibility = restore ? Visibility.Collapsed : Visibility.Visible;
        BackModeButton.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = restore ? L("从备份恢复") : L("备份");
        if (restore && !was && string.IsNullOrEmpty(RestoreSourceBox.Text))
            RestoreSourceBox.Text = AppSettings.BackupFolder;   // 默认上次备份的文件夹
    }

    private async void PickRestoreSource_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            if (await picker.PickSingleFolderAsync() is { } r) RestoreSourceBox.Text = r.Path;
        }
        catch (Exception ex) { App.LogCrash("选备份文件夹", ex); }
    }

    private async void PickRestoreTarget_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            if (await picker.PickSingleFolderAsync() is { } r) { RestoreTargetBox.Text = r.Path; RestoreOtherRadio.IsChecked = true; }
        }
        catch (Exception ex) { App.LogCrash("选恢复到的文件夹", ex); }
    }

    private void RestoreSource_Changed(object sender, TextChangedEventArgs e)
    {
        RestoreResultBar.IsOpen = false;
        var path = RestoreSourceBox.Text.Trim().Trim('"');
        _restoreManifest = null;
        _restoreChoices.Clear();
        RestoreFolderHost.Children.Clear();
        RestoreContentPanel.Visibility = Visibility.Collapsed;
        if (path.Length < 3 || !Path.IsPathFullyQualified(path) || !(Directory.Exists(path) || File.Exists(path)))
        {
            RestoreSourceText.Text = path.Length == 0 ? "" : L("未找到此文件夹。");
            UpdateRestoreStartEnabled();
            return;
        }
        var (folder, manifest, error) = MainViewModel.LoadBackup(path);
        if (manifest is null) { RestoreSourceText.Text = error ?? ""; UpdateRestoreStartEnabled(); return; }
        _restoreFolder = folder;
        _restoreManifest = manifest;
        var folders = RestorePlanner.Folders(manifest);
        int photos = folders.Sum(f => f.Files);
        RestoreSourceText.Text = L($"最近一次备份：{manifest.UpdatedUtc.ToLocalTime():yyyy年M月d日 HH:mm} · {photos:N0} 个照片 / 视频，{MainViewModel.Gb(folders.Sum(f => f.Bytes))} · {manifest.Archives.Count} 个 zip");

        foreach (var f in folders)
        {
            var box = new CheckBox
            {
                Content = L($"{f.OriginalPath ?? f.Label}（{f.Files:N0} 个，{MainViewModel.Gb(f.Bytes)}）"),
                IsChecked = true,
            };
            box.Click += RestoreOption_Changed;
            _restoreChoices.Add((box, f));
            RestoreFolderHost.Children.Add(box);
        }
        int deleted = folders.Sum(f => f.DeletedFiles);
        RestoreDeletedCheck.Content = L($"同时恢复备份时已从图库删除的 {deleted:N0} 个项目");
        RestoreDeletedCheck.IsChecked = false;
        RestoreDeletedCheck.Visibility = deleted > 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreLutCheck.Visibility = manifest.Entries.Any(x => x.Kind == BackupFileKind.Lut && !x.Deleted) ? Visibility.Visible : Visibility.Collapsed;
        RestoreVaultCheck.Visibility = manifest.Entries.Any(x => x.Kind == BackupFileKind.Vault && !x.Deleted) ? Visibility.Visible : Visibility.Collapsed;
        // 原来的位置都还在（同一台电脑、盘符一样）就默认放回原处，不然另选文件夹
        bool originalOk = folders.All(f => f.OriginalAvailable);
        if (RestoreOriginalRadio.IsChecked != true && RestoreOtherRadio.IsChecked != true)
        {
            RestoreOriginalRadio.IsChecked = originalOk;
            RestoreOtherRadio.IsChecked = !originalOk;
        }
        RestoreContentPanel.Visibility = Visibility.Visible;
        _ = UpdateRestorePreviewAsync();
    }

    private void RestoreTarget_Changed(object sender, TextChangedEventArgs e)
    {
        if (RestoreTargetBox.Text.Length > 0) RestoreOtherRadio.IsChecked = true;
        _ = UpdateRestorePreviewAsync();
    }

    private void RestoreOption_Changed(object sender, RoutedEventArgs e) => _ = UpdateRestorePreviewAsync();

    private string RestoreTarget => RestoreTargetBox.Text.Trim().Trim('"');

    private RestoreOptions? CurrentRestoreOptions(out string? problem)
    {
        problem = null;
        bool original = RestoreOriginalRadio.IsChecked == true;
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (box, f) in _restoreChoices)
        {
            // 原来的位置在不在：不在的（别的电脑、拔掉的盘）放回原处时选不了
            bool usable = !original || f.OriginalAvailable;
            box.IsEnabled = usable;
            if (usable && box.IsChecked == true) labels.Add(f.Label);
        }
        var missing = _restoreChoices.Where(c => original && !c.Folder.OriginalAvailable).Select(c => c.Folder.OriginalPath ?? c.Folder.Label).ToList();
        RestoreTargetNote.Text = missing.Count > 0 ? L("原位置不在此电脑上（或磁盘未连接），无法恢复到原处：") + string.Join(L("、"), missing) + L("。请另选一个文件夹。") : "";
        RestoreTargetNote.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!original)
        {
            if (RestoreTarget.Length < 3 || !Path.IsPathFullyQualified(RestoreTarget)) { problem = L("请选择恢复目标文件夹。"); return null; }
        }
        if (labels.Count == 0) { problem = L("未选择要恢复的文件夹。"); return null; }
        return new RestoreOptions(original ? RestoreTargetMode.Original : RestoreTargetMode.Folder, original ? null : RestoreTarget,
            labels, RestoreDeletedCheck.IsChecked == true, RestoreLutCheck.IsChecked == true, RestoreVaultCheck.IsChecked == true);
    }

    private async Task UpdateRestorePreviewAsync()
    {
        int version = ++_previewVersion;
        _restorePlan = null;
        UpdateRestoreStartEnabled();
        if (_restoreManifest is null || _restoreFolder is null) return;
        var options = CurrentRestoreOptions(out var problem);
        if (options is null) { RestorePreviewText.Text = problem ?? ""; RestoreWarnText.Visibility = Visibility.Collapsed; return; }
        RestorePreviewText.Text = L("正在检查图库中已有的照片…");
        RestorePlan plan;
        try { plan = await Vm.PlanRestoreAsync(_restoreFolder, _restoreManifest, options); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (version == _previewVersion) RestorePreviewText.Text = L("无法计算：") + ex.Message;
            return;
        }
        if (version != _previewVersion) return;   // 期间又改了选项
        _restorePlan = plan;

        var lines = new List<string>();
        lines.Add(plan.PhotosToCopy == 0
            ? L($"要恢复的 {plan.PhotosInLibrary:N0} 张均已在图库中，无需复制；相簿、人物名称等仍将合并。")
            : L($"{plan.PhotosToCopy:N0} 张需要复制（{MainViewModel.Gb(plan.BytesToCopy)}）") + (plan.PhotosInLibrary > 0 ? L($"，{plan.PhotosInLibrary:N0} 张已在图库中，将跳过。") : L("。")));
        if (plan.PhotosRenamed > 0) lines.Add(L($"{plan.PhotosRenamed:N0} 张与目标位置的现有文件同名但内容不同：不会覆盖，将重命名并添加「(恢复)」。"));
        RestorePreviewText.Text = string.Join("\n", lines);

        var warns = new List<string>();
        if (plan.MissingArchives is { Count: > 0 } miss)
            warns.Add(L($"备份文件夹中缺少 {miss.Count} 个包（{string.Join(L("、"), miss.Take(3))}{(miss.Count > 3 ? "…" : "")}），其中的照片无法恢复。"));
        var dest = options.Mode == RestoreTargetMode.Folder ? options.TargetFolder! : plan.LibraryRoots.FirstOrDefault();
        if (dest is not null && MainViewModel.FreeSpace(dest) is var free and >= 0 && free < plan.BytesToCopy)
            warns.Add(L($"{Path.GetPathRoot(dest)?.TrimEnd('\\')} 仅剩 {MainViewModel.Gb(free)}，无法容纳 {MainViewModel.Gb(plan.BytesToCopy)}。"));
        if (options.Mode == RestoreTargetMode.Folder && Vm.BackupFolders().Any(f => (RestoreTarget.TrimEnd('\\') + "\\").StartsWith(f.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            warns.Add(L("此文件夹位于图库中：恢复的照片将直接出现在图库中（仅作提示，不影响恢复）。"));
        if (RestorePlanner.VaultSkipped(plan, options))
            warns.Add(L("此电脑上已有私密相册：备份中的私密相册不会恢复（不覆盖现有相册）。"));
        RestoreWarnText.Text = string.Join("\n", warns);
        RestoreWarnText.Visibility = warns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateRestoreStartEnabled();
    }

    private void UpdateRestoreStartEnabled()
    {
        if (Vm is null) return;
        StartRestoreButton.IsEnabled = _restorePlan is not null && !Vm.RestoreRunning && !Vm.BackupRunning;
    }

    private async void StartRestore_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_restoreManifest is null || _restoreFolder is null || CurrentRestoreOptions(out _) is not { } options) return;
            RestoreResultBar.IsOpen = false;
            await Vm.StartRestoreAsync(_restoreFolder, _restoreManifest, options);
        }
        catch (Exception ex) { App.LogCrash("开始恢复", ex); }
    }

    private void StopRestore_Click(object sender, RoutedEventArgs e) => Vm.StopRestore();

    private void ShowRestoreResult()
    {
        if (string.IsNullOrEmpty(Vm.RestoreResultText)) return;
        RestoreResultBar.Severity = Vm.RestoreSucceeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        RestoreResultBar.Title = "";
        RestoreResultBar.Message = Vm.RestoreResultText;
        RestoreResultBar.IsOpen = true;
    }
}
