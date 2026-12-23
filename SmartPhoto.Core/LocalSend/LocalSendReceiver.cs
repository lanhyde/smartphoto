using System.Net;
using System.Security.Cryptography;
using SmartPhoto.Core.Import;

namespace SmartPhoto.Core.LocalSend;

/// <summary>手机想发过来的东西（问用户用）。</summary>
public sealed record LocalSendOffer(
    LocalSendDevice Sender,
    string SenderFingerprint,
    IPAddress Address,
    IReadOnlyList<LocalSendFile> Accepted,
    IReadOnlyList<LocalSendFile> Skipped)
{
    public long TotalBytes => Accepted.Sum(f => f.Size);
    public int VideoCount => Accepted.Count(f => SupportedFormats.TryGetFormat(LocalSendReceiver.SafeFileName(f.FileName), out var fmt) && SupportedFormats.IsVideo(fmt));
    public int PhotoCount => Accepted.Count - VideoCount;
}

public sealed record LocalSendProgress(string SenderAlias, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal);

/// <summary>一次接收的结果。<see cref="Saved"/> 是新保存的照片 / 视频（实况视频也算一个）。</summary>
public sealed record LocalSendReceived(string SenderAlias, string Root, IReadOnlyList<string> Saved, int AlreadyThere, int Failed, bool Cancelled);

/// <summary>
/// LocalSend 接收的路由和会话（docs/design/localsend.md 3.1）。和传输无关：<see cref="HandleAsync"/> 处理一个请求。
/// 同时只有一个会话；收完（或取消、闲置太久）后按拍摄时间放进导入文件夹\yyyy\MM。
/// </summary>
public sealed class LocalSendReceiver : IDisposable
{
    public static readonly TimeSpan AskTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    private const int MaxJsonBytes = 16 * 1024 * 1024;   // 文件信息里可能带预览图（base64）

    private readonly Func<LocalSendDevice> _self;
    private readonly Func<string> _root;
    private readonly Func<LocalSendOffer, CancellationToken, Task<bool>> _ask;
    private readonly object _gate = new();
    private Session? _session;
    private bool _asking;
    private readonly Timer _idleTimer;

