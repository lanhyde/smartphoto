using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Ml;
using SmartPhoto.Core.Colorizing;
using SmartPhoto.Imaging;

namespace SmartPhoto.ViewModels;

/// <summary>上色模型（老照片自动上色，docs/design/colorize.md 第 4 节）：设置里的下载、导入、删除。</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _colorizeDownloadCts;

    [ObservableProperty]
    public partial bool ColorizeModelInstalled { get; set; }

    [ObservableProperty]
    public partial bool ColorizeModelBusy { get; set; }

    [ObservableProperty]
    public partial double ColorizeModelProgress { get; set; }

    [ObservableProperty]
    public partial string ColorizeModelText { get; set; } = "";

    public static string ColorizeModelSizeText => FormatBytes(ColorizeModelPackage.TotalBytes);
    public static string ColorizeModelPageUrl => ColorizeModelPackage.CanDownload
        ? ColorizeModelPackage.PageUrl
        : $"https://huggingface.co/{ColorizeModelPackage.Repository}";
    public static bool ColorizeModelCanDownload => ColorizeModelPackage.CanDownload;

    public void RefreshColorizeModelState()
    {
        if (ColorizeModelBusy) return;
        var dir = ColorizeService.ModelDirectory;
        ColorizeModelInstalled = ColorizeModelPackage.TryReadVersion(dir) is not null;
        // 模型文件被别的办法放进来 / 拿走了：上色那边也重读
        if (ColorizeModelInstalled != ColorizeService.ModelInstalled) ColorizeService.RefreshModel();
        long partial = ColorizeModelInstalled ? 0 : ColorizeModelPackage.PartialBytes(dir);
        ColorizeModelText = ColorizeModelInstalled
            ? L($"上色模型已下载（{ColorizeModelSizeText}，保存在本机，上色时无需联网，照片不会上传）。")
            : partial > 0
                ? L($"上色模型已下载部分（{FormatBytes(partial)} / {ColorizeModelSizeText}），点击「下载」继续。")
                : L($"用于编辑器「调整」页的「自动上色」：为黑白、泛黄的老照片推测颜色，明暗和细节沿用原照片。未下载则无法上色（{ColorizeModelSizeText}，只需从 Hugging Face 下载一次）。");
    }

    public Task<string?> DownloadColorizeModelsAsync() => RunColorizeModelJobAsync(L("正在下载上色模型"),
        async (dir, progress, ct) =>
        {
            await ColorizeModelPackage.DownloadAsync(SceneHttp, dir, progress, ct);
            return [];
        });

    public Task<string?> ImportColorizeModelsAsync(string folder) => RunColorizeModelJobAsync(L("正在导入上色模型"),
        (dir, progress, ct) => ColorizeModelPackage.ImportAsync(folder, dir, progress, ct));

    public void CancelColorizeModelJob() => _colorizeDownloadCts?.Cancel();

    private async Task<string?> RunColorizeModelJobAsync(string verb,
        Func<string, IProgress<ModelDownloadProgress>, CancellationToken, Task<System.Collections.Generic.IReadOnlyList<string>>> job)
    {
        if (ColorizeModelBusy) return null;
        ColorizeModelBusy = true;
        ColorizeModelProgress = 0;
        ColorizeModelText = $"{verb}…";
        using var cts = _colorizeDownloadCts = new CancellationTokenSource();
        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            ColorizeModelProgress = p.Fraction * 100;
            ColorizeModelText = L($"{verb}：{FormatBytes(p.Done)} / {FormatBytes(p.Total)}");
        });
        string? error = null;
        try
        {
            ColorizeService.UnloadModel();
            var bad = await Task.Run(() => job(ColorizeService.ModelDirectory, progress, cts.Token));
            if (bad.Count > 0)
                error = L($"以下文件缺失或与应用要求的不一致：{string.Join(L("、"), bad)}。请从 Hugging Face 的模型页面重新下载。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ColorizeModelUnavailableException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            error = ex.Message;
        }
        finally
        {
            _colorizeDownloadCts = null;
            ColorizeModelBusy = false;
        }
        ColorizeService.RefreshModel();
        RefreshColorizeModelState();
        return error;
    }

    public async Task<string?> DeleteColorizeModelsAsync()
    {
        if (ColorizeModelBusy) return null;
        ColorizeService.UnloadModel();
        string? error = null;
        try { await Task.Run(() => ColorizeModelPackage.Delete(ColorizeService.ModelDirectory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
        ColorizeService.RefreshModel();
        RefreshColorizeModelState();
        return error;
    }
}
