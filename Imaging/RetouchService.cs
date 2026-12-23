using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;
using Windows.Graphics.Imaging;

namespace SmartPhoto.Imaging;

/// <summary>
/// 应用这边的去污点 / 去路人（docs/design/retouch.md 第 4.2、5 节）：
///   · 缓存 <c>LocalState\retouch</c>、模型 <c>LocalState\retouch-models</c>；
///   · 模型用到时才加载，闲 3 分钟卸掉（LaMa 加载后占几百 MB 显存）；跑出错退回 CPU 再试，还不行这次就用自带的补法；
///   · <see cref="ApplyAsync"/>：解码出来的原图（任意尺寸）贴上补丁；缓存不全时在工作尺寸上补完再贴。
/// 缩略图、大图、导出、编辑器预览都走这里，同一张照片同一时间只补一次（按照片键加锁）。
/// </summary>
internal static class RetouchService
{
    private static readonly string Root = App.GetDataDirectory();

    public static string ModelDirectory { get; } = Path.Combine(Root, "retouch-models");
    public static RetouchCache Cache { get; } = new(Path.Combine(Root, "retouch"));
    private static readonly RetouchRenderer Renderer = new(Cache);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();
    private static readonly object ModelLock = new();
    private static LamaInpaintModel? _model;
    private static bool _modelBroken;
    private static int? _installedVersion;
    private static Timer? _idleTimer;
    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(3);

    /// <summary>修补模型装好了没有（读清单，结果记住；下载 / 导入 / 删除后调 <see cref="RefreshModel"/>）。</summary>
    public static bool ModelInstalled
    {
        get
        {
            _installedVersion ??= RetouchModelPackage.TryReadVersion(ModelDirectory) ?? 0;
            return _installedVersion > 0 && !_modelBroken;
        }
    }

    /// <summary>模型状态变了（下载完、删了、跑出错）：编辑器重画。</summary>
    public static event Action? ModelChanged;

    /// <summary>模型包变了以后调：卸掉已加载的，重读清单。</summary>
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

