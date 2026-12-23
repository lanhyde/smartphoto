using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SmartPhoto.Core.LocalSend;

/// <summary>一个请求。<see cref="Body"/> 是流式的（上传的照片不进内存），只能读一遍。</summary>
public sealed class MiniHttpRequest
{
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required IReadOnlyDictionary<string, string> Query { get; init; }
    public required IReadOnlyDictionary<string, string> Headers { get; init; }
    public required IPAddress RemoteAddress { get; init; }
    /// <summary>对方在 TLS 里出示的证书（LocalSend 官方客户端会出示）；没有、或者不是 HTTPS 时 null。</summary>
    public X509Certificate? ClientCertificate { get; init; }
    public required Stream Body { get; init; }

    public async Task<byte[]> ReadBodyAsync(int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await Body.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > maxBytes) throw new MiniHttpException(413, "body too large");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}

public sealed record MiniHttpResponse(int Status, byte[]? Body = null, string ContentType = "application/json")
{
    public static MiniHttpResponse Empty(int status) => new(status);
    public static MiniHttpResponse Json<T>(T value) => new(200, LocalSendProtocol.Serialize(value));
}

public sealed class MiniHttpException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// 给 LocalSend 接收用的小 HTTP/1.1 服务器（docs/design/localsend.md 3.1）：TcpListener + 可选的 SslStream。
/// 每个连接处理一个请求，回完就关（Connection: close）。body 支持 Content-Length 和 chunked。
/// </summary>
public sealed class MiniHttpServer : IDisposable
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxConnections = 32;
    private static readonly TimeSpan s_headerTimeout = TimeSpan.FromSeconds(30);

    private readonly TcpListener _listener;
    private readonly X509Certificate2? _certificate;
    private readonly Func<MiniHttpRequest, CancellationToken, Task<MiniHttpResponse>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _slots = new(MaxConnections);
    private Task? _accepting;

    /// <param name="certificate">带私钥的服务器证书；null = 明文 HTTP（测试用）。</param>
    public MiniHttpServer(IPEndPoint endpoint, X509Certificate2? certificate,
        Func<MiniHttpRequest, CancellationToken, Task<MiniHttpResponse>> handler)
    {
        _listener = new TcpListener(endpoint);
        _certificate = certificate;
        _handler = handler;
    }

    /// <summary>出错（处理请求时的异常）时调用，记日志用。</summary>
    public Action<string, Exception?>? Log { get; set; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>开始监听。端口被占用时抛 SocketException（AddressAlreadyInUse）。</summary>
    public void Start()
    {
        // 不和别的程序共用端口（比如开着的官方 LocalSend）：占用时直接失败
        _listener.ExclusiveAddressUse = true;
        _listener.Start();
        _accepting = AcceptLoopAsync(_cts.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException ex) { Log?.Invoke("LocalSend 接受连接失败", ex); continue; }

            if (!await _slots.WaitAsync(0, ct))
            {
                client.Dispose();   // 连接太多：直接关掉
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleConnectionAsync(client, ct); }
                catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or OperationCanceledException or ObjectDisposedException) { }
                catch (Exception ex) { Log?.Invoke("LocalSend 处理连接出错", ex); }
                finally
                {
                    client.Dispose();
                    _slots.Release();
                }
            }, CancellationToken.None);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        Stream stream = client.GetStream();
        X509Certificate? clientCert = null;

        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(s_headerTimeout);
        if (_certificate is not null)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            stream = ssl;
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificate,
                // 请求客户端证书（用它的指纹认设备），但不强制、不验证链：LocalSend 都是自签名的
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, headerCts.Token);
            clientCert = ssl.RemoteCertificate;
        }

        await using (stream)
        {
            var (head, leftover) = await ReadHeadAsync(stream, headerCts.Token);
            MiniHttpResponse response;
            try
            {
                var request = ParseHead(head, leftover, stream, remote, clientCert);
                response = await _handler(request, ct);
            }
            catch (MiniHttpException ex)
            {
                response = MiniHttpResponse.Empty(ex.Status);
            }
            await WriteResponseAsync(stream, response, ct);
        }
    }

    /// <summary>读到空行为止。返回头（不含空行）和多读进来的 body 开头。</summary>
    private static async Task<(string Head, byte[] Leftover)> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        var acc = new MemoryStream();
        while (true)
        {
            int n = await stream.ReadAsync(buf, ct);
            if (n == 0) throw new IOException("connection closed before headers");
            acc.Write(buf, 0, n);
            var data = acc.GetBuffer().AsSpan(0, (int)acc.Length);
            int end = data.IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                var head = Encoding.ASCII.GetString(data[..end]);
                var leftover = data[(end + 4)..].ToArray();
                return (head, leftover);
            }
            if (acc.Length > MaxHeaderBytes) throw new MiniHttpException(431, "headers too large");
        }
    }

    /// <summary>解析请求行和头（单独拿出来方便测试）。</summary>
    public static MiniHttpRequest ParseHead(string head, byte[] leftover, Stream stream, IPAddress remote, X509Certificate? clientCert)
    {
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) throw new MiniHttpException(400, "bad request line");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) throw new MiniHttpException(400, "bad header");
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var target = parts[1];
        int q = target.IndexOf('?');
        var path = q < 0 ? target : target[..q];
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (q >= 0)
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
                var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                query[key] = value;
            }

        Stream body;
        if (headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            body = new ChunkedReadStream(new PrefixedStream(leftover, stream));
        else if (headers.TryGetValue("Content-Length", out var cl))
        {
            if (!long.TryParse(cl, out var length) || length < 0) throw new MiniHttpException(400, "bad content-length");
            body = new LengthLimitedStream(new PrefixedStream(leftover, stream), length);
        }
        else body = new LengthLimitedStream(Stream.Null, 0);

        return new MiniHttpRequest
        {
            Method = parts[0].ToUpperInvariant(),
            Path = Uri.UnescapeDataString(path),
            Query = query,
            Headers = headers,
            RemoteAddress = remote,
            ClientCertificate = clientCert,
            Body = body,
        };
    }

    private static async Task WriteResponseAsync(Stream stream, MiniHttpResponse r, CancellationToken ct)
    {
        var body = r.Body ?? [];
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {r.Status} {Reason(r.Status)}\r\n");
        if (body.Length > 0) sb.Append($"Content-Type: {r.ContentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
        if (body.Length > 0) await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden",
        404 => "Not Found", 409 => "Conflict", 413 => "Payload Too Large", 422 => "Unprocessable Entity",
        429 => "Too Many Requests", 431 => "Request Header Fields Too Large", _ => "Error",
    };

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
        _listener.Dispose();
    }
}

