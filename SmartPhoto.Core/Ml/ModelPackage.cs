using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace SmartPhoto.Core.Ml;

/// <summary>模型包清单里的一项：id、文件名、sha256、大小。</summary>
public sealed record ModelFile(string Id, string File, string Sha256, long Size);

/// <summary>下载 / 导入的进度：已经拿到的字节数和总字节数。</summary>
public readonly record struct ModelDownloadProgress(long Done, long Total)
{
    public double Fraction => Total <= 0 ? 0 : Math.Clamp((double)Done / Total, 0, 1);
}

/// <summary>
/// 应用认的模型包（场景搜索 docs/design/scene-search.md 第 13 节、修补 docs/design/retouch.md 第 3 节）共用的下载、导入、核对：
/// 放在 Hugging Face，地址锁定到一次提交；每个文件的大小和 sha256 编在应用里，不信下载来的清单。下载或导入都先放进旁边的临时文件夹，
/// 全部核对过以后再换上去，所以模型包文件夹要么没有、要么是完整的。
/// </summary>
public static class ModelPackage
{
    /// <summary>每个文件连接断了时最多续传几次。</summary>
    public const int MaxAttemptsPerFile = 8;

    /// <summary>模型包文件夹旁边的临时文件夹（下载到一半的文件留在这里，下次接着下）。</summary>
    public static string PartialDirectory(string targetDirectory) => targetDirectory.TrimEnd('\\', '/') + ".partial";

