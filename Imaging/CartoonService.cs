using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Cartoon;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Platform;
using SmartPhoto.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SmartPhoto.Imaging;

/// <summary>要卡通化的照片：缩到生成用的尺寸。里面有什么只找一次。</summary>
/// <param name="Work">给模型看的图，宽高是 16 的倍数。</param>
/// <param name="Preview">对话框里的「原图」，比例和照片一样。</param>
internal sealed record CartoonSource(BgraImage Work, BgraImage Preview, int ResultWidth, int ResultHeight, bool Upscale)
{
    public CartoonScene? Scene { get; set; }
}

/// <summary>生成好的一张。</summary>
/// <param name="Image">模型画出来的，和 <see cref="CartoonSource.Work"/> 一样大。</param>
internal sealed record CartoonPicture(CartoonStyle Style, BgraImage Image, BgraImage Preview);

/// <summary>卡通化失败，<see cref="Exception.Message"/> 是给用户看的原因。</summary>
internal sealed class CartoonFailedException(string message) : Exception(message);

/// <summary>
/// 应用这边的卡通化（docs/design/cartoon-generative.md）：计算程序随程序安装（cartoon\sd-cli.exe，只有 x64 版），模型由用户下载。
/// 每画一张启动一次程序：出错、显存不够时只是它退出，画完显存马上还回去。同一时间只画一张。
/// </summary>
internal static class CartoonService
{
    private static readonly string ToolDirectory = Path.Combine(AppContext.BaseDirectory, "cartoon");
    private static readonly string Tool = Path.Combine(ToolDirectory, "sd-cli.exe");
    private static readonly string TempDirectory = Path.Combine(App.GetDataDirectory(), "cartoon-temp");
    public static string ModelDirectory { get; } = Path.Combine(App.GetDataDirectory(), "cartoon-models");

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(5);
    private static Task<CartoonGpu>? _gpu;

    /// <summary>这个版本带着计算程序。没有时菜单和设置里都不出现卡通化。</summary>
    public static bool IsAvailable { get; } = File.Exists(Tool);

