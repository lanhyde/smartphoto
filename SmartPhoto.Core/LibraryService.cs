using SmartPhoto.Core.Scanning;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Thumbnails;

namespace SmartPhoto.Core;

/// <summary>界面层唯一需要直接打交道的入口。</summary>
public sealed class LibraryService : IAsyncDisposable
{
    public LibraryDatabase Database { get; }
    public LibraryScanner Scanner { get; }
    public ThumbnailService Thumbnails { get; }
    /// <summary>后台重复分析（没有提供 <see cref="Duplicates.IImageHasher"/> 时为 null）。</summary>
    public Duplicates.DuplicateAnalyzer? Duplicates { get; }
    /// <summary>后台文字识别（没有提供 <see cref="Ocr.IOcrRecognizer"/> 时为 null）。</summary>
    public Ocr.OcrAnalyzer? Ocr { get; }
    /// <summary>后台识别人物和宠物（docs/design/people-pets.md；没有提供 <see cref="Faces.IFaceImageSource"/> 时为 null）。</summary>
    public Faces.FaceAnalyzer? Faces { get; }
    /// <summary>后台按内容分析照片（docs/design/scene-search.md；没有提供缩略图解码时为 null）。模型包没下载时状态是「不可用」。</summary>
    public Scene.SceneAnalyzer? Scene { get; }
    /// <summary>场景搜索的模型包文件夹（设置里下载到这里）。</summary>
    public string SceneModelDirectory { get; }

    /// <summary>搜索框里按内容找（第一次搜索时才加载文字模型）。没有 <see cref="Scene"/> 时为 null。</summary>
    public Scene.SceneSearcher? SceneSearch { get; }
    /// <summary>后台给照片记视觉查询的标签（docs/design/visual-lookup.md）；没有 <see cref="Scene"/> 或者没给名字表时为 null。</summary>
    public Lookup.LookupAnalyzer? Lookup { get; }
    /// <summary>后台算回忆（docs/design/memories.md）。调 <c>Request</c> 才开始；没有 <see cref="Duplicates.IImageHasher"/> 时不补算清晰度。</summary>
    public Memories.MemoryAnalyzer Memories { get; }
    /// <summary>后台把收藏、改过的日期位置、编辑配方写到照片旁边的 sidecar（docs/design/sidecar.md）。调 <c>Start</c> 才开始。</summary>
    public Sidecar.SidecarWriter Sidecars { get; }
    /// <summary>监听图库文件夹（docs/design/folder-watch.md）：调 <c>Watch</c> 才开始；自己写的 sidecar 不算变化。</summary>
    public FolderWatcher Watcher { get; }

    private readonly Lazy<Geo.PlaceGeocoder?> _geocoder;

    /// <param name="placesDataPath">内置地名数据（places.bin.gz）的路径；null 或读不了时没有地名。</param>
    /// <param name="imageHasher">重复分析的像素计算（pHash、清晰度）；null 时不做重复分析。</param>
    /// <param name="faceModelDirectory">人物与宠物识别的模型文件夹（Assets/models）；和 <paramref name="faceImageSource"/> 都给了才识别。</param>
    /// <param name="sceneThumbnailDecoder">把缩略图（JPEG）解码成 BGRA；给了才按内容分析。模型包在数据文件夹的 scene-models 里。</param>
    /// <param name="lookupTablePath">视觉查询的名字表（Assets/lookup/labels.bin.gz）；给了、又能按内容分析时才认东西。</param>
    public LibraryService(string dataDirectory, IThumbnailEncoder thumbnailEncoder, string? placesDataPath = null,
        Duplicates.IImageHasher? imageHasher = null, Ocr.IOcrRecognizer? ocrRecognizer = null,
        string? faceModelDirectory = null, Faces.IFaceImageSource? faceImageSource = null,
        Func<string, CancellationToken, Task<Faces.BgraImage>>? sceneThumbnailDecoder = null, string? lookupTablePath = null)
    {
        Database = new LibraryDatabase(Path.Combine(dataDirectory, "library.db"));
        Scanner = new LibraryScanner(Database);
        Sidecars = new Sidecar.SidecarWriter(Database);
        Watcher = new FolderWatcher(path => Sidecars.WroteRecently(path));
        Thumbnails = new ThumbnailService(Database, thumbnailEncoder, Path.Combine(dataDirectory, "thumbs"), hasher: imageHasher);
        if (imageHasher is not null) Duplicates = new Duplicates.DuplicateAnalyzer(Database, Thumbnails, imageHasher);
        if (ocrRecognizer is not null) Ocr = new Ocr.OcrAnalyzer(Database, ocrRecognizer);
        if (faceModelDirectory is not null && faceImageSource is not null)
        {
            // 清单读不了时版本记 0、加载时报「不可用」（模型缺了不影响别的功能）
            int version;
            try { version = SmartPhoto.Core.Faces.FaceModels.ReadManifest(faceModelDirectory).Version; }
            catch (SmartPhoto.Core.Faces.FaceModelsUnavailableException) { version = 0; }
            Faces = new SmartPhoto.Core.Faces.FaceAnalyzer(Database, faceImageSource,
                preferGpu => new SmartPhoto.Core.Faces.OnnxFaceEngine(SmartPhoto.Core.Faces.FaceModels.Load(faceModelDirectory, preferGpu)), version);
        }
        SceneModelDirectory = Path.Combine(dataDirectory, "scene-models");
        if (sceneThumbnailDecoder is not null)
        {
            var dir = SceneModelDirectory;
            Scene = new SmartPhoto.Core.Scene.SceneAnalyzer(Database,
                new SmartPhoto.Core.Scene.ThumbnailSceneImageSource(Thumbnails, sceneThumbnailDecoder),
                () => SmartPhoto.Core.Scene.SceneModels.TryReadVersion(dir),
                preferGpu => new SmartPhoto.Core.Scene.OnnxSceneEngine(SmartPhoto.Core.Scene.SceneImageEncoder.Load(dir, preferGpu)));
            var analyzer = Scene;
            SceneSearch = SmartPhoto.Core.Scene.SceneSearcher.Create(Database, dir, () => analyzer.Enabled);
            if (lookupTablePath is not null)
            {
                Lookup = new SmartPhoto.Core.Lookup.LookupAnalyzer(Database,
                    () => File.Exists(lookupTablePath) ? SmartPhoto.Core.Lookup.LabelTable.Load(lookupTablePath) : null,
                    () => SmartPhoto.Core.Scene.SceneModels.TryReadVersion(dir),
                    faceImageSource is null ? null : faceImageSource.DecodeAsync,
                    faceModelDirectory is null ? null
                        : preferGpu => SmartPhoto.Core.Lookup.OnnxLookupCropEngine.Load(dir, faceModelDirectory, preferGpu))
                {
                    IsEnabled = () => analyzer.Enabled,
                };
            }
        }
        // 第一次加载时间线时（后台线程）才读，约 15 万个地点
        _geocoder = new Lazy<Geo.PlaceGeocoder?>(
            () => placesDataPath is null ? null : Geo.PlaceGeocoder.TryLoad(placesDataPath), isThreadSafe: true);
        Memories = new Memories.MemoryAnalyzer(Database, imageHasher, () => Geocoder);
    }

