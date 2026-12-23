using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Import;
using SmartPhoto.Import;

namespace SmartPhoto.ViewModels;

public enum ImportPageState
{
    /// <summary>没有连着的设备。</summary>
    NoDevice,
    /// <summary>正在检查设备 / 正在列出（还没有任何项目）。</summary>
    Loading,
    /// <summary>设备连着但读不到存储：iPhone 锁屏、没点「允许」；Android 仅充电。</summary>
    NeedsPermission,
    /// <summary>网格可用（列出中也可能已经是这个状态：边列边显示）。</summary>
    Ready,
    Error,
}

/// <summary>
/// 导入页（式样书 docs/design/phone-import.md 第 2、5 节）：选设备 → 列出（最新的先显示）→ 勾选 → 导入到 根\年\月 → 入库扫描。
/// </summary>
public sealed partial class ImportViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DispatcherQueue _dispatcher;
    private readonly List<ImportItem> _all = new();
    private WpdDeviceSource? _device;
    private ImportDedupe? _dedupe;
    private CancellationTokenSource? _listCts;
    private CancellationTokenSource? _importCts;
    private bool _bulk;   // 全选 / 全不选时不逐个重算摘要

    public ImportViewModel(MainViewModel main, DispatcherQueue dispatcher)
    {
        _main = main;
        _dispatcher = dispatcher;
        ImportRoot = AppSettings.ImportRoot;
        // 上次导入被强制中断（应用被杀、断电）留下的临时目录（式样书第 6 节）
        var root = ImportRoot;
        _ = Task.Run(() =>
        {
            try { ImportRunner.CleanupStaleStaging(root); }
            catch (Exception ex) { ImportLog.Write(L($"清理临时目录失败：{ImportLog.Describe(ex)}")); }
        });
    }

    public ObservableCollection<WpdDeviceSource> Devices { get; } = new();

    /// <summary>网格的数据：按天分组，从新到旧。</summary>
    public ObservableCollection<ImportDayGroup> Days { get; } = new();

    [ObservableProperty] public partial WpdDeviceSource? SelectedDevice { get; set; }
    [ObservableProperty] public partial ImportPageState State { get; set; } = ImportPageState.NoDevice;
    [ObservableProperty] public partial string Title { get; set; } = L("从手机导入");
    [ObservableProperty] public partial string MessageTitle { get; set; } = "";
    [ObservableProperty] public partial string MessageText { get; set; } = "";
    [ObservableProperty] public partial bool IsListing { get; set; }
    [ObservableProperty] public partial string ListingText { get; set; } = "";
    [ObservableProperty] public partial bool ShowOnlyNew { get; set; } = true;
    [ObservableProperty] public partial string SummaryText { get; set; } = "";
    [ObservableProperty] public partial string TargetText { get; set; } = "";
    [ObservableProperty] public partial string ImportButtonText { get; set; } = L("导入");
    [ObservableProperty] public partial bool CanImport { get; set; }
    [ObservableProperty] public partial bool IsImporting { get; set; }
    [ObservableProperty] public partial double ImportPercent { get; set; }
    [ObservableProperty] public partial string ImportProgressText { get; set; } = "";
    [ObservableProperty] public partial string ImportRoot { get; set; }

    /// <summary>「导入后从手机删除」：每次默认不勾（式样书决定 3），导入完再二次确认。</summary>
    [ObservableProperty] public partial bool DeleteAfterImport { get; set; }

    /// <summary>设备允许删除（列完才知道）：不允许时不显示那个勾选框。</summary>
    [ObservableProperty] public partial bool CanDeleteFromDevice { get; set; }

    /// <summary>设置页可能改过目标文件夹：切到导入页时重新读。</summary>
    public void ReloadSettings()
    {
        if (ImportRoot == AppSettings.ImportRoot) return;
        ImportRoot = AppSettings.ImportRoot;
        UpdateSummary();
    }

    public bool IsIdle => !IsImporting;
    partial void OnIsImportingChanged(bool value) { OnPropertyChanged(nameof(IsIdle)); UpdateSummary(); }

    // ---------------- 侧边栏的设备卡片 ----------------
    // 「Apple iPhone 已连接 / 236 张新照片 · 12 个视频 / [查看并导入]」；读取、导入时显示进度。

    [ObservableProperty] public partial bool CardVisible { get; set; }
    [ObservableProperty] public partial string CardTitle { get; set; } = "";
    [ObservableProperty] public partial string CardText { get; set; } = "";
    [ObservableProperty] public partial bool CardBusy { get; set; }
    [ObservableProperty] public partial bool CardIndeterminate { get; set; }
    [ObservableProperty] public partial double CardPercent { get; set; }

    private int _newPhotos, _newVideos;

    partial void OnStateChanged(ImportPageState value) => UpdateCard();
    partial void OnListingTextChanged(string value) => UpdateCard();
    partial void OnIsListingChanged(bool value) => UpdateCard();
    partial void OnImportProgressTextChanged(string value) => UpdateCard();
    partial void OnImportPercentChanged(double value) => UpdateCard();

    private void UpdateCard()
    {
        CardVisible = Devices.Count > 0;
        if (!CardVisible) return;
        var name = SelectedDevice?.DisplayName ?? Devices[0].DisplayName;
        CardTitle = Devices.Count > 1 ? L($"已连接 {Devices.Count} 台设备") : L($"{name} 已连接");
        CardBusy = IsImporting || IsListing || State == ImportPageState.Loading;
        CardIndeterminate = !IsImporting;
        CardPercent = ImportPercent;
        CardText = IsImporting ? ImportProgressText.Split(" · ")[0]
            : State switch
            {
                ImportPageState.NeedsPermission => L("请解锁手机，并在手机上点击「允许」"),
                ImportPageState.Error => L("读取失败，请点击「查看」了解原因"),
                ImportPageState.Loading => L("正在读取…"),
                _ when IsListing => ListingText,
                _ when _newPhotos + _newVideos == 0 => L("无新照片"),
                _ => string.Join(" · ", new[]
                {
                    _newPhotos > 0 ? L($"{_newPhotos:N0} 张新照片") : null,
                    _newVideos > 0 ? L($"{_newVideos:N0} 个新视频") : null,
                }.Where(x => x is not null)),
            };
    }

    /// <summary>导入结束（或出错）时给页面的提示：(文字, 是否算成功)。</summary>
    public event EventHandler<(string Message, bool Success)>? ResultReady;

    // ---------------- 设备 ----------------

    /// <summary>
    /// 每台设备（DeviceId）最近的读取失败时间。2 分钟内失败 2 次就不再自动重读，等用户点「刷新」或打开导入页。
    /// 只失败一次不算：iPhone 插上、点「允许」之后会断开重连一次，插上后马上开始的那次读取常常正好撞上（import.log 实测）。
    /// </summary>
    private readonly Dictionary<string, List<DateTime>> _failures = new();

    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(2);
    private const int MaxAutoFailures = 2;

    private bool AutoReadBlocked(string deviceId)
    {
        if (!_failures.TryGetValue(deviceId, out var times)) return false;
        times.RemoveAll(t => DateTime.UtcNow - t > FailureWindow);
        return times.Count >= MaxAutoFailures;
    }

    private void RecordFailure(string deviceId)
    {
        if (!_failures.TryGetValue(deviceId, out var times)) _failures[deviceId] = times = new();
        times.Add(DateTime.UtcNow);
    }

    /// <summary>设备被拔掉（DeviceMonitor 立即报告）：马上停止访问它，免得 Windows 一遍遍弹「设备没有响应」。</summary>
    public void OnDeviceRemoved(string interfaceId)
    {
        if (_device is not { } d || d.InterfaceId != interfaceId) return;
        d.MarkGone(L("设备已移除"));
        _listCts?.Cancel();
        IsListing = false;
    }

    /// <param name="automatic">
    /// true = 设备插拔触发的；读取失败过的设备不自动重读（iPhone 锁屏后会反复断开又出现，每读一次 Windows 就弹一个对话框）。
    /// false = 用户点了「刷新」或打开导入页：重新试。
    /// </param>
    public async Task RefreshDevicesAsync(bool automatic = false)
    {
        if (IsImporting) return;
        if (!automatic) _failures.Clear();
        IReadOnlyList<WpdDeviceSource> found;
        try
        {
            found = await WpdDeviceSource.FindAllAsync();
        }
        catch (Exception ex)
        {
            ShowError(L("未找到设备"), ex.Message);
            return;
        }
        var keep = SelectedDevice is { } cur ? found.FirstOrDefault(d => d.InterfaceId == cur.InterfaceId) : null;
        if (SelectedDevice is { } gone && keep is null) _disconnectedName = gone.DisplayName;   // 刚被拔掉
        Devices.Clear();
        foreach (var d in found) Devices.Add(d);
        if (Devices.Count == 0)
        {
            SelectedDevice = null;
            UpdateCard();
            return;
        }
        if (keep is not null && _device is { IsGone: false } current && keep.InterfaceId == current.InterfaceId
            && State is ImportPageState.Ready or ImportPageState.Loading or ImportPageState.NeedsPermission)
        {
            // 同一台设备还在、已经列过或正在列：不用重新开始。继续用原来的对象（它记着列出来的文件，复制和缩略图要用）
            UpdateCard();
            return;
        }
        var next = keep ?? Devices[0];
        if (automatic && AutoReadBlocked(next.DeviceId))
        {
            // 不碰它：保持「读取失败」，卡片上点「查看并导入」时（手动）再试
            ImportLog.Write(L($"跳过自动重新读取（2 分钟内失败 {MaxAutoFailures} 次）：{next.DisplayName}"));
            _listCts?.Cancel();
            _device = null;
            ShowError(L($"「{next.DisplayName}」无响应"), L("请解锁手机并确认已在手机上点击「允许」，然后点击「刷新」重试。\n如果仍然无效，请拔下数据线后重新连接。"));
            UpdateCard();
            return;
        }
        SelectedDevice = null;
        SelectedDevice = next;
        UpdateCard();
    }

    partial void OnSelectedDeviceChanged(WpdDeviceSource? value)
    {
        if (value is not null && _device is { IsGone: false } && value.InterfaceId == _device.InterfaceId
            && State is ImportPageState.Ready or ImportPageState.Loading or ImportPageState.NeedsPermission) return;
        _ = LoadDeviceAsync(value);
    }

    private async Task LoadDeviceAsync(WpdDeviceSource? device)
    {
        _listCts?.Cancel();
        var cts = new CancellationTokenSource();
        _listCts = cts;
        if (_device is { } old && old != device) _ = Task.Run(old.Dispose);   // 关闭旧连接（后台：卡住的调用不拖住界面）
        _device = device;
        IsListing = false;
        DeleteAfterImport = false;
        CanDeleteFromDevice = false;
        _all.Clear();
        Days.Clear();
        UpdateSummary();

        if (device is null)
        {
            Title = L("从手机导入");
            State = ImportPageState.NoDevice;
            MessageTitle = _disconnectedName is { } name ? L($"「{name}」已断开连接") : L("未连接手机");
            MessageText = NoDeviceHelp;
            return;
        }
        _disconnectedName = null;
        ImportLog.Write(L($"开始读取：{device.DisplayName} {device.InterfaceId}"));

        Title = L($"从「{device.DisplayName}」导入");
        State = ImportPageState.Loading;
        MessageTitle = L($"正在读取「{device.DisplayName}」…");
        MessageText = "";
        try
        {
            // iPhone 锁屏或者没点「允许」时存储是空的：只要还连着（拔掉时会换设备、取消这里），每 3 秒再看一次。
            // 设备调用都在 WpdDeviceSource 里放到后台线程、带看门狗（不响应 15 秒就放弃）
            while (!await device.HasAccessibleStorageAsync(cts.Token))
            {
                State = ImportPageState.NeedsPermission;
                MessageTitle = L("请在手机上允许访问照片");
                MessageText = PermissionHelp;
                await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
            }

            State = ImportPageState.Loading;
            MessageTitle = L($"正在读取「{device.DisplayName}」…");
            _dedupe = await _main.CreateImportDedupeAsync(device.DeviceId);
            IsListing = true;
            ListingText = L("正在读取…");
            var progress = new Progress<int>(n => ListingText = L($"正在读取… 已找到 {n:N0} 个文件"));
            await device.ListItemsAsync(progress, items =>
            {
                var groups = ImportCatalog.Build(items);
                _dispatcher.TryEnqueue(() => { if (_listCts == cts) AddGroups(groups); });
            }, cts.Token);
            if (_listCts != cts) return;
            IsListing = false;
            CanDeleteFromDevice = device.SupportsDelete;
            // 各文件夹的项数（最多 12 个）：看 Android 有没有把应用的图片也列进来
            var byFolder = _all.GroupBy(i => i.Group.Main.Folder).OrderByDescending(g => g.Count()).Take(12)
                               .Select(g => $"{g.Key} {g.Count()}");
            ImportLog.Write(L($"读取完成：{device.DisplayName}，{_all.Count} 项，可删除={device.SupportsDelete}；{string.Join(L("，"), byFolder)}"));
            if (_all.Count == 0)
            {
                State = ImportPageState.Error;
                MessageTitle = L("手机上未找到照片或视频");
                MessageText = PermissionHelp;
            }
            else
            {
                State = ImportPageState.Ready;
                if (_all.All(i => i.Group.Main.Name.EndsWith(".JPG", StringComparison.OrdinalIgnoreCase) || i.Group.IsVideo)
                    && device.IsApple)
                    ResultReady?.Invoke(this, (JpegHint, true));
            }
        }
        catch (OperationCanceledException)
        {
            if (_listCts == cts) IsListing = false;
        }
        catch (Exception ex)
        {
            ImportLog.Write(L($"读取失败：{device.DisplayName}：{ImportLog.Describe(ex)}"));
            RecordFailure(device.DeviceId);
            device.MarkGone(L("读取失败"));
            if (_listCts != cts) return;
            IsListing = false;
            // 读到一半失败，多半是手机被拔掉了：那不是错误，直接按「已断开」处理（卡片消失），不闪一下「读取失败」
            // 刚拔掉的一瞬间系统可能还列着它：等一下再判断
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            if (_listCts != cts) return;
            if (!await IsConnectedAsync(device))
            {
                await RefreshDevicesAsync(automatic: true);
                return;
            }
            if (ex is DeviceGoneException { Unresponsive: true } || device.IsUnresponsive)
                ShowError(L("手机无响应"), device.IsApple ? LockedHelpApple : LockedHelpOther);
            else
                ShowError(L("读取手机失败"), L($"{ex.Message}\n\n请解锁手机后点击「刷新」重试；如果仍然无效，请拔下数据线后重新连接。"));
        }
    }

    private static readonly string LockedHelpApple =
        L("iPhone 锁屏后将停止传输照片。请解锁手机后点击「刷新」继续。\n") +
        L("读取和导入需要几分钟，建议先在 iPhone 的 设置 › 显示与亮度 › 自动锁定 中延长时间。");

    private static readonly string LockedHelpOther =
        L("手机已停止传输。请解锁手机，在通知栏中确认 USB 用途为「文件传输」，然后点击「刷新」继续。\n") +
        L("如果仍然无效，请拔下数据线后重新连接。");

    /// <summary>刚被拔掉的设备名（导入页显示「『Apple iPhone』已断开」）。</summary>
    private string? _disconnectedName;

    private static async Task<bool> IsConnectedAsync(WpdDeviceSource device)
    {
        try
        {
            var now = await WpdDeviceSource.FindAllAsync();
            return now.Any(d => d.InterfaceId == device.InterfaceId);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void ShowError(string title, string text)
    {
        State = ImportPageState.Error;
        MessageTitle = title;
        MessageText = text;
    }

    private static readonly string NoDeviceHelp =
        L("请用 USB 数据线将手机连接到电脑：\n") +
        L("· iPhone：解锁手机，在弹出的提示中点击「允许」或「信任」。需要 Microsoft Store 中「Apple Devices」（或 iTunes）提供的驱动程序。\n") +
        L("· Android：连接后在通知栏中将 USB 用途改为「文件传输」。\n") +
        L("连接完成后，请点击「刷新」。");

    private static readonly string PermissionHelp =
        L("· iPhone：解锁手机，在「允许此设备访问照片和视频？」中点击「允许」；如果未出现提示，请拔下数据线，解锁后重新连接。\n") +
        L("· Android：在通知栏中将 USB 用途从「仅充电」改为「文件传输」。");

    private static readonly string JpegHint =
        L("iPhone 正在将照片转换为 JPG 后传输。如需导入原始 HEIC（体积更小，保留实况和景深）：请在 iPhone 上打开 设置 › 照片 › 传输到 Mac 或 PC，选择「保留原片」。");

    // ---------------- 列表 ----------------

    private void AddGroups(IReadOnlyList<ImportGroup> groups)
    {
        foreach (var g in groups)
        {
            var status = _dedupe?.Classify(g) ?? ImportStatus.New;
            var item = new ImportItem(this, g, status);
            _all.Add(item);
            if (!ShowOnlyNew || item.IsNew) Insert(item);
        }
        if (State is ImportPageState.Loading && Days.Count > 0) State = ImportPageState.Ready;
        UpdateSummary();
    }

    /// <summary>按日期（新的在前）插进对应的那一天。</summary>
    private void Insert(ImportItem item)
    {
        var day = item.Group.Date.Date;
        int gi = 0;
        while (gi < Days.Count && Days[gi].Day > day) gi++;
        if (gi == Days.Count || Days[gi].Day != day) Days.Insert(gi, new ImportDayGroup(day));
        var group = Days[gi];
        int ii = 0;
        while (ii < group.Count && group[ii].Group.Date > item.Group.Date) ii++;
        group.Insert(ii, item);
        group.UpdateTitle();
    }

    partial void OnShowOnlyNewChanged(bool value)
    {
        Days.Clear();
        foreach (var item in _all)
            if (!value || item.IsNew) Insert(item);
    }

    public void SelectAllNew() => SetSelection(i => i.IsNew);

    public void SelectNone() => SetSelection(_ => false);

    public void SelectDay(ImportDayGroup day)
    {
        // 按新项目算全选 / 全不选；「图库已有」的只在全不选时跟着取消（勾它要一张一张点）
        bool all = day.Where(i => i.IsNew).All(i => i.IsSelected);
        _bulk = true;
        foreach (var i in day)
            if (i.IsNew) i.IsSelected = !all;
            else if (all) i.IsSelected = false;
        _bulk = false;
        UpdateSummary();
    }

    private void SetSelection(Func<ImportItem, bool> selected)
    {
        _bulk = true;
        foreach (var i in _all) i.IsSelected = i.IsSelectable && selected(i);
        _bulk = false;
        UpdateSummary();
    }

    internal void OnItemSelectionChanged()
    {
        if (!_bulk) UpdateSummary();
    }

    private void UpdateSummary()
    {
        int n = 0, newCount = 0;
        long bytes = 0;
        _newPhotos = _newVideos = 0;
        foreach (var i in _all)
        {
            if (i.IsNew)
            {
                newCount++;
                if (i.Group.IsVideo) _newVideos++; else _newPhotos++;
            }
            if (!i.IsSelected) continue;
            n++;
            bytes += i.Group.TotalSize;
        }
        int done = _all.Count - newCount;
        TargetText = L($"导入到 {ImportRoot}（按年\\月）");
        SummaryText = _all.Count == 0 ? ""
            : L($"已选择 {n:N0} 项 · {FormatBytes(bytes)} · 新项目 {newCount:N0} 项") + (done > 0 ? L($"，此前已导入 {done:N0} 项") : "");
        ImportButtonText = n > 0 ? L($"导入 {n:N0} 项") : L("导入");
        CanImport = n > 0 && !IsImporting && _device is not null;
        UpdateCard();
    }

    public static string FormatBytes(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):F1} GB" : $"{b / (double)(1 << 20):F0} MB";

    // ---------------- 缩略图 ----------------

    private readonly SemaphoreSlim _thumbGate = new(3);
    private readonly LinkedList<ImportItem> _thumbLru = new();
    private const int MaxThumbnails = 600;

    /// <summary>格子出现在屏幕上时调用：读缩略图（最多 3 个同时读，内存里最多留 600 张）。</summary>
    public async void EnsureThumbnail(ImportItem item)
    {
        if (item.Thumbnail is not null || item.ThumbnailLoading || _device is not { IsGone: false } device) return;
        item.ThumbnailLoading = true;
        try
        {
            await _thumbGate.WaitAsync();
            try
            {
                if (!item.IsRealized || _device != device || device.IsGone) return;   // 已经滚过去了 / 设备断开了
                var bytes = await device.GetThumbnailAsync(item.Group.Main, CancellationToken.None);
                if (bytes is null) return;
                using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
                stream.Seek(0);
                var bmp = new BitmapImage { DecodePixelWidth = 200 };
                await bmp.SetSourceAsync(stream);
                item.Thumbnail = bmp;
                _thumbLru.AddFirst(item);
                while (_thumbLru.Count > MaxThumbnails && _thumbLru.Last is { } last)
                {
                    _thumbLru.RemoveLast();
                    if (!last.Value.IsRealized) last.Value.Thumbnail = null;
                    else _thumbLru.AddFirst(last.Value);
                    if (_thumbLru.Count > MaxThumbnails * 2) break;
                }
            }
            finally { _thumbGate.Release(); }
        }
        catch (Exception) { }
        finally { item.ThumbnailLoading = false; }
    }

    // ---------------- 导入 ----------------

    public void SetImportRoot(string path)
    {
        ImportRoot = path;
        AppSettings.ImportRoot = path;
        AppSettings.ImportRootConfirmed = true;
        UpdateSummary();
    }

    /// <param name="confirmDelete">勾了「导入后删除」时，导入完问用户（参数是要显示的说明）；返回 true 才删。</param>
    public async Task ImportAsync(Func<string, Task<bool>>? confirmDelete = null)
    {
        if (_device is not { } device || IsImporting) return;
        var picked = _all.Where(i => i.IsSelected).OrderByDescending(i => i.Group.Date).ToList();
        if (picked.Count == 0) return;

        var root = ImportRoot;
        var cts = new CancellationTokenSource();
        _importCts = cts;
        IsImporting = true;
        ImportPercent = 0;
        ImportProgressText = L($"准备导入 {picked.Count:N0} 项…");
        var started = DateTime.UtcNow;
        var progress = new Progress<ImportProgress>(p =>
        {
            ImportPercent = p.BytesTotal > 0 ? 100.0 * p.BytesDone / p.BytesTotal : 0;
            var text = L($"正在导入 {Math.Min(p.GroupsDone + 1, p.GroupsTotal):N0} / {p.GroupsTotal:N0} · {FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}");
            var elapsed = DateTime.UtcNow - started;
            if (p.BytesDone > 0 && elapsed > TimeSpan.FromSeconds(5))
            {
                var left = TimeSpan.FromSeconds(elapsed.TotalSeconds * (p.BytesTotal - p.BytesDone) / p.BytesDone);
                text += left.TotalMinutes >= 1 ? L($" · 剩余约 {Math.Ceiling(left.TotalMinutes)} 分钟") : L(" · 剩余不足 1 分钟");
            }
            ImportProgressText = text;
        });

        ImportResult result;
        try
        {
            var runner = new ImportRunner(device, root, _main.AddImportRecords);
            result = await Task.Run(() => runner.RunAsync(picked.Select(i => i.Group).ToList(), progress, cts.Token));
        }
        catch (Exception ex)
        {
            IsImporting = false;
            ResultReady?.Invoke(this, (L($"导入失败：{ex.Message}"), false));
            return;
        }

        // 导入了的：变成「已导入」
        var done = result.Imported.Select(i => i.Group).ToHashSet();
        _bulk = true;
        foreach (var item in picked.Where(i => done.Contains(i.Group))) item.MarkImported();
        _bulk = false;
        if (ShowOnlyNew) OnShowOnlyNewChanged(true);
        IsImporting = false;

        // 导入后从手机删除：只删这次完整复制进来的（大小核对过、已经移到最终位置、写了导入记录）。
        // 目标位置原来就有的（AlreadyExisted）不删：那只是同名同大小，没有逐字节比较过
        string deleteText = "";
        var copied = result.Imported.Where(i => !i.AlreadyExisted).Select(i => i.Group).ToList();
        if (DeleteAfterImport && CanDeleteFromDevice && copied.Count > 0 && !device.IsGone && confirmDelete is not null)
        {
            // 真机实测（2026-11-28）：从电脑删 iPhone 上的照片是直接删掉，不进「最近删除」
            var prompt = L($"这 {copied.Count:N0} 项已完整复制到\n{root}\n\n") +
                L("删除后不会进入手机的「最近删除」，无法在手机上恢复（电脑上的副本不受影响）。");
            if (await confirmDelete(prompt))
                deleteText = await DeleteFromDeviceAsync(device, copied);
            else
                deleteText = L("未从手机删除。");
        }

        // 根文件夹加入图库（已在图库里就只扫描）
        string scan = "";
        if (result.Imported.Count > 0)
        {
            try { scan = await _main.AddToLibraryAsync(root); }
            catch (Exception ex) { scan = L($"加入图库失败：{ex.Message}"); }
        }
        ResultReady?.Invoke(this, (Describe(result, scan) + deleteText, result.Outcome == ImportOutcome.Completed && result.Failed.Count == 0));
        // 导入期间插拔的设备（导入时不刷新）：现在补上
        await RefreshDevicesAsync(automatic: true);
    }

    public void CancelImport() => _importCts?.Cancel();

    private async Task<string> DeleteFromDeviceAsync(WpdDeviceSource device, IReadOnlyList<ImportGroup> groups)
    {
        var files = groups.SelectMany(g => g.LiveVideo is { } v ? new[] { g.Main, v } : new[] { g.Main }).ToList();
        IsImporting = true;
        ImportPercent = 0;
        ImportProgressText = L($"正在从手机删除 {groups.Count:N0} 项…");
        try
        {
            var (deleted, error) = await device.DeleteAsync(files, CancellationToken.None);
            // 删掉的从列表里拿掉（实况的两个文件要都删掉才算）
            var gone = groups.Where(g => !device.HasObject(g.Main) && (g.LiveVideo is null || !device.HasObject(g.LiveVideo))).ToHashSet();
            _all.RemoveAll(i => gone.Contains(i.Group));
            OnShowOnlyNewChanged(ShowOnlyNew);
            return error is null
                ? L($"已从手机删除 {gone.Count:N0} 项。")
                : L($"已从手机删除 {gone.Count:N0} 项，{groups.Count - gone.Count:N0} 项未能删除（{error}）。");
        }
        catch (Exception ex)
        {
            return L($"从手机删除失败：{ex.Message}");
        }
        finally
        {
            IsImporting = false;
        }
    }

    private static string Describe(ImportResult r, string scan)
    {
        if (r.Outcome == ImportOutcome.NotEnoughSpace)
            return L($"目标磁盘空间不足：需要 {FormatBytes(r.NeededBytes)}，剩余 {FormatBytes(r.FreeBytes)}（另需预留 1 GB）。");
        var head = r.Outcome switch
        {
            ImportOutcome.Cancelled => L("已取消。"),
            ImportOutcome.DeviceLost => L("手机可能已断开连接或锁屏，导入已停止。"),
            _ => L("导入完成。"),
        };
        var parts = new List<string> { L($"已导入 {r.CopiedCount:N0} 项") };
        if (r.ExistingCount > 0) parts.Add(L($"{r.ExistingCount:N0} 项已存在于目标文件夹"));
        if (r.Failed.Count > 0) parts.Add(L($"{r.Failed.Count:N0} 项失败（{r.Failed[0].Group.Main.Name}：{r.Failed[0].Reason}）"));
        return L($"{head}{string.Join(L("，"), parts)}。{scan}");
    }
}

