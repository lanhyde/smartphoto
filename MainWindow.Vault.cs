using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SmartPhoto.Platform;
using SmartPhoto.Views;

namespace SmartPhoto;

/// <summary>
/// 主窗口里和私密相册有关的部分（docs/design/private-album.md）：
///   · 侧边栏「私密相册」和页面；
///   · 多选里的「移到私密相册」（没设置 → 去设置；上锁 → 先解锁；确认后加密、删除原文件）；
///   · 自动上锁：最小化、闲置 5 分钟（任何鼠标、键盘操作都算活动）、关窗口；
///   · 私密相册解锁并显示着时，截图和录屏里这个窗口是空的（WDA_EXCLUDEFROMCAPTURE）。
/// </summary>
public sealed partial class MainWindow
{
    private VaultSession _vault = null!;

    private void InitializeVault()
    {
        _vault = new VaultSession(DispatcherQueue);
        VaultPageView.Initialize(_vault, Vm, AppWindow.Id);
        _vault.StateChanged += (_, _) => UpdateCaptureProtection();

        // 任何操作都算活动（已经被别的控件处理过的事件也算）。
        // 鼠标没动、但下面的内容变了时 XAML 也会发 PointerMoved（比如后台扫描刷新界面）：位置真的变了才算
        Windows.Foundation.Point? lastPointer = null;
        WindowRoot.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            var p = e.GetCurrentPoint(null).Position;
            if (lastPointer is { } last && Math.Abs(p.X - last.X) < 2 && Math.Abs(p.Y - last.Y) < 2) return;
            lastPointer = p;
            _vault.Touch();
        }), true);
        WindowRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _vault.Touch()), true);
        WindowRoot.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => _vault.Touch()), true);
        WindowRoot.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, _) => _vault.Touch()), true);

        AppWindow.Changed += (sender, args) =>
        {
            if (args.DidPresenterChange || args.DidSizeChange)
                if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) _vault.Lock();
        };
        Closed += (_, _) => _vault.Lock();
    }

    /// <summary>私密相册的内容在屏幕上时：不让截图、录屏、屏幕共享拍到这个窗口。</summary>
    private void UpdateCaptureProtection()
    {
        bool protect = _section == Section.Private && _vault.IsUnlocked;        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        SetWindowDisplayAffinity(hwnd, protect ? WdaExcludeFromCapture : WdaNone);
    }

    private void OnVaultSectionChanged(bool shown)
    {
        if (shown) VaultPageView.OnShown();
        else VaultPageView.OnHidden();
        UpdateCaptureProtection();
    }

    // ---------------- 移到私密相册 ----------------

    private CancellationTokenSource? _vaultMoveCts;

    private async void SelVault_Click(object sender, RoutedEventArgs e)
    {
        var ids = TimelineView.SelectedIds.ToList();
        if (ids.Count == 0 || _vaultMoveCts is not null) return;

        // 还没设置：先设置（设置完直接是解锁的）
        if (!_vault.Exists)
        {
            var setup = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                RequestedTheme = CurrentTheme(Content.XamlRoot),
                Title = L("请先设置私密相册"),
                Content = L("移入私密相册的照片将加密保存，需先设置主密码。"),
                PrimaryButtonText = L("设置", "动作"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await setup.ShowAsync() != ContentDialogResult.Primary) return;
            var created = await VaultDialogs.SetUpAsync(Content.XamlRoot, AppWindow.Id);
            if (created is not null) _vault.SetUnlocked(created);
            else if (!_vault.Exists) return;
        }
        if (!_vault.IsUnlocked)
        {
            var unlocked = await VaultDialogs.UnlockAsync(Content.XamlRoot, AppWindow.Id, _vault.Root,
                L($"请先解锁，以将 {ids.Count:N0} 项移入私密相册。"));
            if (unlocked is null) return;
            _vault.SetUnlocked(unlocked);
        }

        var confirm = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = CurrentTheme(Content.XamlRoot),
            Title = L($"是否将 {ids.Count:N0} 项移到私密相册？"),
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = L("照片加密并校验后，原文件将被直接删除（包括实况视频、RAW 和编辑信息文件），不进入「最近删除」，也不进入回收站。\n\n") +
                       L("图库中这些照片的相簿信息和识别出的文字也将一并删除；收藏和编辑将随照片加密保存，移出时恢复。\n\n") +
                       L("已被其他程序获取的副本（云盘、备份软件）无法处理，请自行处理。"),
            },
            PrimaryButtonText = L("移到私密相册"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        if (_vault.Vault is not { IsLocked: false } vault) return;   // 等确认的时候被锁上了

        using var busy = _vault.BeginBusy();
        _vaultMoveCts = new CancellationTokenSource();
        EndSelection();
        VaultMoveBar.Title = L($"正在移到私密相册… 0 / {ids.Count:N0}");
        VaultMoveProgress.Value = 0;
        VaultMoveProgress.IsIndeterminate = false;
        VaultMoveBar.IsOpen = true;
        var progress = new Progress<(int Done, int Total)>(p =>
        {
            VaultMoveProgress.Value = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
            VaultMoveProgress.IsIndeterminate = p.Done >= p.Total;
            VaultMoveBar.Title = p.Done < p.Total
                ? L($"正在移到私密相册… {p.Done:N0} / {p.Total:N0}")
                : L("正在清理图库数据库中的残留信息…");
        });
        try
        {
            var result = await Vm.MoveToVaultAsync(vault, ids, progress, _vaultMoveCts.Token);
            var message = result.Done > 0 ? L($"已将 {result.Done:N0} 项移到私密相册，原文件已删除。") : L("未移动任何照片。");
            if (result.Cancelled) message += L($" 已停止，其余 {ids.Count - result.Done - result.Problems.Count:N0} 项未移动。");
            if (result.Done > 0 && ViewModels.AppSettings.VaultScrubPending)
                message += L(" 数据库中的残留信息未能完全清理（数据库正在使用中），将在下次启动时再次清理。");
            ShowResult(message + VaultPage.ProblemsText(result.Problems));
        }
        catch (Exception ex)
        {
            App.LogCrash("移到私密相册", ex);
            ShowResult(L($"移到私密相册时出错：{ex.Message}"));
        }
        finally
        {
            VaultMoveBar.IsOpen = false;
            _vaultMoveCts.Dispose();
            _vaultMoveCts = null;
            _vault.RaiseItemsChanged();
        }
    }

    private void VaultMoveStop_Click(object sender, RoutedEventArgs e) => _vaultMoveCts?.Cancel();

    private const uint WdaNone = 0x0, WdaExcludeFromCapture = 0x11;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