    /// <summary>照片键：路径、大小、修改时间。文件读不了时为 null（这时不补，显示原图）。</summary>
    public static string? SourceKeyOf(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return RetouchCache.SourceKey(fi.FullName, fi.Length, fi.LastWriteTimeUtc.Ticks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>删掉一张照片的所有补丁（还原编辑、删照片时）。</summary>
    public static void ForgetPhoto(string path)
    {
        if (SourceKeyOf(path) is { } key) _ = Task.Run(() => Cache.DeleteSource(key));
    }

    /// <summary>启动时：删掉 90 天没用过的补丁和留下的临时文件。</summary>
    public static void CleanupSoon() => _ = Task.Run(() =>
    {
        try { Cache.Cleanup(TimeSpan.FromDays(90), DateTime.UtcNow); }
        catch (Exception e) { App.LogCrash("修补缓存清理", e); }
    });

    /// <summary>
    /// 把修补贴到解码好的原图 <paramref name="decoded"/>（转正后的原图按比例缩小，Bgra8）上，返回新位图（原来的调用方自己释放）。
    /// <paramref name="ow"/> × <paramref name="oh"/> 是原图（转正后）的尺寸，<paramref name="decode"/> 按比例解码原图（缓存不全时解工作尺寸用）。
    /// 照片读不了时原样返回 <paramref name="decoded"/>。
    /// </summary>
    public static async Task<SoftwareBitmap> ApplyAsync(SoftwareBitmap decoded, uint ow, uint oh,
        Func<double, Task<SoftwareBitmap>> decode, string path, RetouchSettings retouch, CancellationToken ct)
    {
        if (retouch.IsIdentity || SourceKeyOf(path) is not { } key) return decoded;
        var (ww, wh) = RetouchRenderer.WorkSize((int)ow, (int)oh);
        var target = ToImage(decoded);
        bool model = ModelInstalled;

        var r = await Task.Run(() => Renderer.ApplyCached(target, retouch, key, ww, wh, model), ct).ConfigureAwait(false);
        if (r.Complete) return ToBitmap(target);

        var gate = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 别的线程可能刚补完
            target = ToImage(decoded);
            model = ModelInstalled;
            r = await Task.Run(() => Renderer.ApplyCached(target, retouch, key, ww, wh, model), ct).ConfigureAwait(false);
            if (r.Complete) return ToBitmap(target);

            BgraImage work;
            if (decoded.PixelWidth == ww && decoded.PixelHeight == wh) work = ToImage(decoded);
            else
            {
                using var big = await decode((double)ww / ow).ConfigureAwait(false);
                work = ToImage(big);
            }
            ct.ThrowIfCancellationRequested();
            if (work.Width != ww || work.Height != wh)
            {
                // 解码取整和预想的不一样（不该发生）：就在解出来的尺寸上补，不进 ApplyCached
                await RenderWorkAsync(work, retouch, key, ct).ConfigureAwait(false);
                return work.Width == decoded.PixelWidth && work.Height == decoded.PixelHeight ? ToBitmap(work) : decoded;
            }
            await RenderWorkAsync(work, retouch, key, ct).ConfigureAwait(false);
            if (decoded.PixelWidth == ww && decoded.PixelHeight == wh) return ToBitmap(work);

            target = ToImage(decoded);
            model = ModelInstalled;
            await Task.Run(() => Renderer.ApplyCached(target, retouch, key, ww, wh, model), ct).ConfigureAwait(false);
            return ToBitmap(target);
        }
        finally
        {
            gate.Release();
        }
    }

    private static Task RenderWorkAsync(BgraImage work, RetouchSettings retouch, string key, CancellationToken ct) => Task.Run(() =>
    {
        var model = GetModel();
        try
        {
            Renderer.Render(work, retouch, key, model, ct);
        }
        catch (RetouchModelUnavailableException e)
        {
            // CPU 也跑不了：这次会话里不用模型了，模型的笔用自带的补（第 7 节）
            App.LogCrash("修补模型", e);
            _modelBroken = true;
            UnloadModel();
            ModelChanged?.Invoke();
            Renderer.Render(work, retouch, key, null, ct);
        }
        finally
        {
            TouchIdle();
        }
    }, ct);

    /// <summary>加载好的模型（包了一层：显卡上跑出错就换 CPU 再试）；没有模型为 null。</summary>
    private static IInpaintModel? GetModel()
    {
        if (!ModelInstalled) return null;
        lock (ModelLock)
        {
            if (_model is null)
            {
                try { _model = LamaInpaintModel.Load(ModelDirectory); }
                catch (Exception e) when (e is RetouchModelUnavailableException or IOException or UnauthorizedAccessException)
                {
                    App.LogCrash("修补模型加载", e);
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

    /// <summary>显卡上跑出错（驱动重置、显存不够）：换成 CPU 的模型再跑一次；CPU 也不行就抛 <see cref="RetouchModelUnavailableException"/>。</summary>
    private sealed class FallbackModel : IInpaintModel
    {
        public int Size => LamaInpaintModel.ModelSize;

        public byte[] Inpaint(byte[] rgb, byte[] mask)
        {
            LamaInpaintModel m;
            lock (ModelLock) m = _model ?? (_model = LamaInpaintModel.Load(ModelDirectory));
            try { return m.Inpaint(rgb, mask); }
            catch (Exception e) when (e is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or OutOfMemoryException
                                          && m.Device == InferenceDevice.DirectML)
            {
                App.LogCrash("修补模型（显卡）", e);
                lock (ModelLock)
                {
                    if (ReferenceEquals(_model, m)) { _model = null; m.Dispose(); }
                    try { m = _model ??= LamaInpaintModel.Load(ModelDirectory, preferGpu: false); }
                    catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException)
                    {
                        throw new RetouchModelUnavailableException(e2.Message, e2);
                    }
                }
                try { return m.Inpaint(rgb, mask); }
                catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException e3) { throw new RetouchModelUnavailableException(e3.Message, e3); }
            }
            catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException e) { throw new RetouchModelUnavailableException(e.Message, e); }
        }
    }

    public static BgraImage ToImage(SoftwareBitmap bmp)
    {
        SoftwareBitmap? converted = null;
        if (bmp.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
            bmp = converted = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        try
        {
            var px = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
            bmp.CopyToBuffer(px.AsBuffer());
            return new BgraImage(px, bmp.PixelWidth, bmp.PixelHeight);
        }
        finally { converted?.Dispose(); }
    }

    public static SoftwareBitmap ToBitmap(BgraImage img) =>
        SoftwareBitmap.CreateCopyFromBuffer(img.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8, img.Width, img.Height, BitmapAlphaMode.Premultiplied);
}
