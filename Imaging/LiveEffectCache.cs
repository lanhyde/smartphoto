using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Live;
using Windows.Graphics.DirectX;

namespace SmartPhoto.Imaging;

/// <summary>
/// 实况效果的缓存（docs/design/live-effects.md 第 8 节）：<c>LocalState\live-effects\</c> 下
/// 循环 / 来回的小视频（<c>.mp4</c>，套了编辑）和长曝光的图（<c>.png</c>，没套编辑：它是原图，编辑在后面套）。
/// <para>
/// 文件名见 <see cref="LiveEffectFiles"/>：内容的哈希含视频的大小和修改时间、算法版本，小视频还含套的编辑。
/// 同一个视频同一个效果只留最新的一个（做新的时删旧的）。照片删掉、移进私密相册时按视频路径删（<see cref="Forget"/>）；
/// 「清除缩略图缓存」整个清掉（<see cref="Clear"/>）。
/// </para>
/// 做的时候一次只做一个（显卡解码、编码都重）；同一个文件同时有几处要（缩略图、大图），只做一次，大家等同一个结果。
/// 做不出来（视频读不了）返回 null，这次运行里不再试。
/// </summary>
public static class LiveEffectCache
{
    /// <summary>导出为视频时重复到大约这么长（docs/design/live-effects.md 第 10 节第 5 条）。</summary>
    public const double ExportSec = 6.0;

    public static string Folder { get; } = Path.Combine(App.GetDataDirectory(), "live-effects");

    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, Lazy<Task<string?>>> s_building = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, LiveAnalysis> s_analysis = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> s_failed = new(StringComparer.OrdinalIgnoreCase);
    private static CanvasDevice? s_device;

    /// <summary>最近一次做的花了多久（量速度用）。</summary>
    public static string LastTiming { get; private set; } = "";

    // ---------------- 分析 ----------------

    /// <summary>对齐、循环点（编辑器要写「首尾接不太上」「这张对不齐」「视频太短」时用）。读不了返回 null。</summary>
    public static async Task<LiveAnalysis?> AnalyzeAsync(string videoPath, CancellationToken ct)
    {
        if (ContentKey(videoPath) is not { } key) return null;
        if (s_analysis.TryGetValue(key, out var cached)) return cached;
        if (s_failed.ContainsKey(key)) return null;
        await s_gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => AnalyzeLocked(videoPath, key, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(key, L("实况效果：分析"), ex);
            return null;
        }
        finally { s_gate.Release(); }
    }

    /// <summary>已经拿着 <see cref="s_gate"/>。</summary>
    private static LiveAnalysis AnalyzeLocked(string videoPath, string key, CancellationToken ct)
    {
        if (s_analysis.TryGetValue(key, out var cached)) return cached;
        var a = WithDevice(device => LiveEffectRenderer.Analyze(device, videoPath, ct));
        if (s_analysis.Count > 64) s_analysis.Clear();
        s_analysis[key] = a;
        return a;
    }

    // ---------------- 长曝光 ----------------

    /// <summary>长曝光的图（PNG，视频的显示尺寸，没套编辑）。没有就做；做不出来返回 null（调用方显示原照片）。</summary>
    public static Task<string?> LongExposureAsync(string videoPath, CancellationToken ct)
    {
        if (ContentKey(videoPath) is not { } key || PathOf(videoPath, LiveEffect.LongExposure, new EditRecipe()) is not { } path)
            return Task.FromResult<string?>(null);
        return GetOrBuildAsync(path, ct, () => BuildLongExposure(videoPath, key, path));
    }

