using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Ml;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Imaging;

namespace SmartPhoto.ViewModels;

/// <summary>抠图模型（抠出主体，docs/design/subject-cutout.md 第 10 节第 2 条）：设置里的下载、导入、删除。</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _cutoutDownloadCts;

    [ObservableProperty]
    public partial bool CutoutModelInstalled { get; set; }

    [ObservableProperty]
    public partial bool CutoutModelBusy { get; set; }

    [ObservableProperty]
    public partial double CutoutModelProgress { get; set; }

    [ObservableProperty]
    public partial string CutoutModelText { get; set; } = "";

    public static string CutoutModelSizeText => FormatBytes(CutoutModelPackage.TotalBytes);
    public static string CutoutModelPageUrl => CutoutModelPackage.CanDownload
        ? CutoutModelPackage.PageUrl
        : $"https://huggingface.co/{CutoutModelPackage.Repository}";
    public static bool CutoutModelCanDownload => CutoutModelPackage.CanDownload;

    public void RefreshCutoutModelState()
    {
        if (CutoutModelBusy) return;
        var dir = CutoutService.ModelDirectory;
        CutoutModelInstalled = CutoutModelPackage.TryReadVersion(dir) is not null;
        // 模型文件被别的办法放进来 / 拿走了：抠图那边也重读
        if (CutoutModelInstalled != CutoutService.ModelInstalled) CutoutService.RefreshModel();
        long partial = CutoutModelInstalled ? 0 : CutoutModelPackage.PartialBytes(dir);
        CutoutModelText = CutoutModelInstalled
            ? L($"主体提取模型已下载（{CutoutModelSizeText}，保存在本机，提取时无需联网）。")
            : partial > 0
                ? L($"主体提取模型已下载部分（{FormatBytes(partial)} / {CutoutModelSizeText}），点击「下载」继续。")
                : L($"用于大图「主体」（将人物、猫、物品提取出来，复制为透明 PNG 或制作成贴纸）和修补页「点选」（{CutoutModelSizeText}，只需从 Hugging Face 下载一次）。");
    }

    public Task<string?> DownloadCutoutModelsAsync() => RunCutoutModelJobAsync(L("正在下载主体提取模型"),
        async (dir, progress, ct) =>
        {
            await CutoutModelPackage.DownloadAsync(SceneHttp, dir, progress, ct);
            return [];
        });

    public Task<string?> ImportCutoutModelsAsync(string folder) => RunCutoutModelJobAsync(L("正在导入主体提取模型"),
        (dir, progress, ct) => CutoutModelPackage.ImportAsync(folder, dir, progress, ct));

    public void CancelCutoutModelJob() => _cutoutDownloadCts?.Cancel();

    private async Task<string?> RunCutoutModelJobAsync(string verb,
        Func<string, IProgress<ModelDownloadProgress>, CancellationToken, Task<System.Collections.Generic.IReadOnlyList<string>>> job)
    {
        if (CutoutModelBusy) return null;
        CutoutModelBusy = true;
        CutoutModelProgress = 0;
        CutoutModelText = $"{verb}…";
        using var cts = _cutoutDownloadCts = new CancellationTokenSource();
        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            CutoutModelProgress = p.Fraction * 100;
            CutoutModelText = L($"{verb}：{FormatBytes(p.Done)} / {FormatBytes(p.Total)}");
        });
        string? error = null;
        try
        {
            CutoutService.UnloadModel();
            var bad = await Task.Run(() => job(CutoutService.ModelDirectory, progress, cts.Token));
            if (bad.Count > 0)
                error = L($"以下文件缺失或与应用要求的不一致：{string.Join(L("、"), bad)}。请从 Hugging Face 的模型页面重新下载。");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is CutoutModelUnavailableException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            error = ex.Message;
        }
        finally
        {
            _cutoutDownloadCts = null;
            CutoutModelBusy = false;
        }
        CutoutService.RefreshModel();
        RefreshCutoutModelState();
        return error;
    }

    public async Task<string?> DeleteCutoutModelsAsync()
    {
        if (CutoutModelBusy) return null;
        CutoutService.UnloadModel();
        string? error = null;
        try { await Task.Run(() => CutoutModelPackage.Delete(CutoutService.ModelDirectory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
        CutoutService.RefreshModel();
        RefreshCutoutModelState();
        return error;
    }
}
