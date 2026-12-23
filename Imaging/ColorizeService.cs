using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Colorizing;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Imaging;

/// <summary>
/// 应用这边的老照片自动上色（docs/design/colorize.md 第 5、6 节）：
///   · 缓存 <c>LocalState\colorize</c>、模型 <c>LocalState\colorize-models</c>；
///   · 模型用到时才加载，闲 3 分钟卸掉（DDColor-L 加载后占一两 GB 显存）；显卡上跑出错换 CPU 再试，还不行这次不上色；
///   · <see cref="ApplyAsync"/>：修补之后的图（任意尺寸）上色；颜色图缓存里没有时，在够大的图（长边至少 <see cref="MinWorkSide"/>）上算。
/// 缩略图、大图、导出、编辑器预览都走这里，同一张照片同一时间只算一次（按照片键加锁）。
/// </summary>
internal static class ColorizeService
{
    private static readonly string Root = App.GetDataDirectory();

    public static string ModelDirectory { get; } = Path.Combine(Root, "colorize-models");
    public static ColorizeCache Cache { get; } = new(Path.Combine(Root, "colorize"));
    private static readonly ColorizeRenderer Renderer = new(Cache);

    /// <summary>算颜色图的图长边至少多少（模型看 512 × 512；比它大一倍按面积平均，缩略图和大图算出来一样）。</summary>
    public const int MinWorkSide = 1536;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();
    private static readonly object ModelLock = new();
    private static DDColorModel? _model;
    private static bool _modelBroken;
    private static int? _installedVersion;
    private static Timer? _idleTimer;
    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(3);

    /// <summary>上色模型装好了没有（读清单，结果记住；下载 / 导入 / 删除后调 <see cref="RefreshModel"/>）。</summary>
    public static bool ModelInstalled
    {
        get
        {
            _installedVersion ??= ColorizeModelPackage.TryReadVersion(ModelDirectory) ?? 0;
            return _installedVersion > 0 && !_modelBroken;
        }
    }

    /// <summary>模型状态变了（下载完、删了、跑出错）：编辑器重画。</summary>
    public static event Action? ModelChanged;

    public static void RefreshModel()
    {
        UnloadModel();
        _installedVersion = null;
        _modelBroken = false;
        ModelChanged?.Invoke();
    }

