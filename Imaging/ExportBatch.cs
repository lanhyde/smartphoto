using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Metadata;

namespace SmartPhoto.Imaging;

/// <summary>
/// 要导出的一张：原图、实况视频（配方选了视频帧时）、配方、改过的日期位置。
/// 视频（<paramref name="IsVideo"/>）：改过的重新做成 MP4，写 <paramref name="Taken"/> 里的拍摄时间和位置；没改过的给原文件（docs/design/video-edit.md 第 7 节）。
/// </summary>
internal sealed record ExportItem(long Id, string SourcePath, string? LiveVideoPath, EditRecipe? Recipe, ExifOverrides? Overrides,
    bool IsVideo = false, (DateTime? TakenAt, (double Latitude, double Longitude)? Location) Taken = default)
{
    /// <summary>视频要重新做（剪过、改过画面、去掉了声音）。</summary>
    public bool IsEditedVideo => IsVideo && Recipe?.ForVideo() is { IsIdentity: false };

    /// <summary>导出的文件的扩展名。</summary>
    public string Extension => !IsVideo ? ".jpg" : IsEditedVideo ? ".mp4" : Path.GetExtension(SourcePath);
}

/// <summary>
/// 批量导出（docs/design/export-share.md）：逐张按选项导出到一个文件夹，文件名不和任何已有文件重复。
/// 一张失败不影响别的；取消时已经导出的留着。
/// </summary>
internal static class ExportBatch
{
    /// <param name="Files">导出了的文件。</param>
    /// <param name="Failed">失败的（原文件名 + 原因）。</param>
    /// <param name="NoExif">因为隐私选项没法只去掉那几项、整块 EXIF 都没写的张数。</param>
    public sealed record Summary(IReadOnlyList<string> Files, IReadOnlyList<(string Name, string Error)> Failed, int NoExif, bool Cancelled);

    /// <param name="progress">做完的张数（做到一半的视频算小数）。</param>
    public static async Task<Summary> RunAsync(IReadOnlyList<ExportItem> items, string folder, ExportOptions options,
        IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        var failed = new List<(string, string)>();
        int noExif = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (ct.IsCancellationRequested) return new Summary(files, failed, noExif, true);
            var item = items[i];
            var dest = ExportNaming.UniquePath(item.SourcePath, folder, taken, extension: item.Extension);
            try
            {
                if (item.IsVideo)
                {
                    int done = i;
                    await ExportVideoAsync(item, dest, options.RemoveLocation,
                        progress is null ? null : new SyncProgress(f => progress.Report(done + f)), ct).ConfigureAwait(false);
                }
                else
                {
                    var r = await EditExporter.ExportAsync(item.SourcePath, item.LiveVideoPath, item.Recipe, dest, ct, item.Overrides, options)
                        .ConfigureAwait(false);
                    if (r.ExifDroppedForPrivacy) noExif++;
                }
                files.Add(dest);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDelete(dest + ".tmp");
                return new Summary(files, failed, noExif, true);
            }
            catch (Exception ex)
            {
                TryDelete(dest + ".tmp");
                failed.Add((Path.GetFileName(item.SourcePath), ex.Message));
            }
            progress?.Report(i + 1);
        }
        return new Summary(files, failed, noExif, false);
    }

    /// <summary>
    /// 一个视频：改过的按配方重新做成 MP4（转好的声音放在临时文件夹里，做完删掉）；没改过的拷贝原文件。
    /// </summary>
    public static async Task ExportVideoAsync(ExportItem item, string dest, bool removeLocation, IProgress<double>? progress, CancellationToken ct)
    {
        if (!item.IsEditedVideo)
        {
            await Task.Run(() => File.Copy(item.SourcePath, dest, overwrite: true), ct).ConfigureAwait(false);
            progress?.Report(1);
            return;
        }
        var temp = Path.Combine(Path.GetTempPath(), "SmartPhoto-video", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var stamp = Core.Video.MovieStamp.From(item.Taken.TakenAt, item.Taken.Location, removeLocation);
            await VideoEditExporter.ExportAsync(item.SourcePath, item.Recipe!, dest, temp, stamp, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>直接在报告的线程上调。</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
