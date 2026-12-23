using SmartPhoto.Core;
using SmartPhoto.Core.Ocr;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>后台文字识别（第 2 步）：用假的识别器跑完整流程。</summary>
public sealed class OcrAnalyzerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private readonly FakeRecognizer _ocr = new();
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly IReadOnlyList<string> s_langs = ["zh-Hans-CN", "ja"];

    public OcrAnalyzerTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>在磁盘上写一个文件并入库；文件内容就是「照片里的字」（假识别器直接读它）。</summary>
    private long Add(string name, string text, string? make = null, int secondsAgo = 0)
    {
        var path = _dir.Write(@"lib\" + name, System.Text.Encoding.UTF8.GetBytes(text));
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, new FileInfo(path).Length, s_mtime, "jpg",
            new PhotoMetadata { TakenAt = new DateTime(2026, 5, 31).AddSeconds(-secondsAgo), TakenAtSource = TakenAtSource.ExifOriginal, CameraMake = make }, 1)]);
        return _db.GetOcrPending("x", 1000).Single(p => p.FullPath == path).Id;
    }

    private OcrAnalyzer Analyzer(Func<bool>? paused = null) =>
        new(_db, _ocr) { Languages = () => s_langs, IsPaused = paused ?? (() => false) };

    private static async Task RunAsync(OcrAnalyzer a)
    {
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task RecognizesAll_InOrder_AndSearchFindsText()
    {
        long cam = Add("cam.jpg", "相机拍的招牌", make: "Apple");
        long shot = Add("shot.png", "白 描 是 一 款 软 件");
        long blank = Add("blank.jpg", "", secondsAgo: 5);
        await using var a = Analyzer();
        int changed = 0;
        a.ResultsChanged += (_, _) => Interlocked.Increment(ref changed);
        await RunAsync(a);

        Assert.Equal(["shot.png", "blank.jpg", "cam.jpg"], _ocr.Calls.Select(Path.GetFileName));   // 没有相机信息的先
        Assert.All(_ocr.Languages, l => Assert.Equal(s_langs, l));
        Assert.Equal(new OcrStats(3, 3, 2, 0), _db.GetOcrStats());
        Assert.Equal([shot], _db.SearchOcr("一款软件"));
        Assert.Equal("zh-Hans-CN,ja", _db.GetOcr(shot)!.Languages);
        Assert.False(_db.GetOcr(blank)!.HasText);
        Assert.True(changed >= 1);
        Assert.Equal(OcrPhase.Idle, a.Status.Phase);

        // 再跑一轮：什么都不用识别
        _ocr.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(_ocr.Calls);
    }

    [Fact]
    public async Task ChangingLanguages_Rerecognizes()
    {
        long id = Add("a.png", "文字");
        await using var a = Analyzer();
        await RunAsync(a);
        _ocr.Calls.Clear();
        a.Languages = () => ["ja"];
        await RunAsync(a);
        Assert.Single(_ocr.Calls);
        Assert.Equal("ja", _db.GetOcr(id)!.Languages);
    }

    [Fact]
    public async Task UnreadableIsSkipped_UndecodableIsFailed()
    {
        long locked = Add("locked.png", "x");
        long broken = Add("broken.png", "y");
        _ocr.Throw["locked.png"] = new IOException("被占用");
        _ocr.Throw["broken.png"] = new InvalidDataException("坏图");
        await using var a = Analyzer();
        await RunAsync(a);

        Assert.Null(_db.GetOcr(locked));                            // 这次跳过，下次启动再试
        Assert.Equal(OcrState.Failed, _db.GetOcr(broken)!.State);  // 记为失败，不再自动重试
        Assert.Contains("broken.png", a.Status.LastError);

        // 同一次运行里不会反复去碰读不了的文件
        _ocr.Calls.Clear();
        await RunAsync(a);
        Assert.Empty(_ocr.Calls);
    }

    [Fact]
    public async Task WaitsWhilePaused_ButPrioritizedPhotoGoesFirst()
    {
        long a1 = Add("a.png", "一", secondsAgo: 0);
        long b1 = Add("b.png", "二", secondsAgo: 10);
        bool paused = true;
        await using var a = Analyzer(() => paused);
        a.Request();
        await Task.Delay(300);
        Assert.Equal(OcrPhase.Waiting, a.Status.Phase);
        Assert.Empty(_ocr.Calls);

        // 大图里看的那张：不管暂停，马上识别
        a.Prioritize(b1);
        for (int i = 0; i < 50 && _db.GetOcr(b1) is null; i++) await Task.Delay(50);
        Assert.NotNull(_db.GetOcr(b1));
        Assert.Null(_db.GetOcr(a1));

        paused = false;
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(_db.GetOcr(a1));
    }

    [Fact]
    public async Task NoLanguages_DoesNothing()
    {
        Add("a.png", "字");
        await using var a = new OcrAnalyzer(_db, _ocr) { Languages = () => [] };
        await RunAsync(a);
        Assert.Empty(_ocr.Calls);
    }

    /// <summary>假识别器：「照片」的内容就是文字，每种语言都认出同样的一行。</summary>
    private sealed class FakeRecognizer : IOcrRecognizer
    {
        public readonly List<string> Calls = [];
        public readonly List<IReadOnlyList<string>> Languages = [];
        public readonly Dictionary<string, Exception> Throw = [];

        public Task<IReadOnlyList<OcrLanguageResult>> RecognizeAsync(string path, IReadOnlyList<string> languages, CancellationToken ct)
        {
            lock (Calls) { Calls.Add(path); Languages.Add(languages); }
            if (Throw.TryGetValue(Path.GetFileName(path), out var ex)) throw ex;
            var text = File.ReadAllText(path);
            IReadOnlyList<OcrLanguageResult> r = languages
                .Select(l => new OcrLanguageResult(l, text.Length == 0 ? [] : [new OcrLine(text, 0, 0, 1, 0.1f)])).ToList();
            return Task.FromResult(r);
        }
    }
}
