using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using SmartPhoto.Core.Metadata;

namespace SmartPhoto.Imaging;

/// <summary>拖出去的一项：原文件路径；<paramref name="Render"/> 不为 null 时要先渲染成 JPEG（编辑过、改过日期位置的）。</summary>
internal sealed record DragSource(string Path, ExportItem? Render);

/// <summary>
/// 拖出到其他程序（docs/design/drag-out.md）：只能复制（不让资源管理器把原图「移动」走）；
/// 对方要数据（放下）时才准备文件，编辑过的渲染到临时文件夹。
/// </summary>
internal static class DragOut
{
    /// <summary>
    /// 填好拖动的数据。<paramref name="sources"/> 在对方要数据时才调用（在 UI 线程，里面读库放后台）。
    /// </summary>
    public static void Fill(Microsoft.UI.Xaml.DragStartingEventArgs args, Func<Task<IReadOnlyList<DragSource>>> sources, int count)
    {
        args.AllowedOperations = DataPackageOperation.Copy;
        args.Data.RequestedOperation = DataPackageOperation.Copy;
        args.Data.Properties.Title = count == 1 ? L("照片") : L($"{count} 张照片");
        Task<IReadOnlyList<IStorageItem>>? prepared = null;   // 有的程序拖过时就要一次、放下再要一次：只准备一遍
        args.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                prepared ??= PrepareAsync(await sources());
                request.SetData(await prepared);
            }
            catch (Exception ex)
            {
                App.LogCrash("拖出照片", ex);
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    /// <summary>
    /// 拖出抠出来的图（docs/design/subject-cutout.md 第 2 节）：对方要数据时才出 PNG（<paramref name="render"/> 在后台写好临时文件，返回路径）。
    /// </summary>
    public static void FillCutout(Microsoft.UI.Xaml.DragStartingEventArgs args, Func<Task<string?>> render)
    {
        args.AllowedOperations = DataPackageOperation.Copy;
        args.Data.RequestedOperation = DataPackageOperation.Copy;
        args.Data.Properties.Title = L("提取的主体");
        Task<string?>? prepared = null;
        args.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                prepared ??= render();
                if (await prepared is { } path) request.SetData(new IStorageItem[] { await StorageFile.GetFileFromPathAsync(path) });
            }
            catch (Exception ex)
            {
                App.LogCrash("拖出抠图", ex);
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private static async Task<IReadOnlyList<IStorageItem>> PrepareAsync(IReadOnlyList<DragSource> sources)
    {
        var paths = await Task.Run(async () =>
        {
            var list = new List<string>(sources.Count);
            string? folder = null;
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in sources)
            {
                if (s.Render is not { } item)
                {
                    list.Add(s.Path);
                    continue;
                }
                folder ??= Platform.TempExports.NewFolder("drag");
                var dest = ExportNaming.UniquePath(item.SourcePath, folder, taken, extension: item.Extension);
                try
                {
                    // 改过的视频：放下时才做（长的要等一会儿）
                    if (item.IsVideo) await ExportBatch.ExportVideoAsync(item, dest, removeLocation: false, null, CancellationToken.None);
                    else await EditExporter.ExportAsync(item.SourcePath, item.LiveVideoPath, item.Recipe, dest, CancellationToken.None, item.Overrides);
                    list.Add(dest);
                }
                catch (Exception ex)
                {
                    // 渲染失败：至少把原图给出去
                    App.LogCrash($"拖出时渲染 {Path.GetFileName(item.SourcePath)}", ex);
                    list.Add(s.Path);
                }
            }
            return list;
        });
        var items = new List<IStorageItem>(paths.Count);
        foreach (var p in paths)
        {
            try { items.Add(await StorageFile.GetFileFromPathAsync(p)); }
            catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException) { }
        }
        return items;
    }
}