    /// <summary>
    /// 从 <paramref name="baseUrl"/> 下载模型包到 <paramref name="targetDirectory"/>。下到一半的文件下次接着下（Range）；
    /// 连接断了自动重试；每个文件下完核对大小和 sha256，不对就删掉重下一次，还不对就报错（异常由 <paramref name="fail"/> 生成）。
    /// </summary>
    /// <param name="delay">重试前等多久（测试里传一个不等的）。</param>
    public static async Task DownloadAsync(HttpClient http, string baseUrl, IReadOnlyList<ModelFile> files, string targetDirectory,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct, Func<string, Exception?, Exception> fail,
        Func<int, CancellationToken, Task>? delay = null)
    {
        long total = files.Sum(f => f.Size);
        delay ??= (attempt, c) => Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * attempt)), c);
        var partial = PartialDirectory(targetDirectory);
        Directory.CreateDirectory(partial);
        long before = 0;
        foreach (var f in files)
        {
            var path = Path.Combine(partial, f.File);
            if (await IsCompleteAsync(path, f, ct)) { before += f.Size; progress?.Report(new(before, total)); continue; }
            bool rehashed = false;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await DownloadFileAsync(http, baseUrl + f.File, path, f.Size, before, total, progress, fail, ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested && IsTransient(e) && attempt < MaxAttemptsPerFile)
                {
                    await delay(attempt, ct);
                    continue;
                }
                catch (Exception e) when (!ct.IsCancellationRequested && IsTransient(e))
                {
                    throw fail(L($"下载 {f.File} 时连接反复中断：{e.Message}"), e);
                }
                if (await IsCompleteAsync(path, f, ct)) break;
                // 大小对了但校验不对（或服务器给多了）：删掉从头下一次，还不对就不用
                File.Delete(path);
                if (rehashed) throw fail(L($"下载的 {f.File} 校验失败"), null);
                rehashed = true;
            }
            before += f.Size;
        }
        Install(partial, targetDirectory, files);
    }

    /// <summary>
    /// 从一个文件夹导入模型包（下载不了时，用户从 Hugging Face 网页上手动下载这几个文件）。文件要和应用认的一模一样（大小、sha256）。
    /// </summary>
    /// <returns>缺的或者不对的文件名；导入成功时为空。</returns>
    public static async Task<IReadOnlyList<string>> ImportAsync(IReadOnlyList<ModelFile> files, string sourceDirectory,
        string targetDirectory, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        long total = files.Sum(f => f.Size);
        var bad = new List<string>();
        foreach (var f in files)
        {
            var info = new FileInfo(Path.Combine(sourceDirectory, f.File));
            if (!info.Exists || info.Length != f.Size) bad.Add(f.File);
        }
        if (bad.Count > 0) return bad;
        var partial = PartialDirectory(targetDirectory);
        Directory.CreateDirectory(partial);
        long before = 0;
        foreach (var f in files)
        {
            var dest = Path.Combine(partial, f.File);
            var hash = await CopyAndHashAsync(Path.Combine(sourceDirectory, f.File), dest, before, total, progress, ct);
            if (hash != f.Sha256) { File.Delete(dest); bad.Add(f.File); }
            before += f.Size;
        }
        if (bad.Count > 0) return bad;
        Install(partial, targetDirectory, files);
        return [];
    }

    /// <summary>删掉模型包和下到一半的文件（设置里「删除模型包」；模型要先卸载）。</summary>
    public static void Delete(string targetDirectory)
    {
        foreach (var dir in new[] { targetDirectory, PartialDirectory(targetDirectory) })
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    /// <summary>下到一半的字节数（设置里显示「继续下载」）。</summary>
    public static long PartialBytes(string targetDirectory, IReadOnlyList<ModelFile> files)
    {
        var partial = PartialDirectory(targetDirectory);
        if (!Directory.Exists(partial)) return 0;
        long n = 0;
        foreach (var f in files)
        {
            var info = new FileInfo(Path.Combine(partial, f.File));
            if (info.Exists) n += Math.Min(info.Length, f.Size);
        }
        return n;
    }

    private static void Install(string partial, string targetDirectory, IReadOnlyList<ModelFile> files)
    {
        // 临时文件夹里只留模型包的文件
        foreach (var path in Directory.EnumerateFiles(partial))
            if (files.All(f => !string.Equals(f.File, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))) File.Delete(path);
        if (Directory.Exists(targetDirectory)) Directory.Delete(targetDirectory, recursive: true);
        Directory.Move(partial, targetDirectory);
    }

    private static async Task<bool> IsCompleteAsync(string path, ModelFile f, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != f.Size) return false;
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct)) == f.Sha256;
    }

    private static async Task DownloadFileAsync(HttpClient http, string url, string path, long size, long before, long total,
        IProgress<ModelDownloadProgress>? progress, Func<string, Exception?, Exception> fail, CancellationToken ct)
    {
        long have = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (have > size) { File.Delete(path); have = 0; }
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (have > 0 && resp.StatusCode == HttpStatusCode.OK) have = 0;   // 服务器不认 Range：从头来
        else if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) { File.Delete(path); throw new IOException(L("续传位置不正确，已重新下载")); }
        else if (!resp.IsSuccessStatusCode)
            throw (int)resp.StatusCode >= 500 || resp.StatusCode == HttpStatusCode.TooManyRequests
                ? new IOException(L($"服务器返回 {(int)resp.StatusCode}"))
                : fail(L($"下载地址返回 {(int)resp.StatusCode}（{url}）"), null);
        await using var body = await resp.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(path, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        var buffer = new byte[1 << 20];
        long done = have;
        var lastReport = DateTime.MinValue;
        int n;
        while ((n = await body.ReadAsync(buffer, ct)) > 0)
        {
            if (done + n > size) throw new IOException(L("下载的文件大于预期大小"));
            await file.WriteAsync(buffer.AsMemory(0, n), ct);
            done += n;
            if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(200))
            {
                lastReport = DateTime.UtcNow;
                progress?.Report(new(before + done, total));
            }
        }
        progress?.Report(new(before + done, total));
        if (done < size) throw new IOException(L("连接意外中断"));
    }

    private static async Task<string> CopyAndHashAsync(string source, string dest, long before, long total,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        await using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        var buffer = new byte[1 << 20];
        long done = 0;
        int n;
        while ((n = await src.ReadAsync(buffer, ct)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            done += n;
            progress?.Report(new(before + done, total));
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static bool IsTransient(Exception e) =>
        e is IOException or HttpRequestException || (e is TaskCanceledException && e.InnerException is TimeoutException);

    /// <summary>
    /// 读模型包文件夹里的清单（<paramref name="manifestFile"/>），检查每个文件在、大小对（<paramref name="verifyHashes"/> 时再核对 sha256），
    /// 清单里要有 <paramref name="requiredIds"/>。不对时抛 <paramref name="fail"/> 生成的异常。
    /// </summary>
    public static (int Version, IReadOnlyList<ModelFile> Files) ReadManifest(string directory, string manifestFile,
        IReadOnlyList<string> requiredIds, Func<string, Exception?, Exception> fail, bool verifyHashes = false)
    {
        var manifestPath = Path.Combine(directory, manifestFile);
        if (!File.Exists(manifestPath)) throw fail(L($"未找到 {manifestPath}"), null);
        int version;
        var files = new List<ModelFile>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            version = doc.RootElement.GetProperty("version").GetInt32();
            foreach (var m in doc.RootElement.GetProperty("files").EnumerateArray())
                files.Add(new ModelFile(m.GetProperty("id").GetString()!, m.GetProperty("file").GetString()!,
                    m.GetProperty("sha256").GetString()!, m.GetProperty("size").GetInt64()));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw fail(L($"无法读取 {manifestFile}：{e.Message}"), e);
        }
        foreach (var f in files)
        {
            var info = new FileInfo(Path.Combine(directory, f.File));
            if (!info.Exists) throw fail(L($"缺少模型文件 {f.File}"), null);
            if (info.Length != f.Size) throw fail(L($"模型文件 {f.File} 大小不正确（{info.Length}，应为 {f.Size}）"), null);
            if (verifyHashes)
            {
                using var s = File.OpenRead(info.FullName);
                if (Convert.ToHexStringLower(SHA256.HashData(s)) != f.Sha256) throw fail(L($"模型文件 {f.File} 校验失败"), null);
            }
        }
        foreach (var id in requiredIds)
            if (files.All(f => f.Id != id)) throw fail(L($"{manifestFile} 中未包含 {id}"), null);
        return (version, files);
    }
}
