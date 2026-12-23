using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;

namespace SmartPhoto.Imaging;

/// <summary>
/// 应用这边的抠出主体（docs/design/subject-cutout.md 第 7、8 节）：
///   · 模型 <c>LocalState\cutout-models</c>（下载），找东西用应用自带的 YOLOX；用到时才加载，闲 3 分钟卸掉；显卡出错换 CPU 再试；
///   · 缓存 <c>LocalState\cutout</c>：找到的主体（分析图上的），同一张照片、同样的编辑第二次马上出来；
///   · <see cref="OpenAsync"/> 拿编辑后的样子（和大图看到的一样）找主体，返回 <see cref="CutoutSession"/>，再按选中的主体出图。
/// </summary>
internal static class CutoutService
{
    /// <summary>找主体用的分析图长边。BiRefNet 只看 1024，框裁出来跑时 2048 的细节还用得上。</summary>
    public const int AnalysisSide = 2048;

    private static readonly string Root = App.GetDataDirectory();
    public static string ModelDirectory { get; } = Path.Combine(Root, "cutout-models");
    public static CutoutCache Cache { get; } = new(Path.Combine(Root, "cutout"));
    private static readonly string FaceModelDirectory = Path.Combine(AppContext.BaseDirectory, "Assets", "models");

    private static readonly object ModelLock = new();
    private static CutoutModels? _models;
    private static bool _modelBroken;
    private static int? _installedVersion;
    private static Timer? _idleTimer;
    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(3);

    /// <summary>抠图模型装好了没有（读清单，结果记住；下载 / 导入 / 删除后调 <see cref="RefreshModel"/>）。</summary>
    public static bool ModelInstalled
    {
        get
        {
            _installedVersion ??= CutoutModelPackage.TryReadVersion(ModelDirectory) ?? 0;
            return _installedVersion > 0 && !_modelBroken;
        }
    }

    /// <summary>模型已经加载着（不用再等加载）。</summary>
    public static bool IsLoaded { get { lock (ModelLock) return _models is not null; } }

    /// <summary>模型状态变了（下载完、删了、加载不了）。</summary>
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
            _models?.Dispose();
            _models = null;
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    /// <summary>删掉一张照片的缓存（删照片、移进私密相册）。</summary>
    public static void ForgetPhoto(string path) => _ = Task.Run(() => Cache.Forget(path));

    /// <summary>启动时：缓存超过 500 MB 删最久没用的。</summary>
    public static void TrimSoon() => _ = Task.Run(() =>
    {
        try { Cache.Trim(); }
        catch (Exception e) { App.LogCrash("抠图缓存清理", e); }
    });

