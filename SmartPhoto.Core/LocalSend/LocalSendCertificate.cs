using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SmartPhoto.Core.LocalSend;

/// <summary>
/// LocalSend 用的自签名证书（docs/design/localsend.md 2）。和官方一样：RSA 2048、自签名、日期有效即可；
/// 设备「指纹」是证书 DER 的 SHA-256（大写十六进制），发送方在 TLS 握手时用它确认连的是对的设备。
/// 证书要存下来（指纹不变，手机才能记住这台电脑）。
/// </summary>
public static class LocalSendCertificate
{
    /// <summary>新证书，导出成 PFX（没有密码；调用方加密保存）。</summary>
    public static byte[] CreatePfx(DateTimeOffset now)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=SmartPhoto", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        return cert.Export(X509ContentType.Pfx);
    }

    /// <summary>
    /// 从 PFX 读回带私钥的证书，可以给 SslStream 当服务器证书。
    /// Windows 的 SChannel 不接受「临时」私钥，所以不用 EphemeralKeySet。
    /// </summary>
    public static X509Certificate2 Load(byte[] pfx) => X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);

    public static string Fingerprint(X509Certificate cert) => Fingerprint(cert.GetRawCertData());

    public static string Fingerprint(byte[] der) => Convert.ToHexString(SHA256.HashData(der));

    /// <summary>证书还能用多久；快过期（不到 30 天）时重新生成。</summary>
    public static bool NeedsRenewal(X509Certificate2 cert, DateTimeOffset now) =>
        cert.NotAfter.ToUniversalTime() < now.UtcDateTime.AddDays(30) || cert.NotBefore.ToUniversalTime() > now.UtcDateTime;
}
