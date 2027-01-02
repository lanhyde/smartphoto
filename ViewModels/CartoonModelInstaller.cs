using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Cartoon;
using SmartPhoto.Core.Ml;
using SmartPhoto.Imaging;

namespace SmartPhoto.ViewModels;

/// <summary>
/// 卡通化模型的下载、导入、删除（docs/design/cartoon-generative.md 第 4 节）。设置和「卡通化」对话框共用一个：
/// 关掉对话框下载继续，再打开能看到进度。只在界面线程上用。
/// </summary>
public sealed partial class CartoonModelInstaller : ObservableObject
{
    public static CartoonModelInstaller Instance { get; } = new();

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private CancellationTokenSource? _cts;

    private CartoonModelInstaller() { }

    [ObservableProperty]
    public partial bool Installed { get; set; }

    [ObservableProperty]
    public partial bool Busy { get; set; }

    /// <summary>0–100。</summary>
    [ObservableProperty]
    public partial double Progress { get; set; }

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    /// <summary>下载、导入做完了（取消不算）：null = 成功，否则是原因。主窗口提示一次。设置页里自己显示原因，失败时不再触发。</summary>
    public event Action<string?>? Finished;

    public static string SizeText => Gigabytes(CartoonModelPackage.TotalBytes);
    /// <summary>手动下载时要哪几个文件，一行一个。</summary>
    public static string FileNames => string.Join('\n', CartoonModelPackage.Files.Select(f => f.File));
    public static bool CanDownload => CartoonModelPackage.CanDownload;
    public static string PageUrl => CanDownload ? CartoonModelPackage.PageUrl : $"https://huggingface.co/{CartoonModelPackage.Repository}";

    public static string Gigabytes(long bytes) => $"{bytes / 1e9:0.0} GB";

    /// <summary>模型所在磁盘的剩余空间；读不到时 null。</summary>
    public static long? FreeBytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(CartoonService.ModelDirectory)!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public void Refresh()
    {
        if (Busy) return;
        var dir = CartoonService.ModelDirectory;
        Installed = CartoonModelPackage.TryReadVersion(dir) is not null;
        long partial = Installed ? 0 : CartoonModelPackage.PartialBytes(dir);
        Text = Installed
            ? L($"卡通化模型已下载（{SizeText}，保存在本机，生成时无需联网，照片不会上传）。")
            : partial > 0
                ? L($"卡通化模型已下载部分（{Gigabytes(partial)} / {SizeText}），点击「下载」继续。")
                : L($"用于大图右键菜单中的「卡通化」：将照片重新绘制为动漫、3D 或素描形象。需要独立显卡。未下载则无法使用（{SizeText}，只需从 Hugging Face 下载一次）。");
    }

    public Task<string?> DownloadAsync(bool announceFailure) => RunAsync(L("正在下载卡通化模型"), async (dir, progress, ct) =>
    {
        await CartoonModelPackage.DownloadAsync(Http, dir, progress, ct);
        return [];
    }, announceFailure);

    public Task<string?> ImportAsync(string folder) => RunAsync(L("正在导入卡通化模型"),
        (dir, progress, ct) => CartoonModelPackage.ImportAsync(folder, dir, progress, ct), announceFailure: false);

    public void Cancel() => _cts?.Cancel();

    /// <returns>失败的原因；成功、取消时 null。</returns>
    private async Task<string?> RunAsync(string verb, Func<string, IProgress<ModelDownloadProgress>, CancellationToken, Task<IReadOnlyList<string>>> job,
        bool announceFailure)
    {
        if (Busy) return null;
        long need = CartoonModelPackage.RequiredFreeBytes(CartoonService.ModelDirectory);
        if (FreeBytes() is { } free && free < need) return L($"磁盘空间不足：需要 {Gigabytes(need)}，剩余 {Gigabytes(free)}。");
        Busy = true;
        Progress = 0;
        Text = $"{verb}…";
        using var cts = _cts = new CancellationTokenSource();
        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            if (!Busy) return;   // 做完以后才到的
            Progress = p.Fraction * 100;
            Text = L($"{verb}：{Gigabytes(p.Done)} / {Gigabytes(p.Total)}");
        });
        string? error = null;
        bool cancelled = false;
        try
        {
            var bad = await Task.Run(() => job(CartoonService.ModelDirectory, progress, cts.Token));
            if (bad.Count > 0)
                error = L($"以下文件缺失或与应用要求的不一致：{string.Join(L("、"), bad)}。请从 Hugging Face 的模型页面重新下载。");
        }
        catch (OperationCanceledException) { cancelled = true; }
        catch (Exception ex) when (ex is CartoonModelUnavailableException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            error = ex.Message;
        }
        finally
        {
            _cts = null;
            Busy = false;
        }
        Refresh();
        if (!cancelled && (error is null || announceFailure)) Finished?.Invoke(error);
        return error;
    }

    public async Task<string?> DeleteAsync()
    {
        if (Busy) return null;
        string? error = null;
        try { await Task.Run(() => CartoonModelPackage.Delete(CartoonService.ModelDirectory)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
        Refresh();
        return error;
    }

    /// <summary>显卡、内存够不够，给用户看的一句话。</summary>
    internal static string Describe(CartoonGpu gpu)
    {
        string memory = $"{Math.Round(gpu.VideoMemory / (double)(1L << 30)):0} GB";
        return gpu.Support switch
        {
            CartoonSupport.Ok => L($"显卡：{gpu.Device!.Name}（{memory}），可以使用。"),
            CartoonSupport.NotEnoughVideoMemory => L($"此电脑无法使用：需要显存 6 GB 以上的独立显卡，{gpu.Device!.Name} 的显存为 {memory}。"),
            CartoonSupport.NotEnoughMemory => L("此电脑无法使用：需要 16 GB 以上的内存。"),
            _ => L("此电脑无法使用：需要显存 6 GB 以上的独立显卡，未找到独立显卡。"),
        };
    }
}
