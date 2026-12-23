using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SmartPhoto.Platform;

/// <summary>
/// Windows 的系统分享面板（docs/design/export-share.md 第 4 节）。桌面版 WinUI 3 没有 CoreWindow，
/// 要用 <see cref="DataTransferManagerInterop"/> 按窗口句柄拿 <see cref="DataTransferManager"/>。
/// 分享的文件先导出到临时文件夹（<see cref="TempExports"/>），一天后清掉。
/// </summary>
internal static class ShareSheet
{
    /// <summary>这次分享用的临时文件夹（顺便清掉一天前的）。</summary>
    public static string NewTempFolder() => TempExports.NewFolder("share");

    /// <summary>打开分享面板，分享这些文件。</summary>
    public static void Share(IntPtr hwnd, IReadOnlyList<string> files, string title)
    {
        var manager = DataTransferManagerInterop.GetForWindow(hwnd);
        void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            sender.DataRequested -= OnDataRequested;   // 只用这一次
            var request = args.Request;
            request.Data.Properties.Title = title;
            request.Data.Properties.Description = files.Count == 1 ? Path.GetFileName(files[0]) : L($"{files.Count} 张照片");
            var deferral = request.GetDeferral();
            _ = FillAsync();

            async Task FillAsync()
            {
                try
                {
                    var items = new List<IStorageItem>(files.Count);
                    foreach (var f in files) items.Add(await StorageFile.GetFileFromPathAsync(f));
                    request.Data.SetStorageItems(items);
                }
                catch (Exception ex)
                {
                    request.FailWithDisplayText(L($"无法分享：{ex.Message}"));
                }
                finally
                {
                    deferral.Complete();
                }
            }
        }
        manager.DataRequested += OnDataRequested;
        DataTransferManagerInterop.ShowShareUIForWindow(hwnd);
    }
}
