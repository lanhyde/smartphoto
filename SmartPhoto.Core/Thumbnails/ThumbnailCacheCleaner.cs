namespace SmartPhoto.Core.Thumbnails;

/// <summary>一次缓存清理的结果。</summary>
public sealed record ThumbnailCleanupResult(
    int FilesScanned,
    int FilesDeleted,
    long BytesDeleted,
    int TempFilesDeleted,
    int SkippedRecent,
    TimeSpan Elapsed,
    DateTime FinishedUtc);

/// <summary>
/// 清理缩略图缓存里不会再被命中的文件。缓存文件名是
/// {id}_{版本戳}_[配方哈希_]{尺寸}.jpg（见 <see cref="ThumbnailService.GetCachePath"/>）：
/// 原图大小/修改时间变了、编辑配方变了、照片记录删了（id 以后可能被别的照片重用），
/// 都会换一个新文件名，旧文件留在原地。这里把它们删掉：
///  - 能解析出 id 的 *.jpg，路径不是这张照片现在的缓存路径（或者数据库里没这个 id）→ 删；
///  - *.tmp（生成到一半被打断的残留）→ 删；
///  - 解析不了的文件不动。
/// 和正在生成的缩略图的竞态：
///  - 先列目录、后读数据库。生成新缩略图之前，新的大小/时间/配方总是已经写进数据库了，
///    所以列目录时已经存在的「新」文件，读数据库时一定能对上；列目录之后才写出来的文件根本不在名单上。
///  - 最近 <see cref="MinAge"/> 内写过的文件不删：可能是界面拿着旧的时间线快照（旧的缓存键）刚生成、正在显示的。
///  - tmp 文件只删 <see cref="TempMinAge"/> 以前的：生成中的 tmp 正在写，ProcessAsync 写完就 Move 走。
///  - 缩略图服务里正在排队或正在做的 id 跳过。
/// </summary>
public sealed class ThumbnailCacheCleaner
{
    private static readonly TimeSpan s_pausePoll = TimeSpan.FromSeconds(1);
    private const int YieldEvery = 200;

    private readonly string _cacheDir;
    private readonly Func<ThumbnailKey, string> _getCachePath;
    private readonly Func<IReadOnlyDictionary<long, ThumbnailKey>> _loadKeys;
    private readonly Func<long, bool> _isBusy;

    /// <param name="getCachePath">缓存键 → 现在的缓存文件路径。</param>
    /// <param name="loadKeys">数据库里每条照片记录现在的缓存键。</param>
    /// <param name="isBusy">这个 id 的缩略图正在排队或正在生成。</param>
    public ThumbnailCacheCleaner(string cacheDirectory, Func<ThumbnailKey, string> getCachePath,
        Func<IReadOnlyDictionary<long, ThumbnailKey>> loadKeys, Func<long, bool>? isBusy = null)
    {
        _cacheDir = cacheDirectory;
        _getCachePath = getCachePath;
        _loadKeys = loadKeys;
        _isBusy = isBusy ?? (_ => false);
    }

    /// <summary>比这个新的旧缩略图先不删（下次再删）。</summary>
    public TimeSpan MinAge { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>比这个新的 tmp 文件不删（可能正在写）。</summary>
    public TimeSpan TempMinAge { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// 跑一遍。<paramref name="isPaused"/> 为 true 时在两个文件之间停下来等（扫描、补缩略图时不和它们抢硬盘）。
    /// </summary>
    public async Task<ThumbnailCleanupResult> RunAsync(Func<bool>? isPaused = null, CancellationToken ct = default)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var now = DateTime.UtcNow;
        int scanned = 0, deleted = 0, tmpDeleted = 0, skipped = 0;
        long bytes = 0;

        if (!Directory.Exists(_cacheDir))
            return new(0, 0, 0, 0, 0, TimeSpan.Zero, DateTime.UtcNow);

        // 1. 先列目录（顺序重要，见类注释）
        var files = new List<FileInfo>();
        foreach (var f in new DirectoryInfo(_cacheDir).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            files.Add(f);
            if (files.Count % (YieldEvery * 10) == 0) await WaitWhilePausedAsync(isPaused, ct).ConfigureAwait(false);
        }

        // 2. 再读数据库
        var keys = _loadKeys();

        // 3. 逐个比对
        for (int i = 0; i < files.Count; i++)
        {
            if (i % YieldEvery == 0) await WaitWhilePausedAsync(isPaused, ct).ConfigureAwait(false);
            var f = files[i];
            scanned++;

            if (f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                // {缓存文件名}.{guid}.tmp：对应的照片正在生成时不删，不管写了多久
                if (now - f.LastWriteTimeUtc < TempMinAge ||
                    TryParseId(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(f.Name)), out var tmpId) && _isBusy(tmpId))
                { skipped++; continue; }
                if (TryDelete(f, out var len)) { tmpDeleted++; bytes += len; }
                continue;
            }

            if (!TryParseId(f.Name, out var id)) continue;
            if (keys.TryGetValue(id, out var key) &&
                string.Equals(_getCachePath(key), f.FullName, StringComparison.OrdinalIgnoreCase))
                continue;   // 现在用的

            if (now - f.LastWriteTimeUtc < MinAge || _isBusy(id)) { skipped++; continue; }
            if (TryDelete(f, out var size)) { deleted++; bytes += size; }
        }

        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        return new(scanned, deleted, bytes, tmpDeleted, skipped, elapsed, DateTime.UtcNow);
    }

    /// <summary>
    /// 缓存文件名 → id。格式：{id}_{16 位十六进制版本戳}_[配方哈希_]{尺寸}.jpg。
    /// 不符合格式的返回 false（不是我们写的文件，不动）。
    /// </summary>
    public static bool TryParseId(string fileName, out long id)
    {
        id = 0;
        if (!fileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = fileName[..^4].Split('_');
        if (parts.Length is not (3 or 4)) return false;
        if (!long.TryParse(parts[0], System.Globalization.NumberStyles.None, null, out id)) return false;
        if (parts[1].Length != 16 || !ulong.TryParse(parts[1], System.Globalization.NumberStyles.AllowHexSpecifier, null, out _))
            return false;
        if (parts.Length == 4 && parts[2].Length == 0) return false;
        return int.TryParse(parts[^1], System.Globalization.NumberStyles.None, null, out _);
    }

    private static bool TryDelete(FileInfo f, out long length)
    {
        length = 0;
        try
        {
            f.Refresh();
            if (!f.Exists) return false;
            length = f.Length;
            f.Delete();
            return true;
        }
        catch (IOException) { return false; }                   // 正被界面读着：下次再删
        catch (UnauthorizedAccessException) { return false; }
    }

    private static async Task WaitWhilePausedAsync(Func<bool>? isPaused, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (isPaused is null) { await Task.Yield(); return; }
        while (isPaused()) await Task.Delay(s_pausePoll, ct).ConfigureAwait(false);
    }
}
