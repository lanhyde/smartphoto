using SmartPhoto.Core.Ml;

namespace SmartPhoto.Core.Cartoon;

/// <summary>卡通化的模型包缺了、坏了、下载不了。</summary>
public sealed class CartoonModelUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 卡通化的模型包（docs/design/cartoon-generative.md 第 4 节）：FLUX.2 klein 4B、Qwen3-4B、FLUX.2 的 VAE，都是 Apache-2.0，共 5.3 GB。
/// 文件没有改动，集中放在我们自己的 Hugging Face 仓库，地址锁到一次提交，用 <see cref="ModelPackage"/> 下载、导入、核对。
/// </summary>
public static class CartoonModelPackage
{
    public const string ManifestFile = "cartoon-models.json";
    public const string DiffusionId = "diffusion";
    public const string TextId = "text";
    public const string VaeId = "vae";

    /// <summary>模型包的版本（和清单里的 version 一样）。换模型时改版本、换提交、改下面的文件表。</summary>
    public const int Version = 1;

    public const string Repository = "promisecode81/smartphoto-scene-models";
    public const string Commit = "6dd095eed58ef55cef66a89f55f29dd6ea842fec";
    public static bool CanDownload => Commit.Length > 0;
    public const string BaseUrl = $"https://huggingface.co/{Repository}/resolve/{Commit}/";
    public const string PageUrl = $"https://huggingface.co/{Repository}/tree/{Commit}";

    /// <summary>下载、导入以后至少还要剩这么多：生成时的临时文件，也不把磁盘塞满。</summary>
    public const long SpareBytes = 2_000_000_000;

    public static readonly IReadOnlyList<ModelFile> Files =
    [
        new("manifest", ManifestFile, "1d779eb9cb4ed8290b525713a8e5bf6cfeae9827c9257fb4cdc392f93e3187f4", 1205),
        new(DiffusionId, "flux-2-klein-4b-Q4_0.gguf", "d1023499ef3f2f82ff7c50e6778495195c1b6cc34835741778868428111f9ff4", 2_460_378_560),
        new(TextId, "Qwen3-4B-Q4_K_M.gguf", "7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5", 2_497_280_256),
        new(VaeId, "flux2-vae.safetensors", "868fe7b343cc8f3a19dbcfcafbc3d5f888802be3f89bd81b65b3621a066ce8f3", 336_211_292),
    ];

    public static long TotalBytes => Files.Sum(f => f.Size);

    /// <summary>开始下载或导入前磁盘要有这么多空间：还没拿到的，加上 <see cref="SpareBytes"/>。</summary>
    public static long RequiredFreeBytes(string targetDirectory) => TotalBytes - PartialBytes(targetDirectory) + SpareBytes;

    /// <summary><see cref="CanDownload"/> 时才调用。</summary>
    public static Task DownloadAsync(HttpClient http, string targetDirectory, IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        ModelPackage.DownloadAsync(http, BaseUrl, Files, targetDirectory, progress, ct, Fail);

    public static Task<IReadOnlyList<string>> ImportAsync(string sourceDirectory, string targetDirectory,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        ModelPackage.ImportAsync(Files, sourceDirectory, targetDirectory, progress, ct);

    public static void Delete(string targetDirectory) => ModelPackage.Delete(targetDirectory);

    public static long PartialBytes(string targetDirectory) => ModelPackage.PartialBytes(targetDirectory, Files);

    /// <summary>模型包在、文件齐全（大小对）时返回版本，否则 null。不核对 sha256。</summary>
    public static int? TryReadVersion(string directory)
    {
        try { return ReadManifest(directory).Version; }
        catch (CartoonModelUnavailableException) { return null; }
    }

    public static (int Version, IReadOnlyList<ModelFile> Files) ReadManifest(string directory, bool verifyHashes = false) =>
        ModelPackage.ReadManifest(directory, ManifestFile, [DiffusionId, TextId, VaeId], Fail, verifyHashes);

    private static Exception Fail(string message, Exception? inner) => new CartoonModelUnavailableException(message, inner);
}