    /// <summary>离线地名（没有数据文件时为 null）。第一次访问会读文件，在后台线程用。</summary>
    public Geo.PlaceGeocoder? Geocoder => _geocoder.Value;

    /// <summary>读出时间线快照，有地名数据时顺便填上地名。在后台线程调用。</summary>
    public Timeline.TimelineIndex LoadTimeline() => Timeline.TimelineIndex.Load(Database, Geocoder);

    /// <summary>「最近删除」里的照片。</summary>
    public Timeline.TimelineIndex LoadTrash() => Timeline.TimelineIndex.Load(Database, Geocoder, trash: true);

    /// <summary>设置里「在照片旁边保存编辑信息」：写和读一起开关。从关到开时把已有的用户数据都重新写一遍。</summary>
    public void SetSidecarsEnabled(bool enabled)
    {
        bool turningOn = enabled && !Sidecars.Enabled;
        Sidecars.Enabled = enabled;
        Scanner.ReadSidecars = enabled;
        if (turningOn) Database.MarkAllSidecarsDirty();
    }

    public async ValueTask DisposeAsync()
    {
        Watcher.Dispose();
        Sidecars.Dispose();
        await Memories.DisposeAsync().ConfigureAwait(false);
        if (Lookup is not null) await Lookup.DisposeAsync().ConfigureAwait(false);
        SceneSearch?.Dispose();
        if (Scene is not null) await Scene.DisposeAsync().ConfigureAwait(false);
        if (Faces is not null) await Faces.DisposeAsync().ConfigureAwait(false);
        if (Ocr is not null) await Ocr.DisposeAsync().ConfigureAwait(false);
        if (Duplicates is not null) await Duplicates.DisposeAsync().ConfigureAwait(false);
        await Thumbnails.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 添加文件夹。如果和已有文件夹互相包含就拒绝，避免同一张照片被索引两次。
    /// 返回 null 表示成功，否则返回给用户看的错误信息。
    /// </summary>
    public (LibraryFolder? Folder, string? Error) TryAddFolder(string path)
    {
        var normalized = NormalizeFolder(path);
        foreach (var f in Database.GetFolders())
        {
            var existing = NormalizeFolder(f.Path);
            if (string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase))
                return (null, L("此文件夹已添加。"));
            if (IsUnder(normalized, existing))
                return (null, L($"此文件夹位于已添加的文件夹中：{f.Path}"));
            if (IsUnder(existing, normalized))
                return (null, L($"此文件夹包含已添加的文件夹：{f.Path}。请先移除该文件夹。"));
        }

        return (Database.AddFolder(normalized), null);
    }

    public IReadOnlyList<LibraryFolder> GetFolders() => Database.GetFolders();

    /// <summary>已添加的文件夹里，包含 <paramref name="path"/>（或就是它）的那个；没有时为 null。</summary>
    public LibraryFolder? FindFolderCovering(string path)
    {
        var normalized = NormalizeFolder(path);
        foreach (var f in Database.GetFolders())
        {
            var existing = NormalizeFolder(f.Path);
            if (string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase) || IsUnder(normalized, existing))
                return f;
        }
        return null;
    }

    public void RemoveFolder(long folderId) => Database.RemoveFolder(folderId);

    private static string NormalizeFolder(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsUnder(string child, string parent) =>
        child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
