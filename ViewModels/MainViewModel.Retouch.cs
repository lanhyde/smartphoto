using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Ml;
using SmartPhoto.Core.Retouching;
using SmartPhoto.Imaging;

namespace SmartPhoto.ViewModels;

/// <summary>修补模型（去污点 / 去路人，docs/design/retouch.md 第 1 节第 7 条）：设置里的下载、导入、删除。</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _retouchDownloadCts;

    [ObservableProperty]
    public partial bool RetouchModelInstalled { get; set; }

    [ObservableProperty]
    public partial bool RetouchModelBusy { get; set; }

    [ObservableProperty]
    public partial double RetouchModelProgress { get; set; }

    [ObservableProperty]
    public partial string RetouchModelText { get; set; } = "";

    public static string RetouchModelSizeText => FormatBytes(RetouchModelPackage.TotalBytes);
    public static string RetouchModelPageUrl => RetouchModelPackage.CanDownload
        ? RetouchModelPackage.PageUrl
        : $"https://huggingface.co/{RetouchModelPackage.Repository}";
    public static bool RetouchModelCanDownload => RetouchModelPackage.CanDownload;

    public void RefreshRetouchModelState()
    {
        if (RetouchModelBusy) return;
        var dir = RetouchService.ModelDirectory;
        RetouchModelInstalled = RetouchModelPackage.TryReadVersion(dir) is not null;
        // 模型文件被别的办法放进来 / 拿走了：修补那边也重读
        if (RetouchModelInstalled != RetouchService.ModelInstalled) RetouchService.RefreshModel();
        long partial = RetouchModelInstalled ? 0 : RetouchModelPackage.PartialBytes(dir);
        RetouchModelText = RetouchModelInstalled
            ? L($"修补模型已下载（{RetouchModelSizeText}，保存在本机，修补时无需联网）。")
            : partial > 0
                ? L($"修补模型已下载部分（{FormatBytes(partial)} / {RetouchModelSizeText}），点击「下载」继续。")
                : L($"用于编辑器「修补」页的涂抹移除。未下载也可修补（使用内置算法，适合平坦区域）；下载后，纹理丰富或面积较大的区域修补效果更自然（{RetouchModelSizeText}，只需从 Hugging Face 下载一次）。");
    }

    public Task<string?> DownloadRetouchModelsAsync() => RunRetouchModelJobAsync(L("正在下载修补模型"),
        async (dir, progress, ct) =>
        {
            await RetouchModelPackage.DownloadAsync(SceneHttp, dir, progress, ct);
            return [];
        });

    public Task<string?> ImportRetouchModelsAsync(string folder) => RunRetouchModelJobAsync(L("正在导入修补模型"),
        (dir, progress, ct) => RetouchModelPackage.ImportAsync(folder, dir, progress, ct));

    public void CancelRetouchModelJob() => _retouchDownloadCts?.Cancel();

    private async Task<string?> RunRetouchModelJobAsync(string verb,
        Func<string, IProgress<ModelDownloadProgress>, CancellationToken, Task<System.Collections.Generic.IReadOnlyList<string>>> job)
    {
        if (RetouchModelBusy) return null;
        RetouchModelBusy = true;
        RetouchModelProgress = 0;
        RetouchModelText = $"{verb}…";
        using var cts = _retouchDownloadCts = new CancellationTokenSource();
        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            RetouchModelProgress = p.Fraction * 100;
            RetouchModelText = L($"{verb}：{FormatBytes(p.Done)} / {FormatBytes(p.Total)}");
        });
        string? error = null;
        try
        {
            RetouchService.UnloadModel();
            var bad = await Task.Run(() => job(RetouchService.ModelDirectory, progress, cts.Token));
            if (bad.Count > 0)
                error = L($"以下文件缺失或与应用要求的不一致：{string.Join(L("、"), bad)}。请从 Hugging Face 的模型页面重新下载。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is RetouchModelUnavailableException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            error = ex.Message;
        }
        finally
        {
            _retouchDownloadCts = null;
            RetouchModelBusy = false;
        }
        RetouchService.RefreshModel();
        RefreshRetouchModelState();
        return error;
    }

    public async Task<string?> DeleteRetouchModelsAsync()
    {
        if (RetouchModelBusy) return null;
        RetouchService.UnloadModel();
        string? error = null;
        try { await Task.Run(() => RetouchModelPackage.Delete(RetouchService.ModelDirectory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
        RetouchService.RefreshModel();
        RefreshRetouchModelState();
        return error;
    }
}
