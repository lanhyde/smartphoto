using System.Security.Cryptography;
using System.Text;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Retouching;

/// <summary>
/// 补出来的画面的缓存（docs/design/retouch.md 第 4.2 节）：<c>LocalState\retouch\&lt;照片键&gt;-&lt;笔画键&gt;.rtp</c>，每笔一个文件。
///   · 照片键：路径（不分大小写）、大小、修改时间；照片换了键就变。
///   · 笔画键：照片键、算补丁时用的图的尺寸、这一笔和它前面所有笔画（含实际用的补法）；前面的笔变了，后面的自然换键重算。
/// 只是缓存：删了能重算。
/// </summary>
public sealed class RetouchCache(string directory)
{
    public const string Extension = ".rtp";

    public string Directory { get; } = directory;

    /// <summary>用模型补的笔在键里的标记；模型那条路的结果变了（2026-12-08 加了细化）就换一个，旧补丁自然不再命中、按清理规则删掉。</summary>
    private const string ModelTag = "m2";

    public static string SourceKey(string path, long fileSize, long mtimeTicks) =>
        Hash($"{path.ToUpperInvariant()}|{fileSize}|{mtimeTicks}");

    /// <summary>第 <paramref name="index"/> 笔（从 0 数）的键。<paramref name="usedModel"/>[i] = 第 i 笔实际用模型补。</summary>
    public static string StrokeKey(string sourceKey, int workW, int workH, IReadOnlyList<RetouchStroke> strokes,
        IReadOnlyList<bool> usedModel, int index)
    {
        var sb = new StringBuilder();
        sb.Append(sourceKey).Append('|').Append(workW).Append('x').Append(workH);
        for (int i = 0; i <= index; i++)
        {
            var s = strokes[i];
            sb.Append('|').Append(usedModel[i] ? ModelTag : "c").Append(s.Radius.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            if (s.Fill) sb.Append('f');
            foreach (var p in s.Points) sb.Append(',').Append(p.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        }
        return Hash(sb.ToString());
    }

    private string PathOf(string sourceKey, string strokeKey) => Path.Combine(Directory, $"{sourceKey}-{strokeKey}{Extension}");

    /// <summary>读一笔的补丁；没有或坏了返回 null。读到时更新修改时间（清理按它算）。</summary>
    public RetouchPatch? TryLoad(string sourceKey, string strokeKey)
    {
        var path = PathOf(sourceKey, strokeKey);
        try
        {
            if (!File.Exists(path)) return null;
            RetouchPatch? patch;
            using (var f = File.OpenRead(path)) patch = RetouchPatch.Read(f);
            if (patch is null) { File.Delete(path); return null; }
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return patch;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>存一笔的补丁（先写临时文件再换上去）。存不了（磁盘满、没权限）就算了，下次重算。</summary>
    public void Save(string sourceKey, string strokeKey, RetouchPatch patch)
    {
        var path = PathOf(sourceKey, strokeKey);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            using (var f = File.Create(tmp)) patch.Write(f);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>删掉一张照片的所有补丁（照片删掉、编辑还原时）。</summary>
    public int DeleteSource(string sourceKey) => DeleteWhere(f => Path.GetFileName(f).StartsWith(sourceKey + "-", StringComparison.Ordinal));

    /// <summary>删掉超过 <paramref name="maxAge"/> 没用过的补丁和留下的临时文件（启动时）。</summary>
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

/// <summary>贴了几笔、一共几笔；有没有「模型补的笔、但现在没有模型、用自带的补了」的（编辑器提示下载）。</summary>
public readonly record struct RetouchResult(int Applied, int Total, bool ModelStrokesWithoutModel)
{
    public bool Complete => Applied == Total;
}

/// <summary>
/// 按配方一笔笔补（docs/design/retouch.md 第 4.2 节）。补丁在「工作尺寸」的图上算（原图，太大时缩到 5000 万像素以内），
/// 存进缓存；显示时贴到任意尺寸的图上（缩略图、大图按比例缩放）。
/// </summary>
public sealed class RetouchRenderer(RetouchCache? cache)
{
    /// <summary>算补丁的图最多多少像素（1 亿像素的全景图先缩小，第 7 节）。</summary>
    public const long MaxWorkPixels = 50_000_000;

    /// <summary>原图 fullW × fullH 时算补丁用的尺寸。</summary>
    public static (int Width, int Height) WorkSize(int fullW, int fullH)
    {
        double px = (double)fullW * fullH;
        if (px <= MaxWorkPixels) return (fullW, fullH);
        double k = Math.Sqrt(MaxWorkPixels / px);
        return (Math.Max(1, (int)Math.Round(fullW * k)), Math.Max(1, (int)Math.Round(fullH * k)));
    }

    /// <summary>每一笔实际用不用模型：这一笔是模型补的、而且现在有模型。</summary>
    public static bool[] UsedModel(IReadOnlyList<RetouchStroke> strokes, bool modelAvailable) =>
        strokes.Select(s => s.IsModel && modelAvailable).ToArray();

    /// <summary>
    /// 只用缓存：把缓存里有的补丁按顺序贴到 <paramref name="target"/>（任意尺寸）上，遇到第一笔没缓存的就停（后面的依赖它）。
    /// </summary>
    public RetouchResult ApplyCached(BgraImage target, RetouchSettings retouch, string sourceKey, int workW, int workH, bool modelAvailable)
    {
        var strokes = retouch.Strokes;
        var used = UsedModel(strokes, modelAvailable);
        bool fallback = strokes.Any(s => s.IsModel) && !modelAvailable;
        if (cache is null) return new(0, strokes.Count, fallback);
        for (int i = 0; i < strokes.Count; i++)
        {
            var patch = cache.TryLoad(sourceKey, RetouchCache.StrokeKey(sourceKey, workW, workH, strokes, used, i));
            if (patch is null) return new(i, strokes.Count, fallback);
            patch.ApplyTo(target);
        }
        return new(strokes.Count, strokes.Count, fallback);
    }

    /// <summary>
    /// 在工作尺寸的图 <paramref name="work"/> 上一笔笔补（直接改它）：有缓存用缓存，没有就算出来存进缓存。
    /// <paramref name="model"/> 为 null = 没有模型，模型补的笔也用自带的补。
    /// </summary>
    public RetouchResult Render(BgraImage work, RetouchSettings retouch, string sourceKey, IInpaintModel? model, CancellationToken ct = default)
    {
        var strokes = retouch.Strokes;
        var used = UsedModel(strokes, model is not null);
        bool fallback = strokes.Any(s => s.IsModel) && model is null;
        for (int i = 0; i < strokes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var key = RetouchCache.StrokeKey(sourceKey, work.Width, work.Height, strokes, used, i);
            var patch = cache?.TryLoad(sourceKey, key);
            if (patch is null)
            {
                patch = used[i] ? RetouchEngine.Model(work, strokes[i], model!, ct) : RetouchEngine.Classic(work, strokes[i]);
                cache?.Save(sourceKey, key, patch);
            }
            patch.ApplyTo(work);
        }
        return new(strokes.Count, strokes.Count, fallback);
    }
}