    /// <summary>
    /// 找主体：渲染编辑后的样子（原尺寸，总像素不超过 <see cref="PhotoDecode.FullMaxPixels"/>），缓存里有就直接用，
    /// 没有就跑模型（显卡上每个框都抠，CPU 上只跑整张那遍）。没装模型、模型坏了抛 <see cref="CutoutModelUnavailableException"/>。
    /// </summary>
    /// <param name="liveVideo">配方用到实况视频（长曝光、视频帧）时找视频（在后台线程上调用）；可以为 null。</param>
    public static async Task<CutoutSession> OpenAsync(string path, EditRecipe? recipe, Func<string?>? liveVideo, CancellationToken ct)
    {
        if (!ModelInstalled) throw new CutoutModelUnavailableException(L("尚未下载主体提取模型"));
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException(L("照片已不存在"), path);
        var (bmp, _, _) = await PhotoDecode.ToFitAsync(path, recipe, liveVideo, double.MaxValue, double.MaxValue, PhotoDecode.FullMaxPixels, ct)
            .ConfigureAwait(false);
        BgraImage full;
        using (bmp) full = Unpremultiply(RetouchService.ToImage(bmp));
        ct.ThrowIfCancellationRequested();

        return await Task.Run(() =>
        {
            var work = Downscale(full, AnalysisSide);
            string pathKey = CutoutCache.PathKey(fi.FullName);
            string json = recipe is null || recipe.IsIdentity ? "" : EditRecipeJson.Serialize(recipe);
            string contentKey = CutoutCache.ContentKey(fi.Length, fi.LastWriteTimeUtc.Ticks, json, CutoutModelPackage.Version, AnalysisSide);
            var session = new CutoutSession(fi.FullName, full, work, pathKey, contentKey);
            if (Cache.TryRead(pathKey, contentKey) is { } cached && cached.Width == work.Width && cached.Height == work.Height)
                session.SetFromCache(cached);
            else
                session.Analyze(ct);
            return session;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>加载好的模型（包了一层：显卡上跑出错就换 CPU 再试）。</summary>
    internal static (ISubjectModels Models, bool Gpu) GetModels()
    {
        if (!ModelInstalled) throw new CutoutModelUnavailableException(L("尚未下载主体提取模型"));
        lock (ModelLock)
        {
            if (_models is null)
            {
                try { _models = CutoutModels.Load(ModelDirectory, FaceModelDirectory); }
                catch (Exception e) when (e is CutoutModelUnavailableException or IOException or UnauthorizedAccessException)
                {
                    App.LogCrash("抠图模型加载", e);
                    _modelBroken = true;
                    ModelChanged?.Invoke();
                    throw e as CutoutModelUnavailableException ?? new CutoutModelUnavailableException(e.Message, e);
                }
            }
            return (new FallbackModels(), _models.Device == InferenceDevice.DirectML);
        }
    }

    internal static void TouchIdle()
    {
        lock (ModelLock)
        {
            if (_models is null) return;
            _idleTimer ??= new Timer(_ => UnloadModel());
            _idleTimer.Change(IdleUnload, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>显卡上跑出错（驱动重置、显存不够）：换成 CPU 的模型再跑一次；CPU 也不行就抛 <see cref="CutoutModelUnavailableException"/>。</summary>
    private sealed class FallbackModels : ISubjectModels
    {
        public int MatteSize => CutoutModels.BiRefNetSize;
        public IReadOnlyList<ObjectBox> Detect(BgraImage img) => Run(m => m.Detect(img));
        public float[] Matte(BgraImage img, float x, float y, float w, float h) => Run(m => m.Matte(img, x, y, w, h));

        private static T Run<T>(Func<CutoutModels, T> f)
        {
            CutoutModels m;
            lock (ModelLock) m = _models ?? (_models = CutoutModels.Load(ModelDirectory, FaceModelDirectory));
            try { return f(m); }
            catch (Exception e) when (e is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or OutOfMemoryException && m.Device == InferenceDevice.DirectML)
            {
                App.LogCrash("抠图模型（显卡）", e);
                lock (ModelLock)
                {
                    if (ReferenceEquals(_models, m)) { _models = null; m.Dispose(); }
                    try { m = _models ??= CutoutModels.Load(ModelDirectory, FaceModelDirectory, preferGpu: false); }
                    catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException) { throw new CutoutModelUnavailableException(e2.Message, e2); }
                }
                try { return f(m); }
                catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException e3) { throw new CutoutModelUnavailableException(e3.Message, e3); }
            }
            catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException e) { throw new CutoutModelUnavailableException(e.Message, e); }
        }
    }

    /// <summary>渲染出来是预乘的（照片本身不透明，这里只是保险）：换成直通。</summary>
    private static BgraImage Unpremultiply(BgraImage img)
    {
        var p = img.Pixels;
        for (int i = 3; i < p.Length; i += 4)
        {
            byte a = p[i];
            if (a == 255 || a == 0) continue;
            for (int c = 1; c <= 3; c++) p[i - c] = (byte)Math.Min(255, p[i - c] * 255 / a);
        }
        return img;
    }

    /// <summary>长边缩到 <paramref name="side"/>（本来就小的不动）。</summary>
    internal static BgraImage Downscale(BgraImage img, int side)
    {
        int longSide = Math.Max(img.Width, img.Height);
        if (longSide <= side) return img;
        double s = (double)side / longSide;
        int w = Math.Max(1, (int)Math.Round(img.Width * s)), h = Math.Max(1, (int)Math.Round(img.Height * s));
        return new BgraImage(Resample.Region(img, 0, 0, img.Width, img.Height, w, h), w, h);
    }

    /// <summary>PNG 写到文件（先写临时文件再换名）。</summary>
    public static Task SavePngAsync(CutoutBitmap bitmap, string path, CancellationToken ct = default) => Task.Run(() =>
    {
        var bytes = CutoutEncoding.Png(bitmap);
        ct.ThrowIfCancellationRequested();
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }, ct);

    /// <summary>
    /// 临时 PNG（拷贝、拖出用）：放在临时导出文件夹（私密相册移进照片时按原文件名清掉，一天后自动删），
    /// 文件名 = 原照片名 + 「_主体」。
    /// </summary>
    public static async Task<string> WriteTempPngAsync(byte[] png, string sourcePath, string kind, string? suffix = null)
    {
        var folder = Platform.TempExports.NewFolder(kind);
        var dest = Path.Combine(folder, Path.GetFileNameWithoutExtension(sourcePath) + (suffix ?? L("_主体")) + ".png");
        await File.WriteAllBytesAsync(dest, png);
        return dest;
    }
}

/// <summary>
/// 一张照片的抠图：编辑后的原图、分析图、找到的主体。<see cref="Subjects"/> 的坐标在分析图上（<see cref="AnalysisWidth"/> × <see cref="AnalysisHeight"/>）。
/// 方法都在后台线程上调用；同一时间只做一件事（加锁）。
/// </summary>
internal sealed class CutoutSession
{
    private readonly BgraImage _full, _work;
    private readonly string _pathKey, _contentKey;
    private readonly object _lock = new();
    private SubjectFinder? _finder;

    public string SourcePath { get; }
    public SubjectSet Subjects { get; private set; } = SubjectSet.Empty(1, 1);
    public int FullWidth => _full.Width;
    public int FullHeight => _full.Height;
    public int AnalysisWidth => _work.Width;
    public int AnalysisHeight => _work.Height;

    internal CutoutSession(string sourcePath, BgraImage full, BgraImage work, string pathKey, string contentKey)
    {
        (SourcePath, _full, _work, _pathKey, _contentKey) = (sourcePath, full, work, pathKey, contentKey);
        Subjects = SubjectSet.Empty(work.Width, work.Height);
    }

    internal void SetFromCache(SubjectSet set) => Subjects = set;

    internal void Analyze(CancellationToken ct)
    {
        lock (_lock)
        {
            var (models, gpu) = CutoutService.GetModels();
            try
            {
                _finder = SubjectFinder.Run(models, _work, perBox: gpu, ct);
                Subjects = _finder.Build();
            }
            finally { CutoutService.TouchIdle(); }
            CutoutService.Cache.Write(_pathKey, _contentKey, Subjects);
        }
    }

    /// <summary>
    /// 第 <paramref name="index"/> 个主体还没对着自己的框单独抠过（CPU 上）：抠一遍，重拼主体。
    /// 返回 true 时界面要重读 <see cref="Subjects"/>（补漏的那些可能跟着变）。从缓存读出来的要先重跑检测（显卡上顺便全都抠了）。
    /// </summary>
    public bool Refine(int index, CancellationToken ct)
    {
        lock (_lock)
        {
            if (index < 0 || index >= Subjects.Subjects.Count || Subjects.Subjects[index].Refined || Subjects.Subjects[index].Class < 0) return false;
            var (models, gpu) = CutoutService.GetModels();
            try
            {
                if (_finder is null)
                {
                    _finder = SubjectFinder.Run(models, _work, perBox: gpu, ct);
                    if (gpu) { Subjects = _finder.Build(); CutoutService.Cache.Write(_pathKey, _contentKey, Subjects); return true; }
                    Subjects = _finder.Build();
                }
                // 缓存里的主体和重跑出来的顺序一样（同样的图、同样的模型）
                int box = _finder.BoxIndexOf(index);
                if (box < 0) return false;
                ct.ThrowIfCancellationRequested();
                _finder.Refine(box);
                Subjects = _finder.Build();
            }
            finally { CutoutService.TouchIdle(); }
            CutoutService.Cache.Write(_pathKey, _contentKey, Subjects);
            return true;
        }
    }

    /// <summary>选中的主体（分析图上的下标）抠成图：放大回原图、去背景色、裁范围、4096 以内；<paramref name="sticker"/> 时加白边和阴影。没选东西返回 null。</summary>
    public CutoutBitmap? Cut(IReadOnlyCollection<int> indices, bool sticker)
    {
        SubjectSet set;
        lock (_lock) set = Subjects;
        var (bounds, alpha) = set.Combine(indices);
        if (bounds.IsEmpty) return null;
        var (rect, fullAlpha) = MatteRefiner.Upscale(alpha, bounds, set.Width, set.Height, _full);
        if (rect.IsEmpty) return null;
        var bgra = MatteRefiner.Decontaminate(_full, rect, fullAlpha);
        var c = CutoutImage.Compose(rect, bgra);
        return c is null ? null : sticker ? CutoutImage.Sticker(c) : c;
    }

    /// <summary>修补页点选用：选中的主体的轮廓（0..1 相对坐标，相对这次抠的那张图；修补页对修补前的原图开一个会话）。</summary>
    public List<double[]> Polygons(IReadOnlyCollection<int> indices)
    {
        SubjectSet set;
        lock (_lock) set = Subjects;
        var (bounds, alpha) = set.Combine(indices);
        return bounds.IsEmpty ? [] : SubjectPolygon.FromAlpha(alpha, bounds, set.Width, set.Height);
    }
}
