using SmartPhoto.Core.Ml;

namespace SmartPhoto.Core.Scene;

/// <summary>
/// 应用认的模型包（式样书 docs/design/scene-search.md 第 13 节「下载来源」）：放在 Hugging Face，地址锁定到一次提交；
/// 每个文件的大小和 sha256 编在这里，不信下载来的清单。下载或导入都先放进旁边的临时文件夹，全部核对过以后再换上去，
/// 所以 <see cref="SceneModels.TryReadVersion"/> 看到的模型包文件夹要么没有、要么是完整的。
/// </summary>
public static class SceneModelPackage
{
    /// <summary>模型包的版本（和 scene-models.json 里的 version 一样）。换模型时改版本、换提交、改下面的文件表。</summary>
    public const int Version = 1;

    public const string Repository = "promisecode81/smartphoto-scene-models";
    public const string Commit = "f38ac01a4b0568f4a811b9e716c4a9d3d32ca389";
    public const string BaseUrl = $"https://huggingface.co/{Repository}/resolve/{Commit}/";
    public const string PageUrl = $"https://huggingface.co/{Repository}/tree/{Commit}";

    /// <summary>模型包的文件：清单本身也在里面（它的 sha256 也固定，读进来的清单就一定是这一份）。</summary>
    public static readonly IReadOnlyList<ModelFile> Files =
    [
        new("manifest", SceneModels.ManifestFile, "7c415cd1c5dc5dc36b59bdb6d85d080c30922d06f983ae3d3d5f49f0ad099d79", 1_047),
        new(SceneModels.TokenizerId, "tokenizer.json", "3a56def25aa40facc030ea8b0b87f3688e4b3c39eb8b45d5702b3a1300fe2a20", 17_082_734),
        new(SceneModels.ImageEncoderId, "image-encoder.onnx", "98594cb6f078aef2436f4e2e58668a37f4daa174ebd273246ee49ceb6f644e8e", 175_992_710),
        new(SceneModels.TextEncoderId, "text-encoder.onnx", "e4407c069139ae29714fa218d712d78ddf290849b37e7e76812810e8c9fc8305", 278_991_512),
    ];

    /// <summary>一共多少字节（约 472 MB）。</summary>
    public static long TotalBytes => Files.Sum(f => f.Size);

    /// <summary>每个文件连接断了时最多续传几次。</summary>
    public const int MaxAttemptsPerFile = ModelPackage.MaxAttemptsPerFile;

    /// <summary>模型包文件夹旁边的临时文件夹（下载到一半的文件留在这里，下次接着下）。</summary>
    public static string PartialDirectory(string targetDirectory) => ModelPackage.PartialDirectory(targetDirectory);

    /// <summary>
    /// 从 Hugging Face 下载模型包到 <paramref name="targetDirectory"/>。下到一半的文件下次接着下（Range）；
    /// 连接断了自动重试；每个文件下完核对大小和 sha256，不对就删掉重下一次，还不对就报错。
    /// </summary>
    /// <param name="delay">重试前等多久（测试里传一个不等的）。</param>
    public static Task DownloadAsync(HttpClient http, string targetDirectory, IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct, Func<int, CancellationToken, Task>? delay = null) =>
        DownloadAsync(http, BaseUrl, Files, targetDirectory, progress, ct, delay);

    /// <summary>同上，下载地址和文件表由调用方给（测试用）。</summary>
    public static Task DownloadAsync(HttpClient http, string baseUrl, IReadOnlyList<ModelFile> files, string targetDirectory,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct, Func<int, CancellationToken, Task>? delay = null) =>
        ModelPackage.DownloadAsync(http, baseUrl, files, targetDirectory, progress, ct, Fail, delay);

    /// <summary>
    /// 从一个文件夹导入模型包（下载不了时，用户从 Hugging Face 网页上手动下载这几个文件）。文件要和应用认的一模一样（大小、sha256）。
    /// </summary>
    /// <returns>缺的或者不对的文件名；导入成功时为空。</returns>
    public static Task<IReadOnlyList<string>> ImportAsync(string sourceDirectory, string targetDirectory,
        IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        ModelPackage.ImportAsync(Files, sourceDirectory, targetDirectory, progress, ct);

    /// <summary>同上，文件表由调用方给（测试用）。</summary>
    public static Task<IReadOnlyList<string>> ImportAsync(IReadOnlyList<ModelFile> files, string sourceDirectory,
        string targetDirectory, IProgress<ModelDownloadProgress>? progress, CancellationToken ct) =>
        ModelPackage.ImportAsync(files, sourceDirectory, targetDirectory, progress, ct);

    /// <summary>删掉模型包和下到一半的文件（设置里「删除模型包」；模型要先卸载）。</summary>
    public static void Delete(string targetDirectory) => ModelPackage.Delete(targetDirectory);

    /// <summary>下到一半的字节数（设置里显示「继续下载」）。</summary>
    public static long PartialBytes(string targetDirectory) => ModelPackage.PartialBytes(targetDirectory, Files);

    private static Exception Fail(string message, Exception? inner) => new SceneModelsUnavailableException(message, inner);
}
