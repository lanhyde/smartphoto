using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.LocalSend;
using SmartPhoto.ViewModels;

namespace SmartPhoto;

/// <summary>
/// LocalSend 接收（docs/design/localsend.md 3.2）：问用户的弹窗、接收中的进度条、收完加入图库和结果条。
/// 开关在设置页；打开过的话启动时自动开始接收。
/// </summary>
public sealed partial class MainWindow
{
    private void InitializeLocalSend()
    {
        var ls = Vm.LocalSend;
        ls.AskUser = AskLocalSendAsync;
        ls.Progress += p => DispatcherQueue.TryEnqueue(() => ShowLocalSendProgress(p));
        ls.Completed += r => DispatcherQueue.TryEnqueue(() => _ = OnLocalSendCompletedAsync(r));
        if (AppSettings.LocalSendEnabled) _ = ls.StartAsync();
    }

    /// <summary>后台线程调用：切到 UI 线程弹窗，等用户回答（超时、手机取消时 <paramref name="ct"/> 取消 → 关掉弹窗当拒绝）。</summary>
    private Task<bool> AskLocalSendAsync(LocalSendOffer offer, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            ContentDialog? dialog = null;
            using var reg = ct.Register(() => DispatcherQueue.TryEnqueue(() => { dialog?.Hide(); tcs.TrySetResult(false); }));
            try
            {
                if (ct.IsCancellationRequested || Content.XamlRoot is null) { tcs.TrySetResult(false); return; }
                var trust = new CheckBox { Content = L("以后自动接收此设备"), Margin = new Thickness(0, 8, 0, 0) };
                var panel = new StackPanel { Spacing = 4, MinWidth = 380 };
                panel.Children.Add(new TextBlock { Text = L($"共 {FormatBytes(offer.TotalBytes)}，将保存至 {AppSettings.ImportRoot}（按年\\月分类）。"), TextWrapping = TextWrapping.Wrap });
                if (offer.Skipped.Count > 0)
                    panel.Children.Add(new TextBlock
                    {
                        Text = L($"另有 {offer.Skipped.Count} 个非照片或视频的文件将不会被接收。"),
                        TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7,
                    });
                if (offer.SenderFingerprint.Length > 0) panel.Children.Add(trust);
                dialog = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = L($"「{offer.Sender.Alias}」请求发送{Describe(offer.PhotoCount, offer.VideoCount)}"),
                    Content = panel,
                    PrimaryButtonText = L("接收"), CloseButtonText = L("拒绝"), DefaultButton = ContentDialogButton.Primary,
                };
                FlashTaskbar();
                var result = await dialog.ShowAsync();
                bool yes = result == ContentDialogResult.Primary && !ct.IsCancellationRequested;
                if (yes && trust.IsChecked == true) Platform.LocalSendService.Trust(offer.SenderFingerprint, offer.Sender.Alias);
                tcs.TrySetResult(yes);
            }
            catch (Exception ex)
            {
                // 已经有别的对话框开着（WinUI 一次只能开一个）：当拒绝，手机上会显示被拒绝
                App.LogCrash("LocalSend 询问", ex);
                tcs.TrySetResult(false);
            }
        }))
            tcs.TrySetResult(false);
        return tcs.Task;
    }

    private static string Describe(int photos, int videos) =>
        (photos, videos) switch
        {
            ( > 0, > 0) => L($" {photos} 张照片和 {videos} 个视频"),
            ( > 0, _) => L($" {photos} 张照片"),
            _ => L($" {videos} 个视频"),
        };

    private void ShowLocalSendProgress(LocalSendProgress p)
    {
        LocalSendBar.Title = L($"正在从「{p.SenderAlias}」接收");
        LocalSendBar.Message = $"{p.FilesDone} / {p.FilesTotal} · {FormatBytes(p.BytesDone)} / {FormatBytes(p.BytesTotal)}";
        LocalSendProgressBar.Value = p.BytesTotal > 0 ? 100.0 * p.BytesDone / p.BytesTotal : 0;
        LocalSendBar.IsOpen = true;
    }

    private async Task OnLocalSendCompletedAsync(LocalSendReceived r)
    {
        LocalSendBar.IsOpen = false;
        string scan = "";
        if (r.Saved.Count > 0)
        {
            try { scan = await Vm.AddToLibraryAsync(r.Root); }
            catch (Exception ex) { scan = L($"加入图库失败：{ex.Message}"); }
        }
        var parts = new System.Collections.Generic.List<string>();
        if (r.Saved.Count > 0) parts.Add(L($"从「{r.SenderAlias}」收到 {r.Saved.Count} 项"));
        if (r.AlreadyThere > 0) parts.Add(L($"{r.AlreadyThere} 项已存在"));
        if (r.Failed > 0) parts.Add(L($"{r.Failed} 个未完整接收"));
        if (parts.Count == 0) parts.Add(r.Cancelled ? L($"「{r.SenderAlias}」已取消发送") : L($"未从「{r.SenderAlias}」收到照片"));
        ShowResult(string.Join(L("，"), parts) + (r.Cancelled && r.Saved.Count > 0 ? L("（中途已取消）") : "") + L("。") + scan);
    }

    private void LocalSendStop_Click(object sender, RoutedEventArgs e) => Vm.LocalSend.CancelCurrent();

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F1} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
        >= 1L << 10 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} B",
    };

    /// <summary>窗口不在前面时让任务栏按钮闪一下（有人在发照片）。</summary>
    private void FlashTaskbar()
    {
        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this),
            Flags = 0x3 | 0xC,   // FLASHW_ALL | FLASHW_TIMERNOFG
            Count = 5,
        };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
