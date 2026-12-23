using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.LocalSend;
using SmartPhoto.ViewModels;
using Windows.Security.Cryptography.DataProtection;

namespace SmartPhoto.Platform;

/// <summary>
/// LocalSend 接收（docs/design/localsend.md 3.2）：证书（用 Windows 数据保护加密存在应用数据里）、HTTPS 服务器、组播发现、信任的设备。
/// 事件在后台线程触发，界面自己切回 UI 线程。
/// </summary>
public sealed partial class LocalSendService : IDisposable
{
    private const string CertFileName = "localsend-cert.bin";

    private readonly string _dataDir;
    private System.Security.Cryptography.X509Certificates.X509Certificate2? _cert;
    private MiniHttpServer? _server;
    private LocalSendDiscovery? _discovery;
    private LocalSendReceiver? _receiver;

    public LocalSendService(string dataDir) => _dataDir = dataDir;

    /// <summary>手机上看到的名字。</summary>
    public static string Alias => $"SmartPhoto · {Environment.MachineName}";

    public bool IsRunning => _server is not null;

    /// <summary>设置页显示的状态（null = 关着）。</summary>
    public string? Status { get; private set; }

    public string? Fingerprint { get; private set; }

    public event Action? StatusChanged;
    public event Action<LocalSendProgress>? Progress;
    public event Action<LocalSendReceived>? Completed;

    /// <summary>问用户要不要接收（主窗口设置；后台线程调用）。没设置时一律拒绝。</summary>
    public Func<LocalSendOffer, CancellationToken, Task<bool>>? AskUser { get; set; }

    // ---------------- 开 / 关 ----------------

    /// <summary>开始接收。失败时返回原因（端口被占用之类），成功返回 null。</summary>
    public async Task<string?> StartAsync()
    {
        if (IsRunning) return null;
        try
        {
            _cert ??= await LoadOrCreateCertificateAsync();
            Fingerprint = LocalSendCertificate.Fingerprint(_cert);
            var self = Self();
            _receiver = new LocalSendReceiver(() => self, () => AppSettings.ImportRoot, AskAsync);
            _receiver.Progress += p => Progress?.Invoke(p);
            _receiver.Completed += r => Completed?.Invoke(r);
            _server = new MiniHttpServer(new IPEndPoint(IPAddress.Any, LocalSendProtocol.DefaultPort), _cert, _receiver.HandleAsync)
            {
                Log = App.LogCrash,
            };
            _server.Start();
            _discovery = new LocalSendDiscovery(() => self) { Log = (m, _) => System.Diagnostics.Debug.WriteLine(m) };
            // 端口被 Windows 预留时收不到组播，Start 会改成定时组播自己（不算错误，不写 crash.log）
            _discovery.Start();
            SetStatus(L($"正在接收：请在手机上的 LocalSend 中选择「{Alias}」"));
            return null;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            StopCore();
            return SetStatus(L($"端口 {LocalSendProtocol.DefaultPort} 已被占用：本机可能正在运行 LocalSend。请关闭后再重新打开此页面。"));
        }
        catch (Exception ex)
        {
            App.LogCrash("LocalSend 开始接收", ex);
            StopCore();
            return SetStatus(L($"无法开始接收：{ex.Message}"));
        }
    }

    public void Stop()
    {
        StopCore();
        SetStatus(null);
    }

    private void StopCore()
    {
        _discovery?.Dispose();
        _discovery = null;
        _server?.Dispose();
        _server = null;
        _receiver?.Dispose();
        _receiver = null;
    }

    /// <summary>「停止」：结束这次接收（已经收完整的保留）。</summary>
    public void CancelCurrent() => _receiver?.CancelCurrent();

    private string? SetStatus(string? status)
    {
        Status = status;
        StatusChanged?.Invoke();
        return status;
    }

    private static LocalSendDevice SelfWith(string fingerprint) => new()
    {
        Alias = Alias, DeviceModel = "Windows", DeviceType = "desktop", Fingerprint = fingerprint,
        Port = LocalSendProtocol.DefaultPort, Protocol = "https", Download = false,
    };

    private LocalSendDevice Self() => SelfWith(Fingerprint ?? "");

    // ---------------- 问用户 / 信任的设备 ----------------

    private async Task<bool> AskAsync(LocalSendOffer offer, CancellationToken ct)
    {
        if (IsTrusted(offer.SenderFingerprint)) return true;
        return AskUser is { } ask && await ask(offer, ct);
    }

    public static bool IsTrusted(string fingerprint) =>
        fingerprint.Length > 0 && AppSettings.LocalSendTrusted.ContainsKey(fingerprint);

    public static void Trust(string fingerprint, string alias)
    {
        if (fingerprint.Length == 0) return;
        var map = new Dictionary<string, string>(AppSettings.LocalSendTrusted, StringComparer.OrdinalIgnoreCase) { [fingerprint] = alias };
        AppSettings.LocalSendTrusted = map;
    }

    public static void Untrust(string fingerprint)
    {
        var map = new Dictionary<string, string>(AppSettings.LocalSendTrusted, StringComparer.OrdinalIgnoreCase);
        map.Remove(fingerprint);
        AppSettings.LocalSendTrusted = map;
    }

    // ---------------- 证书 ----------------

    /// <summary>读存着的证书（Windows 数据保护解密）；没有、坏了、快过期就新建一个存起来。</summary>
    private async Task<System.Security.Cryptography.X509Certificates.X509Certificate2> LoadOrCreateCertificateAsync()
    {
        var path = Path.Combine(_dataDir, CertFileName);
        if (File.Exists(path))
        {
            try
            {
                var provider = new DataProtectionProvider();
                var plain = await provider.UnprotectAsync((await File.ReadAllBytesAsync(path)).AsBuffer());
                var cert = LocalSendCertificate.Load(plain.ToArray());
                if (!LocalSendCertificate.NeedsRenewal(cert, DateTimeOffset.UtcNow)) return cert;
                cert.Dispose();
            }
            catch (Exception ex) { App.LogCrash("LocalSend 证书读不出来，重新生成", ex); }
        }
        var pfx = LocalSendCertificate.CreatePfx(DateTimeOffset.UtcNow);
        var protector = new DataProtectionProvider("LOCAL=user");
        var sealedBytes = await protector.ProtectAsync(pfx.AsBuffer());
        Directory.CreateDirectory(_dataDir);
        await File.WriteAllBytesAsync(path, sealedBytes.ToArray());
        return LocalSendCertificate.Load(pfx);
    }

    public void Dispose()
    {
        StopCore();
        _cert?.Dispose();
    }
}