    public static void UnloadModel()
    {
        lock (ModelLock)
        {
            _model?.Dispose();
            _model = null;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    /// <summary>删掉一张照片的所有颜色图（去掉上色、删照片时）。</summary>
    public static void ForgetPhoto(string path)
    {
        if (RetouchService.SourceKeyOf(path) is { } key) _ = Task.Run(() => Cache.DeleteSource(key));
    }

    /// <summary>启动时：删掉 90 天没用过的颜色图和留下的临时文件。</summary>
    public static void CleanupSoon() => _ = Task.Run(() =>
    {
        try { Cache.Cleanup(TimeSpan.FromDays(90), DateTime.UtcNow); }
        catch (Exception e) { App.LogCrash("上色缓存清理", e); }
    });

    private static string RetouchStateKey(string key, uint ow, uint oh, RetouchSettings retouch)
    {
        var (ww, wh) = RetouchRenderer.WorkSize((int)ow, (int)oh);
        return ColorizeCache.RetouchStateKey(key, ww, wh, retouch, RetouchService.ModelInstalled);
    }

    /// <summary>这张照片的颜色图在缓存里吗（编辑器用来决定要不要提示下载模型）。</summary>
    public static bool HasCachedMap(string path, uint ow, uint oh, EditRecipe recipe)
    {
        if (recipe.Colorize.IsIdentity || RetouchService.SourceKeyOf(path) is not { } key) return false;
        var mapKey = ColorizeCache.MapKey(key, RetouchStateKey(key, ow, oh, recipe.Retouch), recipe.Colorize);
        return Cache.TryLoad(key, mapKey) is not null;
    }

    /// <summary>
    /// 颜色图：缓存里有就用；没有就解一张够大的图（修补过的）用模型算，存进缓存。没有模型、照片读不了时为 null。
    /// <paramref name="source"/> 是已经修补过的图（够大时直接用它算），<paramref name="decode"/> 按比例解码原图（转正后）。
    /// </summary>
    public static async Task<ColorMap?> GetMapAsync(SoftwareBitmap source, uint ow, uint oh, Func<double, Task<SoftwareBitmap>> decode,
        string path, EditRecipe recipe, CancellationToken ct)
    {
        if (recipe.Colorize.IsIdentity || RetouchService.SourceKeyOf(path) is not { } key) return null;
        var rkey = RetouchStateKey(key, ow, oh, recipe.Retouch);
        var mapKey = ColorizeCache.MapKey(key, rkey, recipe.Colorize);
        var map = await Task.Run(() => Cache.TryLoad(key, mapKey), ct).ConfigureAwait(false);
        if (map is not null || !ModelInstalled) return map;

        var gate = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            map = await Task.Run(() => Cache.TryLoad(key, mapKey), ct).ConfigureAwait(false);   // 别的线程可能刚算完
            if (map is not null) return map;

            BgraImage work;
            int side = Math.Max(source.PixelWidth, source.PixelHeight);
            if (side >= MinWorkSide || side >= Math.Max(ow, oh)) work = RetouchService.ToImage(source);
            else
            {
                double scale = Math.Min(1.0, (double)MinWorkSide / Math.Max(ow, oh));
                using var big = await decode(scale).ConfigureAwait(false);
                using var retouched = recipe.Retouch.IsIdentity ? null
                    : await RetouchService.ApplyAsync(big, ow, oh, decode, path, recipe.Retouch, ct).ConfigureAwait(false);
                work = RetouchService.ToImage(retouched ?? big);
            }
            ct.ThrowIfCancellationRequested();
            return await Task.Run(() => Compute(work, key, rkey, recipe.Colorize, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static ColorMap? Compute(BgraImage work, string key, string rkey, ColorizeSettings settings, CancellationToken ct)
    {
        var model = GetModel();
        if (model is null) return null;
        try
        {
            return Renderer.GetMap(work, settings, key, rkey, model, ct);
        }
        catch (ColorizeModelUnavailableException e)
        {
            // CPU 也跑不了：这次会话里不上色了（第 7 节）
            App.LogCrash("上色模型", e);
            _modelBroken = true;
            UnloadModel();
            ModelChanged?.Invoke();
            return null;
        }
        finally
        {
            TouchIdle();
        }
    }

    /// <summary>
    /// 给修补之后的图 <paramref name="source"/>（转正后的原图按比例缩小，Bgra8）上色，返回新位图（原来的调用方自己释放）。
    /// 没上色（配方没有、照片读不了、没有模型又没缓存）时原样返回 <paramref name="source"/>。
    /// </summary>
    public static async Task<SoftwareBitmap> ApplyAsync(SoftwareBitmap source, uint ow, uint oh, Func<double, Task<SoftwareBitmap>> decode,
        string path, EditRecipe recipe, CancellationToken ct)
    {
        if (recipe.Colorize.IsIdentity) return source;
        var map = await GetMapAsync(source, ow, oh, decode, path, recipe, ct).ConfigureAwait(false);
        if (map is null) return source;
        var img = RetouchService.ToImage(source);
        await Task.Run(() => ColorizeEngine.Apply(img, map, recipe.Colorize), ct).ConfigureAwait(false);
        return RetouchService.ToBitmap(img);
    }

    /// <summary>加载好的模型（包了一层：显卡上跑出错就换 CPU 再试）；没有模型为 null。</summary>
    private static IColorizeModel? GetModel()
    {
        if (!ModelInstalled) return null;
        lock (ModelLock)
        {
            if (_model is null)
            {
                try { _model = DDColorModel.Load(ModelDirectory); }
                catch (Exception e) when (e is ColorizeModelUnavailableException or IOException or UnauthorizedAccessException)
                {
                    App.LogCrash("上色模型加载", e);
                    _modelBroken = true;
                    ModelChanged?.Invoke();
                    return null;
                }
            }
            return new FallbackModel();
        }
    }

    private static void TouchIdle()
    {
        lock (ModelLock)
        {
            if (_model is null) return;
            _idleTimer ??= new Timer(_ => UnloadModel());
            _idleTimer.Change(IdleUnload, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>显卡上跑出错（驱动重置、显存不够）：换成 CPU 的模型再跑一次；CPU 也不行就抛 <see cref="ColorizeModelUnavailableException"/>。</summary>
    private sealed class FallbackModel : IColorizeModel
    {
        public int Size => DDColorModel.ModelSize;

        public ColorMap Predict(float[] grey)
        {
            DDColorModel m;
            lock (ModelLock) m = _model ?? (_model = DDColorModel.Load(ModelDirectory));
            try { return m.Predict(grey); }
            catch (Exception e) when (e is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or OutOfMemoryException
                                          && m.Device == InferenceDevice.DirectML)
            {
                App.LogCrash("上色模型（显卡）", e);
                lock (ModelLock)
                {
                    if (ReferenceEquals(_model, m)) { _model = null; m.Dispose(); }
                    try { m = _model ??= DDColorModel.Load(ModelDirectory, preferGpu: false); }
                    catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException)
                    {
                        throw new ColorizeModelUnavailableException(e2.Message, e2);
                    }
                }
                try { return m.Predict(grey); }
                catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException e3) { throw new ColorizeModelUnavailableException(e3.Message, e3); }
            }
            catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException e) { throw new ColorizeModelUnavailableException(e.Message, e); }
        }
    }
}
