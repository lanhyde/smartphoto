using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;

namespace SmartPhoto.Core.Colorizing;

/// <summary>
/// 模型猜出来的颜色的缓存（docs/design/colorize.md 第 5.2 节）：<c>LocalState\colorize\&lt;照片键&gt;-&lt;颜色键&gt;.cab</c>。
///   · 照片键：和修补一样（<see cref="RetouchCache.SourceKey"/>：路径、大小、修改时间）。
///   · 颜色键：照片键、修补到哪一笔（模型看的是修补过的图）、用的模型和它的版本。样子、强度不进键：换样子不重跑模型。
/// 只是缓存：删了能重算。
/// </summary>
public sealed class ColorizeCache(string directory)
{
    public const string Extension = ".cab";

    public string Directory { get; } = directory;

    /// <summary>修补的状态：没修补是「-」，否则是最后一笔的笔画键（含前面所有笔画和实际用的补法）。</summary>
    public static string RetouchStateKey(string sourceKey, int workW, int workH, RetouchSettings retouch, bool retouchModelAvailable)
    {
        var strokes = retouch.Strokes;
        if (strokes.Count == 0) return "-";
        return RetouchCache.StrokeKey(sourceKey, workW, workH, strokes, RetouchRenderer.UsedModel(strokes, retouchModelAvailable), strokes.Count - 1);
    }

    public static string MapKey(string sourceKey, string retouchStateKey, ColorizeSettings settings) =>
        Hash($"{sourceKey}|{retouchStateKey}|{settings.Model}|{settings.V.ToString(CultureInfo.InvariantCulture)}");

    private string PathOf(string sourceKey, string mapKey) => Path.Combine(Directory, $"{sourceKey}-{mapKey}{Extension}");

    /// <summary>读颜色图；没有或坏了返回 null。读到时更新修改时间（清理按它算）。</summary>
    public ColorMap? TryLoad(string sourceKey, string mapKey)
    {
        var path = PathOf(sourceKey, mapKey);
        try
        {
            if (!File.Exists(path)) return null;
            ColorMap? map;
            using (var f = File.OpenRead(path)) map = ColorMap.Read(f);
            if (map is null) { File.Delete(path); return null; }
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return map;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>存颜色图（先写临时文件再换上去）。存不了就算了，下次重算。</summary>
    public void Save(string sourceKey, string mapKey, ColorMap map)
    {
        var path = PathOf(sourceKey, mapKey);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            using (var f = File.Create(tmp)) map.Write(f);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>删掉一张照片的所有颜色图（照片删掉、编辑还原时）。</summary>
    public int DeleteSource(string sourceKey) => DeleteWhere(f => Path.GetFileName(f).StartsWith(sourceKey + "-", StringComparison.Ordinal));

    /// <summary>删掉超过 <paramref name="maxAge"/> 没用过的颜色图和留下的临时文件（启动时）。</summary>
    public int Cleanup(TimeSpan maxAge, DateTime utcNow) => DeleteWhere(f =>
        f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && utcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromHours(1) ||
        f.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) && utcNow - File.GetLastWriteTimeUtc(f) > maxAge);

    private int DeleteWhere(Func<string, bool> match)
    {
        if (!System.IO.Directory.Exists(Directory)) return 0;
        int n = 0;
        foreach (var f in System.IO.Directory.EnumerateFiles(Directory))
        {
            try
            {
                if (!match(f)) continue;
                File.Delete(f);
                n++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return n;
    }

    private static string Hash(string s)
    {
        Span<byte> h = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(s), h);
        return Convert.ToHexStringLower(h[..8]);
    }
}

/// <summary>上色的结果：上了没有；没上的原因是这台电脑没有模型（编辑器提示下载，第 5.2 节）。</summary>
public readonly record struct ColorizeResult(bool Applied, bool ModelMissing);

/// <summary>
/// 按配方上色（docs/design/colorize.md 第 5.2、5.3 节）：颜色图有缓存用缓存，没有就用模型算出来存起来；
/// 这台电脑没有模型时不上色（显示黑白），不改配方。
/// </summary>
public sealed class ColorizeRenderer(ColorizeCache? cache)
{
    /// <summary>只用缓存：有颜色图就上到 <paramref name="target"/>（任意尺寸）上。</summary>
    public ColorizeResult ApplyCached(BgraImage target, ColorizeSettings settings, string sourceKey, string retouchStateKey)
    {
        if (settings.IsIdentity) return new(false, false);
        var map = cache?.TryLoad(sourceKey, ColorizeCache.MapKey(sourceKey, retouchStateKey, settings));
        if (map is null) return new(false, false);
        ColorizeEngine.Apply(target, map, settings);
        return new(true, false);
    }

    /// <summary>
    /// 颜色图：缓存里有就用；没有就在 <paramref name="work"/>（修补之后的工作图）上用 <paramref name="model"/> 算，存进缓存。
    /// 都没有（没缓存、没模型）返回 null。
    /// </summary>
    public ColorMap? GetMap(BgraImage work, ColorizeSettings settings, string sourceKey, string retouchStateKey, IColorizeModel? model,
        CancellationToken ct = default)
    {
        if (settings.IsIdentity) return null;
        var key = ColorizeCache.MapKey(sourceKey, retouchStateKey, settings);
        var map = cache?.TryLoad(sourceKey, key);
        if (map is not null) return map;
        if (model is null) return null;
        ct.ThrowIfCancellationRequested();
        map = ColorizeEngine.Predict(work, model);
        cache?.Save(sourceKey, key, map);
        return map;
    }

    /// <summary>在 <paramref name="target"/> 上按配方上色（<paramref name="work"/> 是算颜色图用的工作图，可以就是 target）。</summary>
    public ColorizeResult Render(BgraImage target, BgraImage work, ColorizeSettings settings, string sourceKey, string retouchStateKey,
        IColorizeModel? model, CancellationToken ct = default)
    {
        if (settings.IsIdentity) return new(false, false);
        var map = GetMap(work, settings, sourceKey, retouchStateKey, model, ct);
        if (map is null) return new(false, true);
        ColorizeEngine.Apply(target, map, settings);
        return new(true, false);
    }
}
