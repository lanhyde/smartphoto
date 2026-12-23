using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Vault;
using SmartPhoto.Platform;
using SmartPhoto.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace SmartPhoto.Views;

/// <summary>
/// 私密相册的对话框（docs/design/private-album.md 1 第 1、2、9 条）：第一次设置、解锁、显示恢复密钥、设新密码、Windows Hello。
/// 私密相册页和主窗口的「移到私密相册」共用。
/// </summary>
public static class VaultDialogs
{
    public const int MinPasswordLength = 6;

    private static ContentDialog NewDialog(XamlRoot root, string title) => new()
    {
        XamlRoot = root,
        RequestedTheme = MainWindow.CurrentTheme(root),
        Title = title,
    };

    private static TextBlock Note(string text, bool secondary = true)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = secondary ? 12 : 14 };
        // Foreground 设成 null 文字就看不见了：只有次要文字才换颜色
        if (secondary) block.Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"];
        return block;
    }

    private static TextBlock ErrorText() => new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Foreground = new SolidColorBrush(Colors.IndianRed),
        Visibility = Visibility.Collapsed,
    };

    private static void ShowError(TextBlock block, string? text)
    {
        block.Text = text ?? "";
        block.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------------- 第一次设置 ----------------

    /// <summary>
    /// 第一次设置：选文件夹、设主密码 → 新建保险库 → 显示恢复密钥（要确认已经另外保存）→ 问要不要开 Windows Hello。
    /// 选的文件夹里已经有保险库时，改成用它（回到上锁状态，返回 null）。取消返回 null。
    /// </summary>
    public static async Task<PhotoVault?> SetUpAsync(XamlRoot root, Microsoft.UI.WindowId windowId)
    {
        string folder = AppSettings.VaultRoot;
        var folderText = new TextBlock { Text = folder, TextWrapping = TextWrapping.Wrap, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var change = new Button { Content = L("更改…") };
        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        folderRow.Children.Add(folderText);
        Grid.SetColumn(change, 1);
        folderRow.Children.Add(change);

        var pw = new PasswordBox { Header = L("主密码"), PlaceholderText = L($"至少 {MinPasswordLength} 个字符") };
        var pw2 = new PasswordBox { Header = L("再次输入") };
        var error = ErrorText();
        var ring = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 12, MaxWidth = 440 };
        panel.Children.Add(Note(L("移入的照片将使用 AES-256 加密并保存在以下文件夹中，只有 SmartPhoto 配合您的主密码才能打开。原文件在加密并校验后将直接删除。"), secondary: false));
        panel.Children.Add(new TextBlock { Text = L("保险库文件夹"), FontSize = 13, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(folderRow);
        panel.Children.Add(Note(L("可以像普通文件夹一样整体复制备份；其中的文件均已加密。卸载 SmartPhoto 也不会删除此文件夹。")));
        panel.Children.Add(pw);
        panel.Children.Add(pw2);
        panel.Children.Add(Note(L("忘记主密码时可使用恢复密钥（下一步显示）。如果两者都丢失，照片将永远无法打开，SmartPhoto 也无法帮您找回。")));
        panel.Children.Add(error);
        panel.Children.Add(ring);

        var dialog = NewDialog(root, L("设置私密相册"));
        dialog.Content = new ScrollViewer { Content = panel };
        dialog.PrimaryButtonText = L("下一步");
        dialog.CloseButtonText = L("取消");
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.IsPrimaryButtonEnabled = false;

        void Validate()
        {
            bool ok = pw.Password.Length >= MinPasswordLength && pw.Password == pw2.Password;
            dialog.IsPrimaryButtonEnabled = ok;
            ShowError(error, pw2.Password.Length > 0 && pw.Password != pw2.Password ? L("两次输入的密码不一致。") : null);
        }
        pw.PasswordChanged += (_, _) => Validate();
        pw2.PasswordChanged += (_, _) => Validate();

        bool useExisting = false;
        change.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker(windowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                var picked = await picker.PickSingleFolderAsync();
                if (picked is null) return;
                // 选了一个空文件夹就直接用；不空就在里面建「SmartPhoto Private」，免得照片和别的文件混在一起
                folder = PhotoVault.Exists(picked.Path) || IsEmptyFolder(picked.Path)
                    ? picked.Path : Path.Combine(picked.Path, "SmartPhoto Private");
                folderText.Text = folder;
                useExisting = PhotoVault.Exists(folder);
                pw.IsEnabled = pw2.IsEnabled = !useExisting;
                if (useExisting)
                {
                    ShowError(error, null);
                    dialog.IsPrimaryButtonEnabled = true;
                    dialog.PrimaryButtonText = L("使用此保险库");
                    panel.Children.Insert(4, Note(L("此文件夹中已有私密相册，使用其主密码解锁即可。"), secondary: false));
                }
            }
            catch (Exception ex) { ShowError(error, L($"无法打开文件夹选择窗口：{ex.Message}")); }
        };

        PhotoVault? created = null;
        string? recovery = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (useExisting) return;
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            pw.IsEnabled = pw2.IsEnabled = change.IsEnabled = false;
            ring.Visibility = Visibility.Visible;
            try
            {
                if (PhotoVault.Exists(folder)) throw new IOException(L("此文件夹中已有保险库。"));
                (created, recovery) = await PhotoVault.CreateAsync(folder, pw.Password);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowError(error, L($"无法创建保险库：{ex.Message}"));
                args.Cancel = true;
                pw.IsEnabled = pw2.IsEnabled = change.IsEnabled = true;
                dialog.IsPrimaryButtonEnabled = true;
            }
            finally
            {
                ring.Visibility = Visibility.Collapsed;
                deferral.Complete();
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        AppSettings.VaultRoot = folder;
        AppSettings.VaultConfigured = true;
        if (useExisting || created is null || recovery is null) return null;

        await ShowRecoveryKeyAsync(root, windowId, recovery, first: true);
        await OfferHelloAsync(root, created);
        return created;
    }

    private static bool IsEmptyFolder(string path)
    {
        try { using var e = Directory.EnumerateFileSystemEntries(path).GetEnumerator(); return !e.MoveNext(); }
        catch (Exception) { return false; }
    }

    // ---------------- 恢复密钥 ----------------

    /// <summary>显示恢复密钥：复制、保存成文本文件；要勾「已经另外保存好了」才能关。</summary>
    public static async Task ShowRecoveryKeyAsync(XamlRoot root, Microsoft.UI.WindowId windowId, string recoveryKey, bool first)
    {
        var keyText = new TextBlock
        {
            Text = recoveryKey,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 17,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            LineHeight = 26,
        };
        var keyBox = new Border
        {
            Child = keyText,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["AppInputBorderBrush"],
            Background = (Brush)Application.Current.Resources["AppInputBackgroundBrush"],
        };
        var status = Note("");
        var copy = new Button { Content = L("复制") };
        copy.Click += (_, _) =>
        {
            var data = new DataPackage();
            data.SetText(recoveryKey);
            Clipboard.SetContent(data);
            status.Text = L("已复制。粘贴到密码管理器后，请清除剪贴板。");
        };
        var save = new Button { Content = L("保存为文本文件…") };
        save.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileSavePicker(windowId) { SuggestedFileName = L("SmartPhoto 私密相册恢复密钥"), DefaultFileExtension = ".txt" };
                picker.FileTypeChoices.Add(L("文本文件"), new List<string> { ".txt" });
                var file = await picker.PickSaveFileAsync();
                if (file is null) return;
                await File.WriteAllTextAsync(file.Path,
                    L($"SmartPhoto 私密相册的恢复密钥\r\n\r\n{recoveryKey}\r\n\r\n") +
                    L("忘记主密码时，可用此密钥解锁私密相册。请将此文件保存到 U 盘或打印出来，不要存放在保险库所在的电脑上。\r\n"));
                status.Text = L($"已保存到 {file.Path}。建议移至 U 盘或打印后，从本机删除。");
            }
            catch (Exception ex) { status.Text = L($"无法保存：{ex.Message}"); }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(copy);
        buttons.Children.Add(save);
        var check = new CheckBox { Content = L("我已另行保存恢复密钥") };

        var panel = new StackPanel { Spacing = 12, MaxWidth = 460 };
        panel.Children.Add(Note(first
            ? L("忘记主密码时，可用此恢复密钥解锁。密钥仅显示这一次，请抄写、打印或保存到密码管理器中。")
            : L("新的恢复密钥已生效，旧密钥不再可用。新密钥仅显示这一次。"), secondary: false));
        panel.Children.Add(keyBox);
        panel.Children.Add(buttons);
        panel.Children.Add(status);
        panel.Children.Add(Note(L("如果主密码和恢复密钥均已丢失，照片将永远无法打开，任何人都无法帮您找回。")));
        panel.Children.Add(check);

        var dialog = NewDialog(root, L("保存恢复密钥"));
        dialog.Content = new ScrollViewer { Content = panel };
        dialog.PrimaryButtonText = L("完成");
        dialog.IsPrimaryButtonEnabled = false;
        dialog.DefaultButton = ContentDialogButton.Primary;
        check.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
        check.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        // Esc 也关不掉：一定要确认过
        dialog.Closing += (_, args) => { if (check.IsChecked != true) args.Cancel = true; };
        await dialog.ShowAsync();
    }

    // ---------------- 解锁 ----------------

    /// <summary>
    /// 解锁对话框（从图库「移到私密相册」时用；私密相册页上锁时是页面上的输入框）。
    /// 有 Windows Hello 时先试 Hello，取消了再输密码。返回解锁的保险库，取消返回 null。
    /// </summary>
    public static async Task<PhotoVault?> UnlockAsync(XamlRoot root, Microsoft.UI.WindowId windowId, string vaultRoot, string reason)
    {
        if (PhotoVault.HasHello(vaultRoot))
        {
            var (vault, _) = await UnlockWithHelloAsync(vaultRoot);
            if (vault is not null) return vault;
        }

        var pw = new PasswordBox { PlaceholderText = L("主密码") };
        var error = ErrorText();
        var ring = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var recovery = new HyperlinkButton { Content = L("忘记密码？用恢复密钥"), Padding = new Thickness(0) };
        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(Note(reason, secondary: false));
        panel.Children.Add(pw);
        panel.Children.Add(error);
        panel.Children.Add(ring);
        panel.Children.Add(recovery);

        var dialog = NewDialog(root, L("解锁私密相册"));
        dialog.Content = panel;
        dialog.PrimaryButtonText = L("解锁");
        dialog.CloseButtonText = L("取消");
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.IsPrimaryButtonEnabled = false;
        pw.PasswordChanged += (_, _) => dialog.IsPrimaryButtonEnabled = pw.Password.Length > 0;

        PhotoVault? unlocked = null;
        bool wantsRecovery = false;
        recovery.Click += (_, _) => { wantsRecovery = true; dialog.Hide(); };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            pw.IsEnabled = false;
            ring.Visibility = Visibility.Visible;
            try
            {
                unlocked = await PhotoVault.UnlockAsync(vaultRoot, pw.Password);
                if (unlocked is null)
                {
                    ShowError(error, L("密码不正确。"));
                    args.Cancel = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultCryptoException)
            {
                ShowError(error, L($"无法打开保险库：{ex.Message}"));
                args.Cancel = true;
            }
            finally
            {
                ring.Visibility = Visibility.Collapsed;
                pw.IsEnabled = true;
                if (args.Cancel) { pw.Password = ""; pw.Focus(FocusState.Programmatic); }
                deferral.Complete();
            }
        };
        await dialog.ShowAsync();
        if (wantsRecovery) return await UnlockWithRecoveryAsync(root, vaultRoot);
        return unlocked;
    }

    /// <summary>Windows Hello 解锁。失败时返回要显示的话（取消时为 null）。</summary>
    public static async Task<(PhotoVault? Vault, string? Error)> UnlockWithHelloAsync(string vaultRoot)
    {
        if (PhotoVault.ReadVaultId(vaultRoot) is not { } vaultId) return (null, L("无法读取保险库信息。"));
        var (status, key) = await HelloKey.GetAsync(vaultId);
        if (key is null)
        {
            return (null, status switch
            {
                HelloKey.Status.Canceled => null,
                HelloKey.Status.NotFound => L("本机上未找到 Windows Hello 凭据，请使用主密码解锁，然后在「…」中重新开启 Windows Hello。"),
                HelloKey.Status.Unavailable => L("Windows Hello 当前不可用，请使用主密码解锁。"),
                _ => L("Windows Hello 解锁失败，请使用主密码。"),
            });
        }
        try
        {
            var vault = await PhotoVault.UnlockWithHelloKeyAsync(vaultRoot, key);
            return vault is null ? (null, L("Windows Hello 凭据与保险库不匹配（可能已在其他位置更改），请使用主密码解锁。")) : (vault, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultCryptoException)
        {
            return (null, L($"无法打开保险库：{ex.Message}"));
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>用恢复密钥解锁，成功后一定要设新密码（旧的已经忘了）。</summary>
    public static async Task<PhotoVault?> UnlockWithRecoveryAsync(XamlRoot root, string vaultRoot)
    {
        var box = new TextBox
        {
            PlaceholderText = L("XXXX-XXXX-XXXX-…（13 组）"),
            FontFamily = new FontFamily("Consolas"),
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = false,
        };
        var error = ErrorText();
        var panel = new StackPanel { Spacing = 10, MaxWidth = 440 };
        panel.Children.Add(Note(L("输入设置私密相册时保存的恢复密钥。不区分大小写，空格和连字符可忽略。"), secondary: false));
        panel.Children.Add(box);
        panel.Children.Add(error);

        var dialog = NewDialog(root, L("使用恢复密钥解锁"));
        dialog.Content = panel;
        dialog.PrimaryButtonText = L("解锁");
        dialog.CloseButtonText = L("取消");
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.IsPrimaryButtonEnabled = false;
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Text.Trim().Length > 0;

        PhotoVault? unlocked = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                if (VaultKeys.ParseRecoveryKey(box.Text) is null)
                {
                    ShowError(error, L("格式不正确：恢复密钥由 52 个字母和数字组成，分为 13 组。"));
                    args.Cancel = true;
                    return;
                }
                unlocked = await PhotoVault.UnlockWithRecoveryKeyAsync(vaultRoot, box.Text);
                if (unlocked is null)
                {
                    ShowError(error, L("此恢复密钥无法打开此保险库（可能已更换为新密钥）。"));
                    args.Cancel = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultCryptoException)
            {
                ShowError(error, L($"无法打开保险库：{ex.Message}"));
                args.Cancel = true;
            }
            finally { deferral.Complete(); }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || unlocked is null) return null;

        await SetNewPasswordAsync(root, unlocked, required: true);
        return unlocked;
    }

    // ---------------- 改密码 ----------------

    /// <summary>设新主密码。<paramref name="required"/>：用恢复密钥解锁之后，不设不能关。改成功返回 true。</summary>
    public static async Task<bool> SetNewPasswordAsync(XamlRoot root, PhotoVault vault, bool required)
    {
        var pw = new PasswordBox { Header = L("新的主密码"), PlaceholderText = L($"至少 {MinPasswordLength} 个字符") };
        var pw2 = new PasswordBox { Header = L("再次输入") };
        var error = ErrorText();
        var ring = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 12, MinWidth = 320, MaxWidth = 440 };
        panel.Children.Add(Note(required
            ? L("已使用恢复密钥解锁。请设置新的主密码，旧密码将不再可用。恢复密钥保持不变，仍然有效。")
            : L("旧密码将立即失效。恢复密钥和 Windows Hello 不受影响，照片无需重新加密。"), secondary: false));
        panel.Children.Add(pw);
        panel.Children.Add(pw2);
        panel.Children.Add(error);
        panel.Children.Add(ring);

        var dialog = NewDialog(root, required ? L("设置新的主密码") : L("更改主密码"));
        dialog.Content = panel;
        dialog.PrimaryButtonText = L("保存");
        if (!required) dialog.CloseButtonText = L("取消");
        dialog.DefaultButton = ContentDialogButton.Primary;
        dialog.IsPrimaryButtonEnabled = false;
        void Validate()
        {
            dialog.IsPrimaryButtonEnabled = pw.Password.Length >= MinPasswordLength && pw.Password == pw2.Password;
            ShowError(error, pw2.Password.Length > 0 && pw.Password != pw2.Password ? L("两次输入的密码不一致。") : null);
        }
        pw.PasswordChanged += (_, _) => Validate();
        pw2.PasswordChanged += (_, _) => Validate();

        bool saved = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            ring.Visibility = Visibility.Visible;
            try
            {
                await vault.ChangePasswordAsync(pw.Password);
                saved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                ShowError(error, L($"无法保存：{ex.Message}"));
                args.Cancel = true;
                dialog.IsPrimaryButtonEnabled = true;
            }
            finally
            {
                ring.Visibility = Visibility.Collapsed;
                deferral.Complete();
            }
        };
        if (required) dialog.Closing += (_, args) => { if (!saved) args.Cancel = true; };
        await dialog.ShowAsync();
        return saved;
    }

    // ---------------- Windows Hello ----------------

    /// <summary>设置完成后：这台电脑支持 Windows Hello 就问一次。</summary>
    private static async Task OfferHelloAsync(XamlRoot root, PhotoVault vault)
    {
        if (!await HelloKey.IsSupportedAsync()) return;
        var dialog = NewDialog(root, L("是否使用 Windows Hello 解锁？"));
        dialog.Content = Note(L("开启后可使用指纹、面部识别或 PIN 解锁私密相册，无需每次输入主密码。主密码和恢复密钥仍然可用。之后也可在私密相册的「…」中开启或关闭。"), secondary: false);
        dialog.PrimaryButtonText = L("打开");
        dialog.CloseButtonText = L("暂不");
        dialog.DefaultButton = ContentDialogButton.Primary;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await EnableHelloAsync(vault);
    }

    /// <summary>打开 Windows Hello：建凭据（会弹出 Hello）、包一份数据密钥。返回要显示的错误（成功或取消为 null）。</summary>
    public static async Task<string?> EnableHelloAsync(PhotoVault vault)
    {
        var (status, key) = await HelloKey.CreateAsync(vault.VaultId);
        if (key is null)
            return status == HelloKey.Status.Canceled ? null : L("无法开启 Windows Hello。请确认已在 Windows 设置中设置 PIN 或指纹/面部识别。");
        try
        {
            await vault.EnableHelloAsync(key);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await HelloKey.DeleteAsync(vault.VaultId);
            return L($"无法保存：{ex.Message}");
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    public static async Task DisableHelloAsync(PhotoVault vault)
    {
        await vault.DisableHelloAsync();
        await HelloKey.DeleteAsync(vault.VaultId);
    }
}
