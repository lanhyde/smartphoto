using SmartPhoto.Core.Import;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>ImportRunner：用内存里的假设备跑完整导入流程。</summary>
public sealed class ImportRunnerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _root;
    private readonly List<ImportRecord> _records = new();

    public ImportRunnerTests() => _root = _dir.File("Photos");

    public void Dispose() => _dir.Dispose();

    /// <summary>假设备：文件内容在内存里；可以让某个文件复制失败、复制不完整，或者从第 N 次复制起「断开」。</summary>
    private sealed class FakeDevice : IDeviceSource
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public readonly HashSet<string> Broken = new();
        public readonly HashSet<string> Truncated = new();
        public int DisconnectAfter = int.MaxValue;
        public Action<string>? OnCopy;
        public int Copies;

        public string DeviceId => "fake-iphone";
        public string DisplayName => "测试 iPhone";

        public DeviceItem Add(string name, int size, DateTime date, string folder = "202512_a")
        {
            var data = new byte[size];
            Random.Shared.NextBytes(data);
            Files[name] = data;
            return new DeviceItem(DeviceItem.MakeKey(folder, name, size), folder, name, size, date, date);
        }

        public Task<IReadOnlyList<DeviceItem>> ListItemsAsync(IProgress<int>? progress, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task CopyToAsync(DeviceItem item, string destinationPath, CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (++Copies > DisconnectAfter) throw new IOException("设备已断开");
            if (Broken.Contains(item.Name)) throw new IOException("读取失败");
            var data = Files[item.Name];
            if (Truncated.Contains(item.Name)) data = data[..(data.Length / 2)];
            await File.WriteAllBytesAsync(destinationPath, data, ct);
            OnCopy?.Invoke(destinationPath);
        }
    }

    private ImportRunner Runner(FakeDevice dev, long free = long.MaxValue / 2) =>
        new(dev, _root, r => _records.AddRange(r), _ => free);

    private static readonly DateTime May = new(2026, 5, 31, 10, 0, 0);
    private static readonly DateTime Dec = new(2025, 12, 7, 0, 36, 48);

    private string StagingRoot => Path.Combine(_root, ".smartphoto-import");

    [Fact]
    public async Task Imports_IntoYearMonth_PairsLive_WritesRecords_CleansStaging()
    {
        var dev = new FakeDevice();
        var groups = ImportCatalog.Build([
            dev.Add("IMG_1.HEIC", 1000, Dec),
            dev.Add("IMG_1.MOV", 3000, Dec),
            dev.Add("IMG_2.PNG", 500, May),
        ]);
        var reports = new List<ImportProgress>();

        var result = await Runner(dev).RunAsync(groups, new SyncProgress<ImportProgress>(reports.Add), CancellationToken.None);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(2, result.CopiedCount);
        Assert.Empty(result.Failed);
        // 假文件读不出拍摄时间：用设备给的日期
        Assert.Equal(1000, new FileInfo(Path.Combine(_root, "2025", "12", "IMG_1.HEIC")).Length);
        Assert.Equal(3000, new FileInfo(Path.Combine(_root, "2025", "12", "IMG_1.MOV")).Length);
        Assert.True(File.Exists(Path.Combine(_root, "2026", "05", "IMG_2.PNG")));
        Assert.Equal(dev.Files["IMG_1.MOV"], File.ReadAllBytes(Path.Combine(_root, "2025", "12", "IMG_1.MOV")));

        Assert.Equal(3, _records.Count);   // 实况照片两个文件各一条
        var movRec = _records.Single(r => r.FileName == "IMG_1.MOV");
        Assert.Equal("fake-iphone", movRec.DeviceId);
        Assert.Equal(Path.Combine(_root, "2025", "12", "IMG_1.MOV"), movRec.DestPath);
        Assert.Equal(Dec, movRec.DeviceDate);

        Assert.False(Directory.Exists(StagingRoot));
        Assert.Equal(new ImportProgress(2, 2, 4500, 4500, null), reports[^1]);
    }

    [Fact]
    public async Task ExistingSameFile_IsSkipped_ButRecorded_DifferentFileGetsSuffix()
    {
        var dev = new FakeDevice();
        var a = dev.Add("IMG_1.HEIC", 100, May);
        var b = dev.Add("IMG_2.HEIC", 200, May);
        var c = dev.Add("IMG_3.HEIC", 50, May);
        _dir.Write(@"Photos\2026\05\IMG_1.HEIC", dev.Files["IMG_1.HEIC"]);   // 同名同内容：以前拷过
        _dir.Write(@"Photos\2026\05\IMG_2.HEIC", new byte[7]);               // 同名不同大小：别的照片
        var other = (byte[])dev.Files["IMG_3.HEIC"].Clone();
        other[0] ^= 0xFF;
        _dir.Write(@"Photos\2026\05\IMG_3.HEIC", other);                     // 同名同大小、内容不同：换了手机重新编号

        var result = await Runner(dev).RunAsync(ImportCatalog.Build([a, b, c]), null, CancellationToken.None);

        Assert.Equal(1, result.ExistingCount);
        Assert.Equal(2, result.CopiedCount);
        Assert.Equal(7, new FileInfo(Path.Combine(_root, "2026", "05", "IMG_2.HEIC")).Length);   // 没被覆盖
        Assert.Equal(200, new FileInfo(Path.Combine(_root, "2026", "05", "IMG_2 (1).HEIC")).Length);
        Assert.Equal(other, File.ReadAllBytes(Path.Combine(_root, "2026", "05", "IMG_3.HEIC")));
        Assert.Equal(dev.Files["IMG_3.HEIC"], File.ReadAllBytes(Path.Combine(_root, "2026", "05", "IMG_3 (1).HEIC")));
        Assert.Equal(3, _records.Count);   // 跳过的也记下来，下次不再算新的
    }

    [Fact]
    public async Task SingleFailure_Continues_TruncatedCountsAsFailure()
    {
        var dev = new FakeDevice();
        var groups = ImportCatalog.Build([
            dev.Add("A.HEIC", 10, May.AddMinutes(3)),
            dev.Add("B.HEIC", 10, May.AddMinutes(2)),
            dev.Add("C.HEIC", 10, May.AddMinutes(1)),
        ]);
        dev.Broken.Add("A.HEIC");
        dev.Truncated.Add("B.HEIC");

        var result = await Runner(dev).RunAsync(groups, null, CancellationToken.None);

        Assert.Equal(ImportOutcome.Completed, result.Outcome);
        Assert.Equal(["A.HEIC", "B.HEIC"], result.Failed.Select(f => f.Group.Main.Name));
        Assert.Contains("不完整", result.Failed[1].Reason);
        Assert.Equal(["C.HEIC"], result.Imported.Select(i => i.Group.Main.Name));
        Assert.False(File.Exists(Path.Combine(_root, "2026", "05", "B.HEIC")));
        Assert.Equal(["C.HEIC"], _records.Select(r => r.FileName));
        Assert.False(Directory.Exists(StagingRoot));
    }

    [Fact]
    public async Task Disconnect_StopsAfterThreeFailures_KeepsWhatWasDone()
    {
        var dev = new FakeDevice { DisconnectAfter = 2 };
        var items = Enumerable.Range(1, 10).Select(i => dev.Add($"IMG_{i}.JPG", 10, May.AddMinutes(-i))).ToList();

        var result = await Runner(dev).RunAsync(ImportCatalog.Build(items), null, CancellationToken.None);

        Assert.Equal(ImportOutcome.DeviceLost, result.Outcome);
        Assert.Equal(2, result.CopiedCount);
        Assert.Equal(ImportRunner.MaxConsecutiveFailures, result.Failed.Count);
        Assert.Equal(2, _records.Count);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_root, "2026", "05")).Length);
        Assert.False(Directory.Exists(StagingRoot));
    }

    [Fact]
    public async Task Cancel_MidImport_LeavesNoHalfFiles()
    {
        var dev = new FakeDevice();
        var groups = ImportCatalog.Build([
            dev.Add("IMG_1.HEIC", 10, May.AddMinutes(2)),
            dev.Add("IMG_2.HEIC", 10, May.AddMinutes(1)),
            dev.Add("IMG_2.MOV", 10, May.AddMinutes(1)),
        ]);
        using var cts = new CancellationTokenSource();
        // 第二项（实况）的照片复制完、视频还没复制时取消
        dev.OnCopy = p => { if (p.EndsWith("IMG_2.HEIC")) cts.Cancel(); };

        var result = await Runner(dev).RunAsync(groups, null, cts.Token);

        Assert.Equal(ImportOutcome.Cancelled, result.Outcome);
        Assert.Equal(["IMG_1.HEIC"], result.Imported.Select(i => i.Group.Main.Name));
        Assert.Equal(["IMG_1.HEIC"], Directory.GetFiles(Path.Combine(_root, "2026", "05")).Select(Path.GetFileName));
        Assert.Single(_records);
        Assert.False(Directory.Exists(StagingRoot));
    }

    [Fact]
    public async Task NotEnoughSpace_DoesNothing()
    {
        var dev = new FakeDevice();
        var groups = ImportCatalog.Build([dev.Add("IMG_1.HEIC", 1000, May)]);

        var result = await Runner(dev, free: 500).RunAsync(groups, null, CancellationToken.None);

        Assert.Equal(ImportOutcome.NotEnoughSpace, result.Outcome);
        Assert.Equal(1000, result.NeededBytes);
        Assert.Equal(0, dev.Copies);
        Assert.False(Directory.Exists(StagingRoot));
    }

    [Fact]
    public void CleanupStaleStaging_RemovesLeftovers()
    {
        _dir.Write(@"Photos\.smartphoto-import\old-session\0\IMG_1.HEIC", new byte[5]);
        ImportRunner.CleanupStaleStaging(_root);
        Assert.False(Directory.Exists(StagingRoot));
        ImportRunner.CleanupStaleStaging(_root);   // 没有也不报错
    }

    /// <summary>同步报告进度（Progress&lt;T&gt; 会发到线程池，测试里拿不准顺序）。</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