    /// <param name="self">我们自己的设备信息（register / info 回答用）。</param>
    /// <param name="importRoot">导入文件夹（每次会话开始时读）。</param>
    /// <param name="ask">问用户要不要接收；返回 true 接收。信任的设备直接返回 true。</param>
    public LocalSendReceiver(Func<LocalSendDevice> self, Func<string> importRoot, Func<LocalSendOffer, CancellationToken, Task<bool>> ask)
    {
        _self = self;
        _root = importRoot;
        _ask = ask;
        _idleTimer = new Timer(_ => ExpireIdle(DateTime.UtcNow), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public event Action<LocalSendProgress>? Progress;
    public event Action<LocalSendReceived>? Completed;
    /// <summary>有设备来 register（它们在找接收方）。</summary>
    public event Action<LocalSendDevice, IPAddress>? Registered;

    public bool IsReceiving { get { lock (_gate) return _session is not null; } }

    // ---------------- 路由 ----------------

    public async Task<MiniHttpResponse> HandleAsync(MiniHttpRequest req, CancellationToken ct)
    {
        if (!req.Path.StartsWith(LocalSendProtocol.ApiPrefix, StringComparison.Ordinal)) return MiniHttpResponse.Empty(404);
        var route = req.Path[LocalSendProtocol.ApiPrefix.Length..].TrimEnd('/');
        return (req.Method, route) switch
        {
            ("GET", "info") => MiniHttpResponse.Json(_self() with { Announce = null }),
            ("POST", "register") => await RegisterAsync(req, ct),
            ("POST", "prepare-upload") => await PrepareAsync(req, ct),
            ("POST", "upload") => await UploadAsync(req, ct),
            ("POST", "cancel") => Cancel(req),
            _ => MiniHttpResponse.Empty(404),
        };
    }

    private async Task<MiniHttpResponse> RegisterAsync(MiniHttpRequest req, CancellationToken ct)
    {
        var device = LocalSendProtocol.Parse<LocalSendDevice>(await req.ReadBodyAsync(MaxJsonBytes, ct));
        if (device is null) return MiniHttpResponse.Empty(400);
        Registered?.Invoke(device, req.RemoteAddress);
        return MiniHttpResponse.Json(_self() with { Announce = null });
    }

    private async Task<MiniHttpResponse> PrepareAsync(MiniHttpRequest req, CancellationToken ct)
    {
        var body = LocalSendProtocol.Parse<LocalSendPrepareUpload>(await req.ReadBodyAsync(MaxJsonBytes, ct));
        if (body is null || body.Files.Count == 0) return MiniHttpResponse.Empty(400);

        var accepted = new List<LocalSendFile>();
        var skipped = new List<LocalSendFile>();
        foreach (var (key, f) in body.Files)
        {
            var file = f with { Id = string.IsNullOrEmpty(f.Id) ? key : f.Id };
            if (file.Size >= 0 && SupportedFormats.TryGetFormat(SafeFileName(file.FileName), out _)) accepted.Add(file);
            else skipped.Add(file);
        }

        lock (_gate)
        {
            if (_session is not null || _asking) return MiniHttpResponse.Empty(409);
            if (accepted.Count == 0) return MiniHttpResponse.Empty(403);
            _asking = true;
        }

        var fingerprint = req.ClientCertificate is { } cert ? LocalSendCertificate.Fingerprint(cert) : body.Info.Fingerprint;
        var offer = new LocalSendOffer(body.Info, fingerprint, req.RemoteAddress, accepted, skipped);
        bool yes;
        try
        {
            using var askCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            askCts.CancelAfter(AskTimeout);
            yes = await _ask(offer, askCts.Token);
        }
        catch (OperationCanceledException) { yes = false; }
        catch (Exception) { yes = false; }

        lock (_gate)
        {
            _asking = false;
            if (!yes) return MiniHttpResponse.Empty(403);
            var session = new Session(_root(), body.Info.Alias, req.RemoteAddress, accepted);
            _session = session;
            return MiniHttpResponse.Json(new LocalSendPrepareUploadResponse
            {
                SessionId = session.Id,
                Files = session.Files.Values.ToDictionary(x => x.File.Id, x => x.Token),
            });
        }
    }

    private async Task<MiniHttpResponse> UploadAsync(MiniHttpRequest req, CancellationToken ct)
    {
        if (!req.Query.TryGetValue("sessionId", out var sid) || !req.Query.TryGetValue("fileId", out var fid)
            || !req.Query.TryGetValue("token", out var token))
            return MiniHttpResponse.Empty(400);

        Session session;
        FileState state;
        lock (_gate)
        {
            if (_session is not { } s || s.Id != sid || !s.Address.Equals(req.RemoteAddress) || s.Ended
                || !s.Files.TryGetValue(fid, out var st) || st.Token != token)
                return MiniHttpResponse.Empty(403);
            if (st.Status != FileStatus.Pending) return MiniHttpResponse.Empty(409);
            st.Status = FileStatus.Receiving;
            s.LastActivityUtc = DateTime.UtcNow;
            session = s;
            state = st;
        }

        int status;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Cancel.Token);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(state.StagedPath)!);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long written = 0;
            await using (var output = new FileStream(state.StagedPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buf = new byte[1 << 16];
                int n;
                while ((n = await req.Body.ReadAsync(buf, linked.Token)) > 0)
                {
                    await output.WriteAsync(buf.AsMemory(0, n), linked.Token);
                    hash.AppendData(buf, 0, n);
                    written += n;
                    session.Touch(n);
                    if (written > state.File.Size) break;
                }
            }
            if (written != state.File.Size) status = 400;
            else if (state.File.Sha256 is { Length: > 0 } expected
                     && !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase))
                status = 422;
            else status = 200;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            status = 500;
        }

