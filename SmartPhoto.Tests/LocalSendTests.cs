using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SmartPhoto.Core.LocalSend;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>LocalSend 接收（docs/design/localsend.md）。真的 TLS 连接，跑在本机回环上。</summary>
public sealed class LocalSendTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _root;
    private readonly X509Certificate2 _cert = LocalSendCertificate.Load(LocalSendCertificate.CreatePfx(DateTimeOffset.UtcNow));
    private readonly LocalSendReceiver _receiver;
    private readonly MiniHttpServer _server;
    private readonly HttpClient _phone;
    private readonly TaskCompletionSource<LocalSendReceived> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<LocalSendOffer, Task<bool>> _answer = _ => Task.FromResult(true);
    private LocalSendOffer? _lastOffer;

    public LocalSendTests()
    {
        _root = _dir.File("Imported");
        var self = new LocalSendDevice { Alias = "SmartPhoto · TEST", DeviceModel = "Windows", DeviceType = "desktop", Fingerprint = LocalSendCertificate.Fingerprint(_cert) };
        _receiver = new LocalSendReceiver(() => self, () => _root, (offer, _) => { _lastOffer = offer; return _answer(offer); });
        _receiver.Completed += r => _completed.TrySetResult(r);
        _server = new MiniHttpServer(new IPEndPoint(IPAddress.Loopback, 0), _cert, _receiver.HandleAsync);
        _server.Start();
        _phone = LocalSendDiscovery.CreateClient(LocalSendCertificate.Fingerprint(_cert));
        _phone.Timeout = TimeSpan.FromSeconds(20);
    }

    public void Dispose()
    {
        _phone.Dispose();
        _server.Dispose();
        _receiver.Dispose();
        _cert.Dispose();
        _dir.Dispose();
    }

    private string Url(string route) => $"https://127.0.0.1:{_server.Port}/api/localsend/v2/{route}";

    private static LocalSendFile File(string id, string name, byte[] data, bool withHash = true, DateTimeOffset? modified = null) => new()
    {
        Id = id, FileName = name, Size = data.Length, FileType = "image/jpeg",
        Sha256 = withHash ? Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() : null,
        Metadata = new LocalSendFileMetadata { Modified = modified ?? new DateTimeOffset(2025, 12, 24, 10, 0, 0, TimeSpan.Zero) },
    };

    private async Task<(HttpStatusCode Status, LocalSendPrepareUploadResponse? Body)> PrepareAsync(params LocalSendFile[] files)
    {
        var req = new LocalSendPrepareUpload
        {
            Info = new LocalSendDevice { Alias = "iPhone", DeviceModel = "iPhone", DeviceType = "mobile", Fingerprint = "PHONE" },
            Files = files.ToDictionary(f => f.Id),
        };
        using var content = new ByteArrayContent(LocalSendProtocol.Serialize(req));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var resp = await _phone.PostAsync(Url("prepare-upload"), content);
        var body = resp.StatusCode == HttpStatusCode.OK
            ? LocalSendProtocol.Parse<LocalSendPrepareUploadResponse>(await resp.Content.ReadAsByteArrayAsync()) : null;
        return (resp.StatusCode, body);
    }

    private async Task<HttpStatusCode> UploadAsync(string session, string fileId, string token, byte[] data, bool chunked = false)
    {
        HttpContent content = chunked ? new StreamContent(new NonSeekable(data)) : new ByteArrayContent(data);
        using (content)
        {
            using var resp = await _phone.PostAsync(Url($"upload?sessionId={session}&fileId={Uri.EscapeDataString(fileId)}&token={token}"), content);
            return resp.StatusCode;
        }
    }

    private static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 0xD9, 1, 2, 3];
    private static readonly byte[] Heic = Encoding.ASCII.GetBytes("not really a heic");
    private static readonly byte[] Mov = Encoding.ASCII.GetBytes("not really a mov, a bit longer");

    private string Month => Path.Combine(_root, "2025", "12");

    // ---------------- 证书 / 协议 ----------------

    [Fact]
    public void Fingerprint_MatchesOfficialImplementation()
    {
        // localsend/localsend packages/core/src/http/client/server_cert_verifier.rs 的测试证书和指纹
        const string pem = """
            -----BEGIN CERTIFICATE-----
            MIIDGTCCAgGgAwIBAgIBATANBgkqhkiG9w0BAQsFADBQMRcwFQYDVQQDEw5Mb2Nh
            bFNlbmQgVXNlcjEJMAcGA1UEChMAMQkwBwYDVQQLEwAxCTAHBgNVBAcTADEJMAcG
            A1UECBMAMQkwBwYDVQQGEwAwHhcNMjUwMjA5MDAwMzE0WhcNMzUwMjA3MDAwMzE0
            WjBQMRcwFQYDVQQDEw5Mb2NhbFNlbmQgVXNlcjEJMAcGA1UEChMAMQkwBwYDVQQL
            EwAxCTAHBgNVBAcTADEJMAcGA1UECBMAMQkwBwYDVQQGEwAwggEiMA0GCSqGSIb3
            DQEBAQUAA4IBDwAwggEKAoIBAQCL24MxhGfrdJm0Q8ZGiBkZ27ldcEChB4w7rSbJ
            yiKeosoNbJl2kyj5dZjfBhWGgDLGDMM5w+Mh/5SrWgTL/QrhbB+lsrxILLznWqBi
            R8wJP0P2YW9fBahQskJQcUXt/3jsCsMTWea4rWc3HZGh03bAkJfLM+PDSOfTpvAZ
            6DQSp9QLzC9bgVNnq3W0SvOZGpF0xRa4InCyTUgxsNsV4+GIrmN5w4EbRFVVYu7D
            5OS5fxNSCukiS0fb6oQzUp0vIAycvvWHHbAy8T6UMoUor2nfvNcryiaOX5WBMLyh
            yMZ5gMOyXjdm1bT1XSlvtXPYUzxvsGAzTqS8mXjw8h7mm5htAgMBAAEwDQYJKoZI
            hvcNAQELBQADggEBABZ+I7D6wkeSrsi1NBLP2zoZ5oGh+INNcGTravfOQHs4Fbas
            /CysaUYjsD3fmaDh4MxgWEqAmWnnBiojfpGX2SGuFqRBKyT9DgitBt0L7Ezg1k3h
            bfSiFW4hXWp75grVO8xfML7ZcWMlhKrOsOMUGiy1qs3qsyJ3w7B2Tz78HhXGO5dd
            jyPmZarhixKO92UpEvKGxjO0E/3UUNUzxKTAAgFfhKpuwHUgIijM/EppZtA8OcSh
            fEztiV0xKfcPVx4d6dqRt/NMElK1Ivw2vUuxTymphZkkFOzht9m73/kyKaeFp8Ij
            VRus1zGVD8IVpIdPMyz01WJyS7M0fWaHXKWo+Bo=
            -----END CERTIFICATE-----
            """;
        using var cert = X509Certificate2.CreateFromPem(pem);
        Assert.Equal("4BADDE53A7F7CDEEED93189FD898E02BF6B4806CA4C05DE0ACE08319B86552FA", LocalSendCertificate.Fingerprint(cert));
    }

    [Fact]
    public void Certificate_SelfSignedRsa2048_TenYears()
    {
        Assert.True(_cert.HasPrivateKey);
        Assert.Equal(2048, _cert.GetRSAPublicKey()!.KeySize);
        Assert.Equal(_cert.Subject, _cert.Issuer);
        Assert.InRange((_cert.NotAfter - _cert.NotBefore).TotalDays, 3600, 3700);
        Assert.False(LocalSendCertificate.NeedsRenewal(_cert, DateTimeOffset.UtcNow));
        Assert.True(LocalSendCertificate.NeedsRenewal(_cert, DateTimeOffset.UtcNow.AddYears(10)));
        Assert.Matches("^[0-9A-F]{64}$", LocalSendCertificate.Fingerprint(_cert));
    }

    [Fact]
    public void Dto_ParsesProtocolExample()
    {
        var json = """
            {"info":{"alias":"Nice Orange","version":"2.0","deviceModel":"Samsung","deviceType":"mobile","fingerprint":"random string","port":53317,"protocol":"https","download":true},
             "files":{"some file id":{"id":"some file id","fileName":"my image.png","size":324242,"fileType":"image/jpeg","sha256":"abc","preview":"*preview data*",
                                      "metadata":{"modified":"2021-01-01T12:34:56Z","accessed":"2021-01-01T12:34:56Z"}},
                      "another file id":{"id":"another file id","fileName":"another image.jpg","size":1234,"fileType":"image/jpeg"}}}
            """;
        var p = LocalSendProtocol.Parse<LocalSendPrepareUpload>(Encoding.UTF8.GetBytes(json))!;
        Assert.Equal("Nice Orange", p.Info.Alias);
        Assert.Equal(2, p.Files.Count);
        Assert.Equal(324242, p.Files["some file id"].Size);
        Assert.Equal(new DateTimeOffset(2021, 1, 1, 12, 34, 56, TimeSpan.Zero), p.Files["some file id"].Metadata!.Modified);
        Assert.Null(p.Files["another file id"].Metadata);

        var self = Encoding.UTF8.GetString(LocalSendProtocol.Serialize(new LocalSendDevice { Alias = "A", Fingerprint = "F" }));
        Assert.Contains("\"alias\":\"A\"", self);
        Assert.Contains("\"protocol\":\"https\"", self);
        Assert.DoesNotContain("announce", self);   // null 不写
    }

    [Theory]
    [InlineData("IMG_0001.HEIC", "IMG_0001.HEIC")]
    [InlineData("DCIM/100APPLE/IMG_0001.JPG", "IMG_0001.JPG")]
    [InlineData(@"..\..\evil.jpg", "evil.jpg")]
    [InlineData("a:b*c?.jpg", "a_b_c_.jpg")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    public void SafeFileName(string input, string expected) => Assert.Equal(expected, LocalSendReceiver.SafeFileName(input));

    [Fact]
    public void Discovery_IgnoresSelfAndOldVersions()
    {
        Assert.True(LocalSendDiscovery.ShouldRespond(new LocalSendDevice { Fingerprint = "P", Version = "2.0", Announce = true }, "ME", out var a) && a);
        Assert.True(LocalSendDiscovery.ShouldRespond(new LocalSendDevice { Fingerprint = "P", Version = "2.1", Announce = false }, "ME", out a) && !a);
        Assert.False(LocalSendDiscovery.ShouldRespond(new LocalSendDevice { Fingerprint = "me", Version = "2.1", Announce = true }, "ME", out _));
        Assert.False(LocalSendDiscovery.ShouldRespond(new LocalSendDevice { Fingerprint = "P", Version = "1.0", Announce = true }, "ME", out _));
    }

    [Fact]
    public async Task Discovery_PortUnavailable_AnnouncesPeriodically()
    {
        // 端口被占（Windows 预留端口时报 10013，被别的程序独占时报 10048）：不抛异常，改成定时组播自己
        using var holder = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp)
        { ExclusiveAddressUse = true };
        holder.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)holder.LocalEndPoint!).Port;

        using var d = new LocalSendDiscovery(() => new LocalSendDevice { Alias = "T", Fingerprint = "T", Version = "2.1" }, port)
        { AnnounceInterval = TimeSpan.FromMilliseconds(50) };
        d.Start();
        Assert.False(d.CanListen);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (d.Announcements < 3 && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(d.Announcements >= 3, $"只组播了 {d.Announcements} 轮");
    }

    [Fact]
    public void Discovery_FreePort_Listens()
    {
        using var probe = new System.Net.Sockets.UdpClient(0);
        var port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        probe.Dispose();
        using var d = new LocalSendDiscovery(() => new LocalSendDevice { Alias = "T", Fingerprint = "T", Version = "2.1" }, port);
        d.Start();
        Assert.True(d.CanListen);
    }

    // ---------------- HTTP ----------------

    [Fact]
    public async Task Http_ChunkedBodyAndQuery()
    {
        var raw = "4\r\nWiki\r\n5;ext=1\r\npedia\r\n0\r\n\r\n"u8.ToArray();
        var req = MiniHttpServer.ParseHead("POST /api/localsend/v2/upload?sessionId=a%20b&fileId=1 HTTP/1.1\r\nTransfer-Encoding: chunked\r\nHost: x",
            raw[..3], new MemoryStream(raw[3..]), IPAddress.Loopback, null);
        Assert.Equal("POST", req.Method);
        Assert.Equal("/api/localsend/v2/upload", req.Path);
        Assert.Equal("a b", req.Query["sessionId"]);
        Assert.Equal("Wikipedia", Encoding.ASCII.GetString(await req.ReadBodyAsync(100, CancellationToken.None)));
    }

    [Theory]
    [InlineData("GARBAGE")]
    [InlineData("GET / HTTP/2")]
    [InlineData("GET / HTTP/1.1\r\nno-colon")]
    [InlineData("POST / HTTP/1.1\r\nContent-Length: -5")]
    public void Http_BadRequests(string head) =>
        Assert.Equal(400, Assert.Throws<MiniHttpException>(() => MiniHttpServer.ParseHead(head, [], Stream.Null, IPAddress.Loopback, null)).Status);

    [Fact]
    public async Task Info_And_Register_OverTls()
    {
        var info = LocalSendProtocol.Parse<LocalSendDevice>(await _phone.GetByteArrayAsync(Url("info")))!;
        Assert.Equal("SmartPhoto · TEST", info.Alias);
        Assert.Equal(LocalSendCertificate.Fingerprint(_cert), info.Fingerprint);
        Assert.Null(info.Announce);

        LocalSendDevice? registered = null;
        _receiver.Registered += (d, _) => registered = d;
        var discovery = new LocalSendDiscovery(() => new LocalSendDevice { Alias = "Phone", Fingerprint = "PHONE" });
        Assert.True(await discovery.RespondAsync(info with { Port = _server.Port }, IPAddress.Loopback));
        Assert.Equal("Phone", registered!.Alias);
    }

    [Fact]
    public async Task WrongFingerprint_RefusesConnection()
    {
        using var other = LocalSendDiscovery.CreateClient(new string('0', 64));
        await Assert.ThrowsAsync<HttpRequestException>(() => other.GetAsync(Url("info")));
    }

    // ---------------- 接收 ----------------

    [Fact]
    public async Task Receive_PhotosOnly_LivePairStaysTogether_LandsInMonthFolder()
    {
        var (status, prep) = await PrepareAsync(
            File("a", "IMG_0001.HEIC", Heic), File("b", "IMG_0001.MOV", Mov),
            File("c", "DSC_0002.JPG", Jpg, withHash: false), File("d", "notes.pdf", [1, 2, 3]));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["a", "b", "c"], prep!.Files.Keys.Order());   // PDF 不收
        Assert.Equal(3, _lastOffer!.Accepted.Count);
        Assert.Equal("notes.pdf", Assert.Single(_lastOffer.Skipped).FileName);
        Assert.Equal((2, 1), (_lastOffer.PhotoCount, _lastOffer.VideoCount));

        // 并行上传，c 用 chunked
        var results = await Task.WhenAll(
            UploadAsync(prep.SessionId, "a", prep.Files["a"], Heic),
            UploadAsync(prep.SessionId, "b", prep.Files["b"], Mov),
            UploadAsync(prep.SessionId, "c", prep.Files["c"], Jpg, chunked: true));
        Assert.All(results, s => Assert.Equal(HttpStatusCode.OK, s));

        var done = await _completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, done.Saved.Count);   // 实况照片算一个
        Assert.False(done.Cancelled);
        Assert.Equal(Heic, System.IO.File.ReadAllBytes(Path.Combine(Month, "IMG_0001.HEIC")));
        Assert.Equal(Mov, System.IO.File.ReadAllBytes(Path.Combine(Month, "IMG_0001.MOV")));
        Assert.Equal(Jpg, System.IO.File.ReadAllBytes(Path.Combine(Month, "DSC_0002.JPG")));
        Assert.False(Directory.Exists(Path.Combine(_root, ".smartphoto-import")));   // 临时目录清掉了
        Assert.False(_receiver.IsReceiving);
    }

    [Fact]
    public async Task SameNameDifferentSize_GetsSuffix_SameSize_NotDuplicated()
    {
        Directory.CreateDirectory(Month);
        System.IO.File.WriteAllBytes(Path.Combine(Month, "A.JPG"), [9, 9]);          // 不同大小
        System.IO.File.WriteAllBytes(Path.Combine(Month, "B.JPG"), Jpg);             // 同样大小
        var (_, prep) = await PrepareAsync(File("1", "A.JPG", Jpg), File("2", "B.JPG", Jpg));
        await UploadAsync(prep!.SessionId, "1", prep.Files["1"], Jpg);
        await UploadAsync(prep.SessionId, "2", prep.Files["2"], Jpg);
        var done = await _completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([Path.Combine(Month, "A (1).JPG")], done.Saved);
        Assert.Equal(1, done.AlreadyThere);
    }

    [Fact]
    public async Task Declined_Is403_AndNothingToReceive_Is403()
    {
        _answer = _ => Task.FromResult(false);
        Assert.Equal(HttpStatusCode.Forbidden, (await PrepareAsync(File("1", "A.JPG", Jpg))).Status);
        _answer = _ => Task.FromResult(true);
        Assert.Equal(HttpStatusCode.Forbidden, (await PrepareAsync(File("1", "a.zip", Jpg))).Status);
        Assert.False(_receiver.IsReceiving);
    }

    [Fact]
    public async Task SecondSender_IsBusy409_WhileAskingAndReceiving()
    {
        var gate = new TaskCompletionSource<bool>();
        _answer = _ => gate.Task;
        var first = PrepareAsync(File("1", "A.JPG", Jpg));
        await Task.Delay(300);
        Assert.Equal(HttpStatusCode.Conflict, (await PrepareAsync(File("2", "B.JPG", Jpg))).Status);   // 还在问
        gate.SetResult(true);
        Assert.Equal(HttpStatusCode.OK, (await first).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await PrepareAsync(File("2", "B.JPG", Jpg))).Status);   // 正在收
    }

    [Fact]
    public async Task BadToken403_BadHash422_DuplicateUpload409()
    {
        var (_, prep) = await PrepareAsync(File("1", "A.JPG", Jpg), File("2", "B.JPG", Jpg));
        Assert.Equal(HttpStatusCode.Forbidden, await UploadAsync(prep!.SessionId, "1", "wrong", Jpg));
        Assert.Equal(HttpStatusCode.Forbidden, await UploadAsync("nosession", "1", prep.Files["1"], Jpg));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await UploadAsync(prep.SessionId, "1", prep.Files["1"], [0xFF, 0xD8, 0xFF, 0xD9, 9, 9, 9]));
        Assert.Equal(HttpStatusCode.Conflict, await UploadAsync(prep.SessionId, "1", prep.Files["1"], Jpg));   // 已经失败过
        Assert.Equal(HttpStatusCode.OK, await UploadAsync(prep.SessionId, "2", prep.Files["2"], Jpg));
        var done = await _completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([Path.Combine(Month, "B.JPG")], done.Saved);
        Assert.Equal(1, done.Failed);
        Assert.False(System.IO.File.Exists(Path.Combine(Month, "A.JPG")));
    }

    [Fact]
    public async Task Cancel_KeepsFinishedFiles()
    {
        var (_, prep) = await PrepareAsync(File("1", "A.JPG", Jpg), File("2", "B.JPG", Jpg));
        await UploadAsync(prep!.SessionId, "1", prep.Files["1"], Jpg);
        using (var resp = await _phone.PostAsync(Url($"cancel?sessionId={prep.SessionId}"), null)) Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var done = await _completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(done.Cancelled);
        Assert.Equal([Path.Combine(Month, "A.JPG")], done.Saved);
        Assert.Equal(HttpStatusCode.Forbidden, await UploadAsync(prep.SessionId, "2", prep.Files["2"], Jpg));
    }

    [Fact]
    public async Task IdleSession_ExpiresAndFrees()
    {
        var (_, prep) = await PrepareAsync(File("1", "A.JPG", Jpg));
        _receiver.ExpireIdle(DateTime.UtcNow);   // 还没到时间：不动
        Assert.True(_receiver.IsReceiving);
        _receiver.ExpireIdle(DateTime.UtcNow + LocalSendReceiver.IdleTimeout + TimeSpan.FromSeconds(1));
        var done = await _completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(done.Saved);
        Assert.False(_receiver.IsReceiving);
        Assert.Equal(HttpStatusCode.OK, (await PrepareAsync(File("2", "B.JPG", Jpg))).Status);
    }

    /// <summary>不能 seek 的流：HttpClient 用 chunked 发。</summary>
    private sealed class NonSeekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
}
