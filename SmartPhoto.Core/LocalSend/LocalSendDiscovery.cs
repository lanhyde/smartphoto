using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;

namespace SmartPhoto.Core.LocalSend;

/// <summary>
/// LocalSend 的发现（docs/design/localsend.md 2）：在每个 IPv4 网卡上加入组播 224.0.0.167:53317。
///  - 开始时组播一次自己的信息（announce = true），开着 LocalSend 的手机会来 register；
///  - 收到别人的 announce = true（手机打开「发送」页时）：POST 它的 /register 回应；不通再组播 announce = false。
/// </summary>
public sealed class LocalSendDiscovery : IDisposable
{
    private static readonly IPAddress s_group = IPAddress.Parse(LocalSendProtocol.MulticastAddress);

    private readonly Func<LocalSendDevice> _self;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _listener;

    public LocalSendDiscovery(Func<LocalSendDevice> self, int port = LocalSendProtocol.DefaultPort)
    {
        _self = self;
        _port = port;
    }

    public Action<string, Exception?>? Log { get; set; }

    /// <summary>发现了别的设备（手机）。</summary>
    public event Action<LocalSendDevice, IPAddress>? Seen;

    /// <summary>
    /// 能不能收到别人的组播。收不到时（端口 53317 被 Windows 预留：Hyper-V / WinNAT 开机时会保留几段 UDP 端口，
    /// 绑定时报 10013；或者被别的程序独占）照样能用：我们定时组播自己，手机收到后来 register。
    /// </summary>
    public bool CanListen { get; private set; }

    /// <summary>收不到组播时，多久重新组播一次自己（手机打开「接收方」列表时就能看到我们）。</summary>
    public TimeSpan AnnounceInterval { get; init; } = TimeSpan.FromSeconds(5);

    private int _announcements;

    /// <summary>组播过几轮（测试用）。</summary>
    public int Announcements => Volatile.Read(ref _announcements);

    public void Start()
    {
        var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
            CanListen = true;
        }
        catch (SocketException ex)
        {
            udp.Dispose();
            Log?.Invoke($"LocalSend：UDP 端口 {_port} 无法绑定（{ex.SocketErrorCode}），改为定时组播", ex);
        }
        if (CanListen)
        {
            foreach (var local in LocalAddresses())
            {
                try { udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(s_group, local)); }
                catch (SocketException ex) { Log?.Invoke($"LocalSend：{local} 加入组播失败", ex); }
            }
            _listener = udp;
            _ = ListenAsync(udp, _cts.Token);
            _ = AnnounceAsync(announce: true);
        }
        else _ = AnnounceLoopAsync(_cts.Token);
    }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await AnnounceAsync(announce: true);
                await Task.Delay(AnnounceInterval, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>在每个网卡上组播自己的信息。</summary>
    public async Task AnnounceAsync(bool announce)
    {
        Interlocked.Increment(ref _announcements);
        var bytes = LocalSendProtocol.Serialize(_self() with { Announce = announce });
        foreach (var local in LocalAddresses())
        {
            try
            {
                using var sender = new UdpClient(new IPEndPoint(local, 0));
                sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                await sender.SendAsync(bytes, new IPEndPoint(s_group, _port));
            }
            catch (SocketException ex) { Log?.Invoke($"LocalSend：从 {local} 组播失败", ex); }
        }
    }

    private async Task ListenAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult msg;
            try { msg = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }

            var device = LocalSendProtocol.Parse<LocalSendDevice>(msg.Buffer);
            if (device is null || !ShouldRespond(device, _self().Fingerprint, out var isAnnounce)) continue;
            Seen?.Invoke(device, msg.RemoteEndPoint.Address);
            if (isAnnounce) _ = RespondAsync(device, msg.RemoteEndPoint.Address);
        }
    }

    /// <summary>不是自己发的、版本是 2.x 才理会；<paramref name="announce"/>：对方要不要我们回应。</summary>
    public static bool ShouldRespond(LocalSendDevice device, string selfFingerprint, out bool announce)
    {
        announce = device.Announce == true;
        if (string.Equals(device.Fingerprint, selfFingerprint, StringComparison.OrdinalIgnoreCase)) return false;
        return device.Version.StartsWith("2.", StringComparison.Ordinal) || device.Version == "2";
    }

    /// <summary>回应一个 announce：先 POST 它的 /register（HTTPS 时核对证书指纹），不通再组播 announce = false。</summary>
    public async Task<bool> RespondAsync(LocalSendDevice device, IPAddress address)
    {
        try
        {
            using var http = CreateClient(device.Protocol == "https" ? device.Fingerprint : null);
            var url = $"{(device.Protocol == "https" ? "https" : "http")}://{Host(address)}:{device.Port}{LocalSendProtocol.ApiPrefix}register";
            using var content = new ByteArrayContent(LocalSendProtocol.Serialize(_self() with { Announce = null }));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using var resp = await http.PostAsync(url, content, _cts.Token);
            if (resp.IsSuccessStatusCode) return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
        await AnnounceAsync(announce: false);
        return false;
    }

    /// <summary>连别的 LocalSend 设备用的 HttpClient：自签名证书，按指纹认（<paramref name="fingerprint"/> null = 不核对）。</summary>
    public static HttpClient CreateClient(string? fingerprint) => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(3),
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, cert, _, _) =>
                cert is not null && (fingerprint is null
                    || string.Equals(LocalSendCertificate.Fingerprint(cert), fingerprint, StringComparison.OrdinalIgnoreCase)),
        },
    }) { Timeout = TimeSpan.FromSeconds(5) };

    private static string Host(IPAddress a) => a.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{a}]" : a.ToString();

    /// <summary>开着的、能组播的 IPv4 网卡地址（不含回环）。</summary>
    public static IReadOnlyList<IPAddress> LocalAddresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || !ni.SupportsMulticast
                    || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address)
                        && !ua.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        list.Add(ua.Address);
            }
        }
        catch (NetworkInformationException) { }
        return list;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener?.Dispose();
    }
}