/// <summary>导入页的一天。</summary>
public sealed partial class ImportDayGroup(DateTime day) : ObservableCollection<ImportItem>
{

    public DateTime Day { get; } = day;

    public string Title { get; private set; } = "";

    public void UpdateTitle()
    {
        var t = L($"{LocDate.Format(Day, DateStyle.DateWeekday)}  ·  {Count} 项");
        if (t == Title) return;
        Title = t;
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Title)));
    }
}

/// <summary>导入页的一格。</summary>
public sealed partial class ImportItem : ObservableObject
{
    private readonly ImportViewModel _owner;

    public ImportItem(ImportViewModel owner, ImportGroup group, ImportStatus status)
    {
        _owner = owner;
        Group = group;
        Status = status;
        IsSelected = IsNew;
    }

    public ImportGroup Group { get; }

    [ObservableProperty] public partial ImportStatus Status { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial ImageSource? Thumbnail { get; set; }

    public bool IsNew => Status == ImportStatus.New;

    /// <summary>
    /// 能勾选：新的，和「图库已有」的（只比了文件名和大小，换手机后 IMG_0001 这种名字会重复，
    /// 让用户自己决定；默认不勾，导入时再逐字节比较，真是同一个文件就不复制）。
    /// </summary>
    public bool IsSelectable => Status is ImportStatus.New or ImportStatus.InLibrary;
    public double ItemOpacity => IsNew || IsSelected ? 1.0 : 0.4;
    public bool ShowBadge => !IsNew;
    public string BadgeText => Status switch
    {
        ImportStatus.InLibrary => L("图库已有"),
        ImportStatus.New => "",
        _ => L("已导入"),
    };
    public bool IsLive => Group.IsLive;
    public bool IsVideo => Group.IsVideo;
    public string ToolTip => Group.IsLive ? $"{Group.Main.Name} + {Group.LiveVideo!.Name}" : Group.Main.Name;

    /// <summary>格子正显示在屏幕上（页面在 ContainerContentChanging 里设置）。</summary>
    public bool IsRealized { get; set; }
    internal bool ThumbnailLoading { get; set; }

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ItemOpacity));
        _owner.OnItemSelectionChanged();
    }

    partial void OnStatusChanged(ImportStatus value)
    {
        OnPropertyChanged(nameof(IsNew));
        OnPropertyChanged(nameof(IsSelectable));
        OnPropertyChanged(nameof(ItemOpacity));
        OnPropertyChanged(nameof(ShowBadge));
        OnPropertyChanged(nameof(BadgeText));
    }

    internal void MarkImported()
    {
        IsSelected = false;
        Status = ImportStatus.ImportedFromThisDevice;
    }

    public void Toggle()
    {
        if (IsSelectable) IsSelected = !IsSelected;
    }
}
