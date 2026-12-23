using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Vault;
using SmartPhoto.Imaging;
using SmartPhoto.Platform;
using SmartPhoto.ViewModels;
using Windows.Media.Core;
using Windows.Storage.Streams;
using Windows.System;

namespace SmartPhoto.Views;

/// <summary>
/// 网格里的一项：一张照片（或视频），RAW+JPEG 的 RAW 合在里面（<see cref="VaultGroups"/>）。
/// 缩略图解密后只在内存里；上锁时整个列表清掉。
/// </summary>
public sealed partial class VaultGridItem(VaultEntry entry) : ObservableObject
{
    public VaultEntry Entry { get; set; } = entry;

    /// <summary>显示的那一项（照片 / 视频本身）。</summary>
    public VaultItem Item => Entry.Main;

    [ObservableProperty]
    public partial ImageSource? Thumbnail { get; set; }

    internal bool Loading;

    public string PlaceholderGlyph => Item.IsVideo ? "" : "";

    public Visibility BadgeVisible => BadgeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string BadgeText => Item.IsVideo
        ? (Item.DurationMs is int ms ? TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss") : L("视频"))
        : string.Join(" · ", new[] { Item.LiveVideoId is not null ? L("实况") : null, Entry.HasRaw ? "RAW" : null }.OfType<string>());

    public Visibility FavoriteVisible => Item.IsFavorite ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// 私密相册页（docs/design/private-album.md 1 第 1–6、9 条）：还没设置 / 上锁 / 打开三种状态。
/// 打开时是加密缩略图的网格；点开是大图（照片、视频、实况），只在内存里解密。
/// 上锁（VaultSession.StateChanged）时清掉所有解密出来的图。
/// </summary>
public sealed partial class VaultPage : UserControl
{
    private const int ThumbPixels = 336;   // 168 × 2（高 DPI）

    private VaultSession _session = null!;
    private MainViewModel _vm = null!;
    private Microsoft.UI.WindowId _windowId;
    private readonly ObservableCollection<VaultGridItem> _items = [];
    private readonly SemaphoreSlim _thumbGate = new(3, 3);
    private CancellationTokenSource _thumbCts = new();
    private CancellationTokenSource? _moveCts;
    private bool _helloSupported;
    private string? _shownRecoveryNote;

    public VaultPage()
    {
        InitializeComponent();
        ItemsGrid.ItemsSource = _items;
        ViewerMedia.SetMediaPlayer(new Windows.Media.Playback.MediaPlayer { AutoPlay = true });
        ViewerMedia.MediaPlayer.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(OnMediaEnded);
    }

    public void Initialize(VaultSession session, MainViewModel vm, Microsoft.UI.WindowId windowId)
    {
        _session = session;
        _vm = vm;
        _windowId = windowId;
        session.StateChanged += (_, _) => Refresh();
        session.ItemsChanged += (_, _) => { if (session.IsUnlocked) ReloadItems(); };
        _ = InitHelloAsync();
    }

    private async Task InitHelloAsync() => _helloSupported = await HelloKey.IsSupportedAsync();

    /// <summary>切到这一页时。</summary>
    public void OnShown()
    {
        Refresh();
        if (LockedPanel.Visibility == Visibility.Visible) PasswordInput.Focus(FocusState.Programmatic);
    }

    /// <summary>离开这一页时：关掉大图（视频不要在后台接着放）、退出多选。</summary>
    public void OnHidden()
    {
        CloseViewer();
        EndSelection();
    }

    /// <summary>大图开着（主窗口的快捷键让给它）。</summary>
    public bool IsViewerOpen => ViewerOverlay.Visibility == Visibility.Visible;

    // ---------------- 状态 ----------------

    private void Refresh()
    {
        bool unlocked = _session.IsUnlocked;
        bool exists = !unlocked && _session.Exists;
        OpenPanel.Visibility = unlocked ? Visibility.Visible : Visibility.Collapsed;
        LockedPanel.Visibility = exists ? Visibility.Visible : Visibility.Collapsed;
        IntroPanel.Visibility = !unlocked && !exists ? Visibility.Visible : Visibility.Collapsed;

        if (unlocked)
        {
            ReloadItems();
            if (_session.Vault!.IndexRecovery is { } note && note != _shownRecoveryNote)
            {
                _shownRecoveryNote = note;
                ShowPageResult(note, InfoBarSeverity.Warning);
            }
            return;
        }

        ClearDecrypted();
        PasswordInput.Password = "";
        SetUnlockError(null);
        if (exists)
        {
            HelloButton.Visibility = PhotoVault.HasHello(_session.Root) ? Visibility.Visible : Visibility.Collapsed;
            LockedFolderText.Text = _session.Root;
        }
        else
        {
            IntroMissingText.Visibility = AppSettings.VaultConfigured ? Visibility.Visible : Visibility.Collapsed;
            IntroMissingText.Text = L($"未找到保险库文件夹「{_session.Root}」。该文件夹可能位于已断开的硬盘上，请连接后重新打开此页面；") +
                                    L("也可以重新设置：选择该保险库所在的文件夹，或新建保险库。");
        }
    }

    /// <summary>上锁：取消正在解密的缩略图，清掉网格和大图。</summary>
    private void ClearDecrypted()
    {
        _thumbCts.Cancel();
        _thumbCts = new CancellationTokenSource();
        CloseViewer();
        EndSelection();
        _items.Clear();
        PageResultBar.IsOpen = false;
    }

    private void ReloadItems()
    {
        if (_session.Vault is not { IsLocked: false } vault) return;
        var keep = _items.ToDictionary(i => i.Item.Id);
        // RAW+JPEG 的 RAW 合进 JPEG 那一项，和图库里一样只显示一次
        var entries = VaultGroups.Group(vault.Items);
        _items.Clear();
        foreach (var entry in entries)
        {
            if (keep.TryGetValue(entry.Main.Id, out var old)) { old.Entry = entry; _items.Add(old); }
            else _items.Add(new VaultGridItem(entry));
        }
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int videos = entries.Count(e => e.Main.IsVideo);
        var parts = new List<string>();
        if (entries.Count - videos > 0) parts.Add(L($"{entries.Count - videos:N0} 张照片"));
        if (videos > 0) parts.Add(L($"{videos:N0} 个视频"));
        OpenSubtitle.Text = (parts.Count > 0 ? string.Join(L("、"), parts) + " · " : "") + L("最小化或闲置 5 分钟后将自动上锁");
        UpdateSelection();
        if (IsViewerOpen)
        {
            if (_items.Count == 0) CloseViewer();
            else ShowViewerItem(Math.Min(_viewerIndex, _items.Count - 1));
        }
    }

    // ---------------- 设置 / 解锁 ----------------

    private async void SetUp_Click(object sender, RoutedEventArgs e)
    {
        var vault = await VaultDialogs.SetUpAsync(XamlRoot, _windowId);
        if (vault is not null) _session.SetUnlocked(vault);
        else Refresh();   // 可能选了已有的保险库
    }

    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e) =>
        UnlockButton.IsEnabled = PasswordInput.Password.Length > 0 && !UnlockRing.IsActive;

    private void PasswordInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || !UnlockButton.IsEnabled) return;
        e.Handled = true;
        Unlock_Click(sender, e);
    }

    private async void Unlock_Click(object sender, RoutedEventArgs e)
    {
        var password = PasswordInput.Password;
        if (password.Length == 0) return;
        UnlockRing.IsActive = true;
        UnlockButton.IsEnabled = PasswordInput.IsEnabled = false;
        SetUnlockError(null);
        try
        {
            var vault = await PhotoVault.UnlockAsync(_session.Root, password);
            if (vault is null) SetUnlockError(L("密码不正确。"));
            else _session.SetUnlocked(vault);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultCryptoException)
        {
            SetUnlockError(L($"无法打开保险库：{ex.Message}"));
        }
        finally
        {
            UnlockRing.IsActive = false;
            PasswordInput.IsEnabled = true;
            PasswordInput.Password = "";
            if (LockedPanel.Visibility == Visibility.Visible) PasswordInput.Focus(FocusState.Programmatic);
        }
    }

    private async void Hello_Click(object sender, RoutedEventArgs e)
    {
        SetUnlockError(null);
        HelloButton.IsEnabled = false;
        try
        {
            var (vault, error) = await VaultDialogs.UnlockWithHelloAsync(_session.Root);
            if (vault is not null) _session.SetUnlocked(vault);
            else SetUnlockError(error);
        }
        finally { HelloButton.IsEnabled = true; }
    }

    private async void Recovery_Click(object sender, RoutedEventArgs e)
    {
        var vault = await VaultDialogs.UnlockWithRecoveryAsync(XamlRoot, _session.Root);
        if (vault is not null) _session.SetUnlocked(vault);
    }

    private void SetUnlockError(string? text)
    {
        UnlockError.Text = text ?? "";
        UnlockError.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Lock_Click(object sender, RoutedEventArgs e) => _session.Lock();

    // ---------------- 更多：改密码、恢复密钥、Hello ----------------

    private void MoreMenu_Opening(object sender, object e)
    {
        HelloToggle.Visibility = _helloSupported ? Visibility.Visible : Visibility.Collapsed;
        HelloToggle.IsChecked = _session.Vault?.HelloEnabled == true;
    }

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Vault is not { } vault) return;
        using var busy = _session.BeginBusy();
        if (await VaultDialogs.SetNewPasswordAsync(XamlRoot, vault, required: false))
            ShowPageResult(L("主密码已更改，旧密码不再可用。"));
    }

    private async void NewRecoveryKey_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Vault is not { } vault) return;
        using var busy = _session.BeginBusy();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L("是否生成新的恢复密钥？"),
            Content = L("旧的恢复密钥将立即失效（适用于怀疑密钥已泄露等情况）。新密钥仅显示一次，请另行妥善保存。"),
            PrimaryButtonText = L("生成"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string key;
        try { key = await vault.RegenerateRecoveryKeyAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowPageResult(L($"无法生成：{ex.Message}"), InfoBarSeverity.Error);
            return;
        }
        await VaultDialogs.ShowRecoveryKeyAsync(XamlRoot, _windowId, key, first: false);
    }

    private async void HelloToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Vault is not { } vault) return;
        using var busy = _session.BeginBusy();
        try
        {
            if (HelloToggle.IsChecked)
            {
                var error = await VaultDialogs.EnableHelloAsync(vault);
                if (error is not null) ShowPageResult(error, InfoBarSeverity.Warning);
                else if (vault.HelloEnabled) ShowPageResult(L("此后可使用 Windows Hello 解锁私密相册。"));
            }
            else
            {
                await VaultDialogs.DisableHelloAsync(vault);
                ShowPageResult(L("已关闭 Windows Hello 解锁。"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowPageResult(L($"无法保存：{ex.Message}"), InfoBarSeverity.Error);
        }
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        await Launcher.LaunchFolderPathAsync(_session.Root);

    // ---------------- 网格 ----------------

    private void ItemsGrid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not VaultGridItem item) return;
        if (item.Thumbnail is null && !item.Loading) _ = LoadThumbnailAsync(item);
    }

    private async Task LoadThumbnailAsync(VaultGridItem item)
    {
        if (_session.Vault is not { IsLocked: false } vault) return;
        var ct = _thumbCts.Token;
        item.Loading = true;
        try
        {
            await _thumbGate.WaitAsync(ct);
            try
            {
                var part = vault.Has(item.Item, VaultFileKind.Thumbnail) ? VaultFileKind.Thumbnail
                         : item.Item.IsVideo ? (VaultFileKind?)null : VaultFileKind.Photo;
                if (part is null) return;   // 没有缩略图的视频：显示图标
                var source = await DecodeAsync(vault, item.Item, part.Value, ThumbPixels, ThumbPixels, ct);
                if (ct.IsCancellationRequested) return;
                item.Thumbnail = source;
            }
            finally { _thumbGate.Release(); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or VaultCryptoException
                                       or InvalidOperationException or COMException or ArgumentException) { }
        finally { item.Loading = false; }
    }

    /// <summary>解密并解码到能装进 maxW × maxH（不放大）。解密出来的字节解码完就清零。</summary>
    private static async Task<ImageSource> DecodeAsync(PhotoVault vault, VaultItem item, VaultFileKind part,
        double maxW, double maxH, CancellationToken ct)
    {
        var bitmap = await Task.Run(async () =>
        {
            var bytes = await vault.ReadAllAsync(item, part, ct);
            try
            {
                var decoder = await WicDecoding.OpenAsync(bytes, ct);
                var (ow, oh) = WicDecoding.OrientedSize(decoder);
                double scale = Math.Min(1.0, Math.Min(maxW / ow, maxH / oh));
                double pixels = ow * scale * oh * scale;
                const double maxPixels = 40_000_000;
                if (pixels > maxPixels) scale *= Math.Sqrt(maxPixels / pixels) * 0.999;
                return await WicDecoding.DecodeScaledAsync(decoder, scale, ct);
            }
            finally { Array.Clear(bytes); }
        }, ct);
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bitmap);
        bitmap.Dispose();
        return source;
    }

    private void ItemsGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is VaultGridItem item) OpenViewer(_items.IndexOf(item));
    }

    // ---------------- 多选：移出 / 永久删除 ----------------

    private bool IsSelecting => ItemsGrid.SelectionMode == ListViewSelectionMode.Multiple;

    private void SelectToggle_Click(object sender, RoutedEventArgs e)
    {
        if (IsSelecting) EndSelection();
        else
        {
            ItemsGrid.SelectionMode = ListViewSelectionMode.Multiple;
            ItemsGrid.IsItemClickEnabled = false;
            SelectToggle.Content = L("完成");
            UpdateSelection();
        }
    }

    private void EndSelection()
    {
        ItemsGrid.SelectionMode = ListViewSelectionMode.None;
        ItemsGrid.IsItemClickEnabled = true;
        SelectToggle.Content = L("选择");
        UpdateSelection();
    }

    private void ItemsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelection();

    /// <summary>选中的项目，连同 RAW 搭档（移出 / 删除时一起）。</summary>
    private List<VaultItem> SelectedItems() => ItemsGrid.SelectedItems.OfType<VaultGridItem>().SelectMany(i => i.Entry.All).ToList();
    private void UpdateSelection()
    {
        bool selecting = IsSelecting;
        int n = selecting ? ItemsGrid.SelectedItems.Count : 0;
        bool busy = _moveCts is not null;
        SelText.Visibility = MoveOutButton.Visibility = DeleteButton.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        SelText.Text = n == 0 ? L("选择照片") : L($"已选择 {n:N0} 项");
        MoveOutButton.IsEnabled = DeleteButton.IsEnabled = n > 0 && !busy;
    }

    private async void MoveOut_Click(object sender, RoutedEventArgs e) => await MoveOutAsync(SelectedItems());

    private async void ViewerMoveOut_Click(object sender, RoutedEventArgs e)
    {
        if (_viewerIndex < 0 || _viewerIndex >= _items.Count) return;
        await MoveOutAsync([.. _items[_viewerIndex].Entry.All]);
    }

    /// <summary>移出：解密回原来的文件夹（或者导入文件夹），重新进图库（docs/design/private-album.md 3.2）。</summary>
    private async Task MoveOutAsync(List<VaultItem> items)
    {
        if (items.Count == 0 || _session.Vault is not { IsLocked: false } vault || _moveCts is not null) return;
        using var busy = _session.BeginBusy();
        _moveCts = new CancellationTokenSource();
        UpdateSelection();
        PageResultBar.IsOpen = false;
        PageProgressBar.Title = L($"正在移出 {Shown(items):N0} 项…");
        PageProgressBar.Message = "";
        PageProgress.Value = 0;
        PageProgressBar.IsOpen = true;
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            PageProgress.Value = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
            PageProgressBar.Message = string.Create(Loc.Culture, $"{p.Done:N0} / {p.Total:N0}");
        });
        try
        {
            var result = await _vm.MoveOutOfVaultAsync(vault, items, progress, _moveCts.Token);
            EndSelection();
            // 原来的文件夹不在了的，放进了导入文件夹
            var originalDirs = items.Select(i => Path.GetDirectoryName(i.OriginalPath ?? "")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool usedFallback = result.RestoredPaths.Any(p => !originalDirs.Contains(Path.GetDirectoryName(p)));
            // 张数按界面上的项数算（RAW+JPEG 算一项）
            var left = vault.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            int done = Shown(items.Where(i => !left.Contains(i.Id)));
            var message = done == 0 ? L("未移出任何项目。")
                : L($"已移出 {done:N0} 项并放回原文件夹，正在扫描到图库中。")
                  + (usedFallback ? L($"原文件夹已不存在的项目已放入「{AppSettings.ImportRoot}」。") : "");
            ShowPageResult(message + ProblemsText(result.Problems), result.Problems.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }
        finally
        {
            PageProgressBar.IsOpen = false;
            _moveCts.Dispose();
            _moveCts = null;
            _session.RaiseItemsChanged();
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0 || _session.Vault is not { IsLocked: false } vault) return;
        using var busy = _session.BeginBusy();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = MainWindow.CurrentTheme(XamlRoot),
            Title = L($"是否永久删除 {Shown(items):N0} 项？"),
            Content = L("加密文件将直接删除（RAW+JPEG 的两个文件一并删除），不会进入「最近删除」或回收站，无法恢复。"),
            PrimaryButtonText = L("永久删除"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var failed = new List<VaultItem>();
        foreach (var item in items)
        {
            try { await vault.RemoveAsync(item); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { failed.Add(item); }
        }
        EndSelection();
        _session.RaiseItemsChanged();
        int total = Shown(items), notDone = Shown(failed);
        ShowPageResult(notDone == 0 ? L($"已永久删除 {total:N0} 项。") : L($"已永久删除 {total - notDone:N0} 项；{notDone:N0} 项删除失败。"),
            notDone == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private void StopMove_Click(object sender, RoutedEventArgs e) => _moveCts?.Cancel();

    /// <summary>界面上算几项（RAW+JPEG 算一项）。</summary>
    private static int Shown(IEnumerable<VaultItem> items) => VaultGroups.Group(items.ToList()).Count;

    internal static string ProblemsText(IReadOnlyList<(string Name, string Reason)> problems)
    {
        if (problems.Count == 0) return "";
        var lines = problems.Take(5).Select(p => L($"{p.Name}：{p.Reason}"));
        return "\n" + string.Join("\n", lines) + (problems.Count > 5 ? L($"\n……另有 {problems.Count - 5:N0} 项") : "");
    }

    public void ShowPageResult(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        PageResultBar.Severity = severity;
        PageResultBar.Message = message;
        PageResultBar.IsOpen = true;
    }

    // ---------------- 大图 ----------------

    private int _viewerIndex = -1;
    private CancellationTokenSource? _viewerCts;
    private bool _playingLive;

    private void OpenViewer(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        ViewerOverlay.Visibility = Visibility.Visible;
        ShowViewerItem(index);
        ViewerOverlay.Focus(FocusState.Programmatic);
    }

    private void CloseViewer()
    {
        _viewerCts?.Cancel();
        _viewerCts = null;
        StopMedia();
        ViewerImage.Source = null;
        ViewerOverlay.Visibility = Visibility.Collapsed;
        _viewerIndex = -1;
    }

    private void StopMedia()
    {
        _playingLive = false;
        var old = ViewerMedia.Source as MediaSource;
        ViewerMedia.Source = null;
        old?.Dispose();
        // 解密流里有文件密钥和一块明文：马上关掉清零
        _mediaStream?.Dispose();
        _mediaStream = null;
        ViewerMedia.Visibility = Visibility.Collapsed;
    }

    private async void ShowViewerItem(int index)
    {
        _viewerCts?.Cancel();
        var cts = _viewerCts = new CancellationTokenSource();
        _viewerIndex = index;
        StopMedia();
        var gi = _items[index];
        var item = gi.Item;
        ViewerTitle.Text = item.OriginalName;
        var sub = item.TakenAt.ToString(L("yyyy年M月d日 HH:mm"));
        if (item.CameraModel is { Length: > 0 } cam) sub += " · " + cam;
        ViewerSubtitle.Text = sub;
        ViewerPrev.Visibility = index > 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewerNext.Visibility = index < _items.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
        ViewerLiveButton.Visibility = item.LiveVideoId is not null ? Visibility.Visible : Visibility.Collapsed;
        ViewerError.Visibility = Visibility.Collapsed;
        ViewerImage.Source = gi.Thumbnail;   // 先显示缩略图
        ViewerImage.Visibility = Visibility.Visible;
        ViewerRing.IsActive = true;
        if (_session.Vault is not { IsLocked: false } vault) return;
        try
        {
            if (item.IsVideo)
            {
                ViewerImage.Visibility = Visibility.Collapsed;
                await PlayAsync(vault, item, VaultFileKind.Photo, item.Format, transport: true, cts.Token);
            }
            else
            {
                double scale = XamlRoot?.RasterizationScale ?? 1;
                double w = Math.Max(ViewerOverlay.ActualWidth, 800) * scale, h = Math.Max(ViewerOverlay.ActualHeight, 600) * scale;
                var source = await DecodeAsync(vault, item, VaultFileKind.Photo, w, h, cts.Token);
                if (cts.IsCancellationRequested) return;
                ViewerImage.Source = source;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or VaultCryptoException or InvalidOperationException or COMException or ArgumentException)
        {
            if (cts.IsCancellationRequested) return;
            ViewerError.Text = item.IsVideo ? L("此视频无法播放（可能缺少解码器）。") : L("此照片无法显示（可能缺少解码器），当前显示的是缩略图。");
            ViewerError.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!cts.IsCancellationRequested) ViewerRing.IsActive = false;
        }
    }

    /// <summary>正在放的视频的解密流（<see cref="StopMedia"/> 时关掉）。</summary>
    private System.IO.Stream? _mediaStream;

    /// <summary>
    /// 放视频：按块解密的流（只解正在读的那一块，不写临时文件，也不把整个视频读进内存；可以拖进度条）。
    /// </summary>
    private async Task PlayAsync(PhotoVault vault, VaultItem item, VaultFileKind part, string format, bool transport, CancellationToken ct)
    {
        var stream = await Task.Run(() => vault.OpenReadStreamAsync(item, part, ct), ct);
        if (ct.IsCancellationRequested) { stream.Dispose(); return; }
        _mediaStream?.Dispose();
        _mediaStream = stream;
        var mime = format == "mov" ? "video/quicktime" : "video/mp4";
        ViewerMedia.AreTransportControlsEnabled = transport;
        ViewerMedia.Source = MediaSource.CreateFromStream(stream.AsRandomAccessStream(), mime);
        ViewerMedia.Visibility = Visibility.Visible;
    }

    private async void ViewerLive_Click(object sender, RoutedEventArgs e)
    {
        if (_viewerIndex < 0 || _session.Vault is not { IsLocked: false } vault || _viewerCts is not { } cts) return;
        var item = _items[_viewerIndex].Item;
        if (item.LiveVideoId is null || item.LiveVideoName is null) return;
        try
        {
            var ext = Path.GetExtension(item.LiveVideoName).TrimStart('.').ToLowerInvariant();
            await PlayAsync(vault, item, VaultFileKind.LiveVideo, ext, transport: false, cts.Token);
            _playingLive = true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or VaultCryptoException or COMException) { }
    }

    /// <summary>实况放完：回到照片。</summary>
    private void OnMediaEnded()
    {
        if (!_playingLive) return;
        StopMedia();
    }

    private void ViewerPrev_Click(object sender, RoutedEventArgs e) { if (_viewerIndex > 0) ShowViewerItem(_viewerIndex - 1); }

    private void ViewerNext_Click(object sender, RoutedEventArgs e) { if (_viewerIndex < _items.Count - 1) ShowViewerItem(_viewerIndex + 1); }

    private void CloseViewer_Click(object sender, RoutedEventArgs e) => CloseViewer();

    private void PageRoot_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        _session.Touch();
        if (IsViewerOpen)
        {
            switch (e.Key)
            {
                case VirtualKey.Escape: CloseViewer(); e.Handled = true; break;
                case VirtualKey.Left: ViewerPrev_Click(this, e); e.Handled = true; break;
                case VirtualKey.Right: ViewerNext_Click(this, e); e.Handled = true; break;
            }
            return;
        }
        if (e.Key == VirtualKey.Escape && IsSelecting) { EndSelection(); e.Handled = true; }
    }
}