/// <summary>先读完 <c>prefix</c>，再读里面的流。</summary>
internal sealed class PrefixedStream(byte[] prefix, Stream inner) : Stream
{
    private int _pos;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_pos < prefix.Length)
        {
            int n = Math.Min(buffer.Length, prefix.Length - _pos);
            prefix.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        return inner.Read(buffer);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_pos < prefix.Length) return Read(buffer.Span);
        return await inner.ReadAsync(buffer, ct);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>只读 <c>length</c> 个字节（Content-Length）；连接提前断了抛 IOException。</summary>
internal sealed class LengthLimitedStream(Stream inner, long length) : Stream
{
    private long _left = length;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_left == 0) return 0;
        if (buffer.Length > _left) buffer = buffer[..(int)_left];
        int n = await inner.ReadAsync(buffer, ct);
        if (n == 0) throw new IOException("connection closed before end of body");
        _left -= n;
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => length - _left; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>HTTP/1.1 chunked 解码（不支持 trailer 以外的扩展；chunk 扩展忽略）。</summary>
internal sealed class ChunkedReadStream(Stream inner) : Stream
{
    private long _chunkLeft;
    private bool _done;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_done || buffer.Length == 0) return 0;
        if (_chunkLeft == 0)
        {
            var line = await ReadLineAsync(ct);
            int semi = line.IndexOf(';');
            if (semi >= 0) line = line[..semi];
            if (!long.TryParse(line.Trim(), System.Globalization.NumberStyles.HexNumber, null, out _chunkLeft) || _chunkLeft < 0)
                throw new IOException("bad chunk size");
            if (_chunkLeft == 0)
            {
                // trailer：读到空行
                while ((await ReadLineAsync(ct)).Length > 0) { }
                _done = true;
                return 0;
            }
        }
        if (buffer.Length > _chunkLeft) buffer = buffer[..(int)_chunkLeft];
        int n = await inner.ReadAsync(buffer, ct);
        if (n == 0) throw new IOException("connection closed inside chunk");
        _chunkLeft -= n;
        if (_chunkLeft == 0 && (await ReadLineAsync(ct)).Length != 0) throw new IOException("missing CRLF after chunk");
        return n;
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await inner.ReadAsync(one, ct) == 0) throw new IOException("connection closed in chunk header");
            if (one[0] == '\n') return sb.ToString().TrimEnd('\r');
            if (sb.Length > 1024) throw new IOException("chunk header too long");
            sb.Append((char)one[0]);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
