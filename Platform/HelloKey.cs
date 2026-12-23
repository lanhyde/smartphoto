using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using SmartPhoto.Core.Vault;
using Windows.Security.Credentials;
using Windows.Security.Cryptography;

namespace SmartPhoto.Platform;

/// <summary>
/// 私密相册的 Windows Hello 快速解锁（docs/design/private-album.md 2.2）：
/// 用 KeyCredentialManager 建一个只属于这个保险库的凭据，对固定的挑战签名（RSA PKCS#1 v1.5 签名是确定的）→ SHA-256 → 32 字节，
/// 用它包数据密钥。Hello 真的参与解密：凭据删了 / 换了，这一份就打不开（主密码、恢复密钥不受影响）。
/// </summary>
public static class HelloKey
{
    public enum Status { Ok, Canceled, NotFound, Unavailable, Failed }

    private static string CredentialName(string vaultId) => "SmartPhoto.PrivateAlbum." + vaultId;

    public static async Task<bool> IsSupportedAsync()
    {
        try { return await KeyCredentialManager.IsSupportedAsync(); }
        catch (Exception) { return false; }
    }

    /// <summary>新建（替换已有的）凭据并算出密钥。会弹出 Windows Hello。</summary>
    public static async Task<(Status Status, byte[]? Key)> CreateAsync(string vaultId)
    {
        try
        {
            var r = await KeyCredentialManager.RequestCreateAsync(CredentialName(vaultId), KeyCredentialCreationOption.ReplaceExisting);
            return r.Status == KeyCredentialStatus.Success ? await SignAsync(r.Credential, vaultId) : (Map(r.Status), null);
        }
        catch (Exception) { return (Status.Failed, null); }
    }

    /// <summary>打开已有的凭据并算出密钥。会弹出 Windows Hello。</summary>
    public static async Task<(Status Status, byte[]? Key)> GetAsync(string vaultId)
    {
        try
        {
            var r = await KeyCredentialManager.OpenAsync(CredentialName(vaultId));
            return r.Status == KeyCredentialStatus.Success ? await SignAsync(r.Credential, vaultId) : (Map(r.Status), null);
        }
        catch (Exception) { return (Status.Failed, null); }
    }

    public static async Task DeleteAsync(string vaultId)
    {
        try { await KeyCredentialManager.DeleteAsync(CredentialName(vaultId)); }
        catch (Exception) { }
    }

    private static async Task<(Status, byte[]?)> SignAsync(KeyCredential credential, string vaultId)
    {
        var challenge = CryptographicBuffer.CreateFromByteArray(PhotoVault.HelloChallenge(vaultId));
        var r = await credential.RequestSignAsync(challenge);
        if (r.Status != KeyCredentialStatus.Success) return (Map(r.Status), null);
        CryptographicBuffer.CopyToByteArray(r.Result, out byte[] signature);
        try { return (Status.Ok, SHA256.HashData(signature)); }
        finally { CryptographicOperations.ZeroMemory(signature); }
    }

    private static Status Map(KeyCredentialStatus s) => s switch
    {
        KeyCredentialStatus.UserCanceled => Status.Canceled,
        KeyCredentialStatus.NotFound => Status.NotFound,
        KeyCredentialStatus.UserPrefersPassword => Status.Canceled,
        KeyCredentialStatus.SecurityDeviceLocked => Status.Unavailable,
        _ => Status.Failed,
    };
}