        if (status != 200) TryDelete(state.StagedPath);
        bool finish;
        lock (_gate)
        {
            state.Status = status == 200 ? FileStatus.Done : FileStatus.Failed;
            session.LastActivityUtc = DateTime.UtcNow;
            finish = session.AllFinished && TryEnd(session);
        }
        Progress?.Invoke(session.Snapshot());
        if (finish) Finish(session, cancelled: false);
        return MiniHttpResponse.Empty(status);
    }

    private MiniHttpResponse Cancel(MiniHttpRequest req)
    {
        Session? session;
        lock (_gate)
        {
            session = _session;
            if (session is null || !req.Query.TryGetValue("sessionId", out var sid) || sid != session.Id
                || !session.Address.Equals(req.RemoteAddress))
                return MiniHttpResponse.Empty(403);
        }
        EndSession(session, cancelled: true);
        return MiniHttpResponse.Empty(200);
    }

    /// <summary>用户在 SmartPhoto 里点「停止」：已经收完整的照片保留。</summary>
    public void CancelCurrent()
    {
        Session? s;
        lock (_gate) s = _session;
        if (s is not null) EndSession(s, cancelled: true);
    }

    /// <summary>闲置太久（发送方断网、手机锁屏）的会话收尾。定时器调用；测试可以直接调。</summary>
    public void ExpireIdle(DateTime nowUtc)
    {
        Session? s;
        lock (_gate)
        {
            s = _session;
            if (s is null || s.Files.Values.Any(f => f.Status == FileStatus.Receiving) || nowUtc - s.LastActivityUtc < IdleTimeout) return;
        }
        EndSession(s, cancelled: true);
    }

    private void EndSession(Session session, bool cancelled)
    {
        session.Cancel.Cancel();   // 正在写的上传停下来（它们自己会把半截文件删掉）
        bool finish;
        lock (_gate)
        {
            foreach (var f in session.Files.Values.Where(f => f.Status == FileStatus.Pending)) f.Status = FileStatus.Failed;
            // 还有正在写的：等它们结束时（UploadAsync 里）再收尾
            finish = session.AllFinished && TryEnd(session);
            session.CancelledByUser |= cancelled;
            if (!finish) session.EndRequested = true;
        }
        if (finish) Finish(session, cancelled);
    }

    /// <summary>在锁里调用：标记会话结束，返回 true 表示由调用方收尾（只会有一个）。</summary>
    private bool TryEnd(Session session)
    {
        if (session.Ended) return false;
        session.Ended = true;
        if (ReferenceEquals(_session, session)) _session = null;
        return true;
    }

    // ---------------- 收尾：放进导入文件夹 ----------------

    private void Finish(Session session, bool cancelled)
    {
        LocalSendReceived result;
        try { result = Place(session, cancelled || session.CancelledByUser); }
        catch (Exception)
        {
            result = new LocalSendReceived(session.SenderAlias, session.Root, [], 0, session.Files.Count, cancelled);
        }
        finally
        {
            TryDeleteDirectory(session.StagingDir);
            TryDeleteEmptyDirectory(ImportPlanner.StagingRoot(session.Root));
        }
        Completed?.Invoke(result);
    }

    /// <summary>
    /// 收完整的文件按实况配对（同名的照片 + MOV）、读拍摄时间，用 <see cref="ImportPlanner.Place"/> 决定位置并移过去。
    /// </summary>
    private static LocalSendReceived Place(Session session, bool cancelled)
    {
        var done = session.Files.Values.Where(f => f.Status == FileStatus.Done).ToList();
        int failed = session.Files.Count - done.Count;
        var saved = new List<string>();
        int already = 0;

        var byStem = done.GroupBy(f => Path.GetFileNameWithoutExtension(f.SafeName), StringComparer.OrdinalIgnoreCase);
        foreach (var group in byStem)
        {
            var photos = group.Where(f => !f.IsVideo).ToList();
            var videos = group.Where(f => f.IsVideo).ToList();
            var pairs = new List<(FileState Main, FileState? Live)>();
            foreach (var p in photos)
            {
                var mov = videos.FirstOrDefault(v => v.Format == "mov");
                if (mov is not null) videos.Remove(mov);
                pairs.Add((p, mov));
            }
            pairs.AddRange(videos.Select(v => (v, (FileState?)null)));

            foreach (var (main, live) in pairs)
            {
                try
                {
                    var date = ImportRunner.ReadCaptureDate(main.StagedPath, main.IsVideo)
                               ?? main.File.Metadata?.Modified?.LocalDateTime
                               ?? DateTime.Now;
                    var placement = ImportPlanner.Place(session.Root, date, main.SafeName, main.File.Size, live?.SafeName,
                        p => File.Exists(p) ? new FileInfo(p).Length : null);
                    switch (placement)
                    {
                        case ImportPlacement.AlreadyThere:
                            already++;
                            break;
                        case ImportPlacement.Place place:
                            Directory.CreateDirectory(Path.GetDirectoryName(place.MainPath)!);
                            File.Move(main.StagedPath, place.MainPath);
                            if (live is not null && place.LiveVideoPath is not null) File.Move(live.StagedPath, place.LiveVideoPath);
                            saved.Add(place.MainPath);
                            break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                }
            }
        }
        return new LocalSendReceived(session.SenderAlias, session.Root, saved, already, failed, cancelled);
    }

    /// <summary>发送方给的文件名只取最后一段（可能带文件夹），去掉 Windows 不允许的字符。</summary>
    public static string SafeFileName(string? name)
    {
        var last = (name ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(last.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (clean.Length == 0 || clean is "." or "..") clean = "file";
        return clean.Length > 200 ? clean[..150] + clean[^50..] : clean;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (Exception) { }
    }

    private static void TryDeleteEmptyDirectory(string dir)
    {
        try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch (Exception) { }
    }

    public void Dispose()
    {
        _idleTimer.Dispose();
        CancelCurrent();
    }

    // ---------------- 会话 ----------------

    private enum FileStatus { Pending, Receiving, Done, Failed }

    private sealed class FileState
    {
        public required LocalSendFile File { get; init; }
        public required string Token { get; init; }
        public required string SafeName { get; init; }
        public required string Format { get; init; }
        public required string StagedPath { get; init; }
        public FileStatus Status { get; set; }
        public bool IsVideo => SupportedFormats.IsVideo(Format);
    }

    private sealed class Session
    {
        private long _bytesDone;

        public Session(string root, string alias, IPAddress address, IReadOnlyList<LocalSendFile> files)
        {
            Id = NewToken();
            Root = root;
            SenderAlias = alias;
            Address = address;
            StagingDir = ImportPlanner.StagingFolder(root, "ls-" + Id);
            int i = 0;
            foreach (var f in files)
            {
                var name = SafeFileName(f.FileName);
                SupportedFormats.TryGetFormat(name, out var fmt);
                Files[f.Id] = new FileState
                {
                    File = f, Token = NewToken(), SafeName = name, Format = fmt,
                    StagedPath = Path.Combine(StagingDir, $"{i++}{Path.GetExtension(name)}"),
                };
            }
            LastActivityUtc = DateTime.UtcNow;
        }

        public string Id { get; }
        public string Root { get; }
        public string SenderAlias { get; }
        public IPAddress Address { get; }
        public string StagingDir { get; }
        public Dictionary<string, FileState> Files { get; } = new(StringComparer.Ordinal);
        public CancellationTokenSource Cancel { get; } = new();
        public DateTime LastActivityUtc { get; set; }
        public bool Ended { get; set; }
        public bool EndRequested { get; set; }
        public bool CancelledByUser { get; set; }

        public bool AllFinished => Files.Values.All(f => f.Status is FileStatus.Done or FileStatus.Failed);

        public void Touch(int bytes) => Interlocked.Add(ref _bytesDone, bytes);

        public LocalSendProgress Snapshot() => new(SenderAlias,
            Files.Values.Count(f => f.Status is FileStatus.Done or FileStatus.Failed), Files.Count,
            Interlocked.Read(ref _bytesDone), Files.Values.Sum(f => f.File.Size));

        private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }
}
