using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Core.Upscaling;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Imaging;

/// <summary>
/// 应用这边的放大照片（docs/design/upscale.md）：
///   · 模型随程序安装（Assets\models），用到时才加载，闲 3 分钟卸掉；
///   · 显卡上跑出错就换 CPU 从头再跑，这次运行不再用显卡；
///   · 同一时间只跑一个（预览、放大整张排队）。
/// </summary>
internal static class UpscaleService
{
    /// <summary>预览取原图里多大一块（像素）。</summary>
    public const int PreviewSide = 160;

    private static readonly string ModelDirectory = Path.Combine(AppContext.BaseDirectory, "Assets", "models");
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(3);
    private static UpscaleModel? _model;      // 拿着 Gate 时才碰
    private static bool _gpuBroken;
    private static Timer? _idleTimer;

    /// <summary>要放大的图：编辑后的样子，原尺寸，铺好白底。</summary>
    public static Task<BgraImage> LoadAsync(string path, EditRecipe? recipe, Func<string?> liveVideo, CancellationToken ct) => Task.Run(async () =>
    {
        var live = recipe?.UsesLiveVideo == true ? liveVideo() : null;
        using var bmp = await EditExporter.RenderAsync(path, live, recipe, ct).ConfigureAwait(false);
        return RetouchService.ToImage(bmp);
    }, ct);

    /// <summary>预览：同一块的普通放大和 AI 放大，尺寸一样。(x, y) 是那一块的左上角。</summary>
    public static (int X, int Y, int Width, int Height) PreviewRegion(BgraImage source, double centerX, double centerY)
    {
        int w = Math.Min(PreviewSide, source.Width), h = Math.Min(PreviewSide, source.Height);
        int x = Math.Clamp((int)Math.Round(centerX * source.Width - w / 2.0), 0, source.Width - w);
        int y = Math.Clamp((int)Math.Round(centerY * source.Height - h / 2.0), 0, source.Height - h);
        return (x, y, w, h);
    }

    public static Task<BgraImage> PreviewAsync(BgraImage source, (int X, int Y, int Width, int Height) r, int scale, CancellationToken ct) =>
        RunAsync(m => UpscaleEngine.RunRegion(source, r.X, r.Y, r.Width, r.Height, scale, m, null, ct), ct);

    /// <summary>
    /// 放大整张，存在原图旁边（「原名_2x.jpg」），返回新文件的路径。取消、失败都不留下文件。
    /// 新照片由文件夹监视加进图库。
    /// </summary>
    /// <param name="progress">放大做完的比例 0..1；到 1 以后还要存文件。</param>
    public static async Task<(string Path, EditExporter.Result Result)> UpscaleAsync(BgraImage source, string path, int scale,
        ExifOverrides? overrides, IProgress<double>? progress, CancellationToken ct)
    {
        using var bitmap = await EnlargeAsync(source, scale, progress, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var dest = UpscaleNaming.UniquePath(path, scale);
        var result = await Task.Run(() => EditExporter.SaveAsync(bitmap, path, dest, ct, overrides, overwrite: false, unpairLive: true), ct).ConfigureAwait(false);
        return (dest, result);
    }

    /// <summary>放大整张，不保存（卡通化保存时用）。</summary>
    public static Task<BgraImage> RunAsync(BgraImage source, int scale, IProgress<double>? progress, CancellationToken ct) =>
        RunAsync(m => UpscaleEngine.Run(source, scale, m, progress, ct), ct);

    // 单独一个方法：换成 SoftwareBitmap 以后那份字节数组（最多 400 MB）就能回收了
    private static async Task<SoftwareBitmap> EnlargeAsync(BgraImage source, int scale, IProgress<double>? progress, CancellationToken ct) =>
        RetouchService.ToBitmap(await RunAsync(source, scale, progress, ct).ConfigureAwait(false));

    private static async Task<BgraImage> RunAsync(Func<IUpscaleModel, BgraImage> run, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                _model ??= UpscaleModel.Load(ModelDirectory, preferGpu: !_gpuBroken);
                try { return run(_model); }
                catch (OnnxRuntimeException e) when (_model.Device == InferenceDevice.DirectML)
                {
                    App.LogCrash("放大模型（显卡）", e);
                    _gpuBroken = true;
                    Unload();
                    _model = UpscaleModel.Load(ModelDirectory, preferGpu: false);
                    return run(_model);
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _idleTimer ??= new Timer(_ => UnloadIfIdle());
            _idleTimer.Change(IdleUnload, Timeout.InfiniteTimeSpan);
            Gate.Release();
        }
    }

    /// <summary>正在用（拿不到 Gate）就不卸：用完会重新计时。</summary>
    private static void UnloadIfIdle()
    {
        if (!Gate.Wait(0)) return;
        try { Unload(); }
        finally { Gate.Release(); }
    }

    private static void Unload()
    {
        _model?.Dispose();
        _model = null;
    }
}