    /// <summary>这台电脑能不能用。第一次要问一下计算程序，约 1 秒；结果记住。</summary>
    public static Task<CartoonGpu> CheckGpuAsync() => _gpu ??= Task.Run(async () =>
    {
        var text = new StringBuilder();
        try
        {
            await ToolProcess.RunAsync(Tool, ["--list-devices"], ToolDirectory, t => text.Append(t), TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is Win32Exception or TimeoutException) { App.LogCrash("卡通化：查显卡", e); }
        return CartoonGpu.Check(CartoonGpu.ParseDevices(text.ToString().Split('\r', '\n')), SystemHardware.GpuAdapters(), SystemHardware.TotalMemory());
    });

    /// <summary>启动时：删掉上次没来得及删的临时文件。</summary>
    public static void CleanupSoon() => _ = Task.Run(() =>
    {
        try { if (Directory.Exists(TempDirectory)) Directory.Delete(TempDirectory, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.LogCrash("卡通化：清理临时文件", e); }
    });

    /// <summary>编辑后的样子，铺好白底。太长的图返回 null。</summary>
    public static async Task<CartoonSource?> LoadAsync(string path, EditRecipe? recipe, Func<string?> liveVideo, CancellationToken ct)
    {
        var full = await UpscaleService.LoadAsync(path, recipe, liveVideo, ct).ConfigureAwait(false);
        int w = full.Width, h = full.Height;
        if (!CartoonPlanner.CanDraw(w, h)) return null;
        var result = CartoonPlanner.ResultSize(w, h);
        return new CartoonSource(Resize(full, CartoonPlanner.WorkSize(w, h)), Resize(full, CartoonPlanner.PreviewSize(w, h)),
            result.Width, result.Height, CartoonPlanner.UsesUpscaler(CartoonStyle.Anime, w, h));
    }

    private static BgraImage Resize(BgraImage image, (int Width, int Height) to) => (image.Width, image.Height) == to
        ? image : new BgraImage(Resample.Region(image, 0, 0, image.Width, image.Height, to.Width, to.Height), to.Width, to.Height);

    /// <summary>画一张，约 1 分钟。每次都不一样。</summary>
    /// <param name="progress">比例 0..1，大约还要几秒。</param>
    /// <exception cref="CartoonFailedException"/>
    public static async Task<CartoonPicture> GenerateAsync(CartoonSource source, CartoonStyle style,
        IProgress<(double Fraction, double SecondsLeft)>? progress, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        var folder = Path.Combine(TempDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            var gpu = await CheckGpuAsync().ConfigureAwait(false);
            if (gpu is not { Support: CartoonSupport.Ok, Device: { } device }) throw new CartoonFailedException(L("此电脑没有合适的显卡。"));
            Directory.CreateDirectory(folder);
            string photo = Path.Combine(folder, "photo.png"), output = Path.Combine(folder, "result.png");
            await WritePngAsync(source.Work, photo).ConfigureAwait(false);
            var scene = source.Scene ??= await Task.Run(() => FindScene(source.Work), ct).ConfigureAwait(false);
            await RunAsync(CartoonCommand.Arguments(ModelDirectory, device, photo, output, CartoonPrompt.For(style, scene),
                source.Work.Width, source.Work.Height, Random.Shared.Next()), output, source.Work, progress, ct).ConfigureAwait(false);
            var image = await ReadPngAsync(output).ConfigureAwait(false);
            if ((image.Width, image.Height) != (source.Work.Width, source.Work.Height)) throw new CartoonFailedException(L("计算程序的结果有误，请重试。"));
            return new CartoonPicture(style, image, Resize(image, (source.Preview.Width, source.Preview.Height)));
        }
        finally
        {
            await DeleteAsync(folder).ConfigureAwait(false);
            Gate.Release();
        }
    }

    /// <summary>程序刚被结束时，文件可能还被占着一小会儿。实在删不掉的，下次启动时 <see cref="CleanupSoon"/> 再删。</summary>
    private static async Task DeleteAsync(string folder)
    {
        for (int i = 0; i < 10; i++)
        {
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(100).ConfigureAwait(false); }
        }
    }

    /// <summary>找不了（模型文件坏了）就当成普通的画面：只是提示词没那么准。</summary>
    private static CartoonScene FindScene(BgraImage image)
    {
        try { return CartoonScene.Detect(Path.Combine(AppContext.BaseDirectory, "Assets", "models"), image); }
        catch (FaceModelsUnavailableException e)
        {
            App.LogCrash("卡通化：找人和猫狗", e);
            return CartoonScene.From(image, [], []);
        }
    }

    private static async Task RunAsync(IReadOnlyList<string> arguments, string output, BgraImage size,
        IProgress<(double, double)>? progress, CancellationToken ct)
    {
        var parser = new CartoonOutput();
        var estimate = new CartoonProgress(CartoonProgress.ExpectedSeconds(size.Width, size.Height, AppSettings.CartoonSecondsPerMegapixel));
        var clock = Stopwatch.StartNew();
        // 程序十几秒才报一次，中间自己推算
        using var timer = new Timer(_ =>
        {
            lock (parser) progress?.Report(estimate.At(parser, clock.Elapsed.TotalSeconds));
        }, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(250));
        int code;
        try
        {
            code = await ToolProcess.RunAsync(Tool, arguments, ToolDirectory, t => { lock (parser) parser.Feed(t.Span); }, StallAfter, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            App.LogCrash("卡通化：计算程序没有响应", new TimeoutException(parser.Errors));
            throw new CartoonFailedException(L("计算程序长时间没有响应，已停止。请重试。"));
        }
        catch (Win32Exception e)
        {
            App.LogCrash("卡通化：启动计算程序", e);
            throw new CartoonFailedException(L("无法启动计算程序，可能被安全软件拦截。"));
        }
        CartoonFailure? failure;
        lock (parser)
        {
            parser.Finish();
            failure = parser.Failure(code, File.Exists(output));
        }
        if (failure is { } f)
        {
            App.LogCrash("卡通化：计算程序失败", new InvalidOperationException($"{f}, exit code {code}\n{parser.Errors}"));
            throw new CartoonFailedException(f switch
            {
                CartoonFailure.OutOfMemory => L("显存或内存不足。请关闭游戏等占用显卡的程序，然后重试。"),
                CartoonFailure.Model => L("无法读取卡通化模型，文件可能已损坏。请在「设置 › 搜索」中删除模型，然后重新下载。"),
                _ => L("计算程序意外退出，请重试。"),
            });
        }
        AppSettings.CartoonSecondsPerMegapixel = clock.Elapsed.TotalSeconds / (size.Width * size.Height / 1e6);
    }

    private static async Task WritePngAsync(BgraImage image, string path)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)image.Width, (uint)image.Height, 96, 96, image.Pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        await using var file = File.Create(path);
        await stream.AsStreamForRead().CopyToAsync(file).ConfigureAwait(false);
    }

    private static async Task<BgraImage> ReadPngAsync(string path)
    {
        using var stream = new MemoryStream(await File.ReadAllBytesAsync(path).ConfigureAwait(false));
        var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        var image = RetouchService.ToImage(bitmap);
        for (int i = 3; i < image.Pixels.Length; i += 4) image.Pixels[i] = 255;
        return image;
    }

    /// <summary>
    /// 放大到最后的尺寸，存在原图旁边（「原名_toon_anime.jpg」），返回新文件的路径。取消、失败都不留下文件。
    /// 新照片由文件夹监视加进图库。
    /// </summary>
    /// <param name="progress">放大做完的比例 0..1；到 1 以后还要存文件。</param>
    public static async Task<(string Path, EditExporter.Result Result)> SaveAsync(CartoonSource source, CartoonPicture picture,
        string path, ExifOverrides? overrides, IProgress<double>? progress, CancellationToken ct)
    {
        var image = picture.Image;
        if (source.Upscale && picture.Style != CartoonStyle.Sketch)
            image = await UpscaleService.RunAsync(image, CartoonPlanner.SaveScale, progress, ct).ConfigureAwait(false);
        progress?.Report(1);
        return await Task.Run(async () =>
        {
            using var bitmap = RetouchService.ToBitmap(Resize(image, (source.ResultWidth, source.ResultHeight)));
            ct.ThrowIfCancellationRequested();
            var dest = CartoonPlanner.UniquePath(path, picture.Style);
            var result = await EditExporter.SaveAsync(bitmap, path, dest, ct, overrides, overwrite: false, unpairLive: true).ConfigureAwait(false);
            return (dest, result);
        }, ct).ConfigureAwait(false);
    }
}