    private static async Task<string?> BuildLongExposure(string videoPath, string key, string path)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var a = AnalyzeLocked(videoPath, key, CancellationToken.None);
        if (!a.IsAvailable(LiveEffect.LongExposure)) return null;
        string partial = path + ".partial";
        try
        {
            await WithDevice(async device =>
            {
                var (pixels, w, h) = LiveEffectRenderer.RenderLongExposure(device, videoPath, a, CancellationToken.None);
                using var bmp = CanvasBitmap.CreateFromBytes(device, pixels, w, h, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Ignore);
                await bmp.SaveAsync(partial, CanvasBitmapFileFormat.Png).AsTask();
                return 0;
            }).ConfigureAwait(false);
            DeleteOthers(videoPath, LiveEffect.LongExposure, keep: path);
            File.Move(partial, path, overwrite: true);
        }
        finally { TryDelete(partial); }
        LastTiming = L($"长曝光 {a.FrameCount} 帧 {a.Width}×{a.Height}：{watch.ElapsedMilliseconds} ms");
        return path;
    }

    // ---------------- 循环、来回 ----------------

    /// <summary>已经做好的小视频（不做）：没有返回 null。</summary>
    public static string? CachedClip(string videoPath, EditRecipe recipe)
    {
        if (PathOf(videoPath, recipe.LiveEffect, recipe) is not { } path || !path.EndsWith(".mp4", StringComparison.Ordinal)) return null;
        return File.Exists(path) ? path : null;
    }

    /// <summary>循环 / 来回的小视频（一遍，套了编辑）。没有就做；这个效果做不了、视频读不了返回 null。</summary>
    public static Task<string?> ClipAsync(string videoPath, EditRecipe recipe, CancellationToken ct)
    {
        var effect = recipe.LiveEffect;
        if (effect is not (LiveEffect.Loop or LiveEffect.Bounce) || PathOf(videoPath, effect, recipe) is not { } path)
            return Task.FromResult<string?>(null);
        return GetOrBuildAsync(path, ct, async () =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var a = AnalyzeLocked(videoPath, ContentKey(videoPath)!, CancellationToken.None);
            if (!a.IsAvailable(effect)) return null;
            await WithDevice(async device =>
            {
                await LiveEffectRenderer.EncodeAsync(device, videoPath, a, effect, recipe, path, repeat: 1, null, CancellationToken.None).ConfigureAwait(false);
                return 0;
            }).ConfigureAwait(false);
            DeleteOthers(videoPath, effect, keep: path);
            LastTiming = L($"{LiveEffects.Name(effect)} {a.FrameCount} 帧 {a.Width}×{a.Height}：{watch.ElapsedMilliseconds} ms");
            return path;
        });
    }

    /// <summary>
    /// 导出为视频（docs/design/live-effects.md 第 10 节第 5 条）：MP4、无声，一遍重复到大约 <see cref="ExportSec"/> 秒，大小和视频一样（再按裁剪）。
    /// 这个效果做不了、视频读不了抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    public static async Task ExportVideoAsync(string videoPath, EditRecipe recipe, string outputPath, IProgress<double>? progress, CancellationToken ct)
    {
        var effect = recipe.LiveEffect;
        if (effect is not (LiveEffect.Loop or LiveEffect.Bounce)) throw new ArgumentException(L("仅「循环」和「来回」效果可导出为视频"), nameof(recipe));
        await s_gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                var key = ContentKey(videoPath) ?? throw new InvalidOperationException(L("未找到实况视频"));
                var a = AnalyzeLocked(videoPath, key, ct);
                if (!a.IsAvailable(effect)) throw new InvalidOperationException(L("视频过短，无法应用此效果"));
                int repeat = a.RepeatFor(effect, ExportSec);
                await WithDevice(async device =>
                {
                    await LiveEffectRenderer.EncodeAsync(device, videoPath, a, effect, recipe, outputPath, repeat, progress, ct).ConfigureAwait(false);
                    return 0;
                }).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        finally { s_gate.Release(); }
    }

    /// <summary>这个效果的缓存文件（在不在都给路径）；视频不在、实况（原样）返回 null。</summary>
    private static string? PathOf(string videoPath, LiveEffect effect, EditRecipe recipe)
    {
        try
        {
            var fi = new FileInfo(videoPath);
            if (!fi.Exists) return null;
            return LiveEffectFiles.NameFor(videoPath, fi.Length, fi.LastWriteTimeUtc.Ticks, effect, recipe) is { } name
                ? Path.Combine(Folder, name) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    // ---------------- 清理 ----------------

    /// <summary>照片彻底删掉、移进私密相册：这个视频的效果文件都删掉（私密相册的东西不能在外面留副本）。</summary>
    public static void Forget(string? videoPath)
    {
        if (string.IsNullOrEmpty(videoPath) || !Directory.Exists(Folder)) return;
        foreach (var f in Directory.EnumerateFiles(Folder, LiveEffectFiles.AllOf(videoPath) + "*")) TryDelete(f);
        if (ContentKey(videoPath) is { } key) s_analysis.TryRemove(key, out _);
    }

    /// <summary>「清除缩略图缓存」：整个文件夹清掉，用到时再做。</summary>
    public static void Clear()
    {
        s_analysis.Clear();
        s_failed.Clear();
        if (!Directory.Exists(Folder)) return;
        foreach (var f in Directory.EnumerateFiles(Folder)) TryDelete(f);
    }

    /// <summary>缓存有多大（字节）。</summary>
    public static long Measure()
    {
        if (!Directory.Exists(Folder)) return 0;
        return Directory.EnumerateFiles(Folder).Sum(f => { try { return new FileInfo(f).Length; } catch (IOException) { return 0L; } });
    }

    // ---------------- 内部 ----------------

    private static async Task<string?> GetOrBuildAsync(string path, CancellationToken ct, Func<Task<string?>> build)
    {
        if (File.Exists(path)) return path;
        if (s_failed.ContainsKey(path)) return null;
        var lazy = s_building.GetOrAdd(path, p => new Lazy<Task<string?>>(() => Task.Run(async () =>
        {
            // 大家等同一个结果：一个调用方取消了，别的还要，所以做的时候不取消
            await s_gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (File.Exists(p)) return p;
                Directory.CreateDirectory(Folder);
                return await build().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(p, L("实况效果：") + Path.GetFileName(p), ex);
                return null;
            }
            finally
            {
                s_gate.Release();
                s_building.TryRemove(p, out _);
            }
        })));
        return await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
    }

    private static T WithDevice<T>(Func<CanvasDevice, T> work)
    {
        for (int attempt = 0; ; attempt++)
        {
            s_device ??= new CanvasDevice();
            try { return work(s_device); }
            catch (Exception ex) when (attempt == 0 && s_device.IsDeviceLost(ex.HResult))
            {
                // 显卡驱动重置、睡眠唤醒：换一个设备再来一次
                s_device.Dispose();
                s_device = null;
            }
        }
    }

    private static async Task<T> WithDevice<T>(Func<CanvasDevice, Task<T>> work)
    {
        for (int attempt = 0; ; attempt++)
        {
            s_device ??= new CanvasDevice();
            try { return await work(s_device).ConfigureAwait(false); }
            catch (Exception ex) when (attempt == 0 && s_device.IsDeviceLost(ex.HResult))
            {
                s_device.Dispose();
                s_device = null;
            }
        }
    }

    private static void Fail(string key, string what, Exception ex)
    {
        if (s_failed.TryAdd(key, true)) App.LogCrash(what, ex);
    }

    /// <summary>视频的大小 + 修改时间 + 算法版本；文件不在返回 null。</summary>
    private static string? ContentKey(string videoPath)
    {
        try
        {
            var fi = new FileInfo(videoPath);
            return fi.Exists ? $"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|v{LiveEffectFiles.AlgorithmVersion}" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static void DeleteOthers(string videoPath, LiveEffect effect, string keep)
    {
        foreach (var f in Directory.EnumerateFiles(Folder, LiveEffectFiles.SameEffect(videoPath, effect) + "*"))
            if (!string.Equals(f, keep, StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)) TryDelete(f);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }
}
