using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace SmartPhoto.Core.Vault;

/// <summary>保险库文件坏了、被改过，或者密钥不对（GCM 校验不过）。</summary>
public sealed class VaultCryptoException(string message) : Exception(message);

/// <summary>Argon2id 的参数（docs/design/private-album.md 2.2）。存在 vault.json 里，以后可以调。</summary>
public sealed record KdfParams(int MemoryKiB = 64 * 1024, int Iterations = 3, int Parallelism = 4)
{
    public static readonly KdfParams Default = new();
}

/// <summary>用一个密钥包起来的另一个密钥（AES-256-GCM）。</summary>
public sealed record WrappedKey(byte[] Nonce, byte[] Ciphertext, byte[] Tag);

/// <summary>
/// 保险库的密钥（docs/design/private-album.md 2.2）：
///  - 数据密钥（DEK）随机 32 字节，加密所有文件；
///  - 主密码经 Argon2id 得到 32 字节，包 DEK；
///  - 恢复密钥随机 32 字节，直接包 DEK（本身就有 256 位熵）；
///  - 包的时候 AAD 写上保险库 id 和用途，一份不能挪去当另一份用。
/// </summary>
public static class VaultKeys
{
    public const int KeySize = 32;
    private const int NonceSize = 12, TagSize = 16;

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeySize);

    /// <summary>主密码 → 32 字节（Argon2id）。密码先做 Unicode NFC 规范化：同样的字在不同输入法下字节一样。</summary>
    public static byte[] DerivePasswordKey(string password, byte[] salt, KdfParams p)
    {
        var bytes = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        try
        {
            using var argon = new Argon2id(bytes)
            {
                Salt = salt,
                DegreeOfParallelism = p.Parallelism,
                Iterations = p.Iterations,
                MemorySize = p.MemoryKiB,
            };
            return argon.GetBytes(KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>包起来时的附加数据：保险库 id + 用途（password / recovery / hello）。</summary>
    public static byte[] Purpose(string vaultId, string purpose) => Encoding.UTF8.GetBytes($"SmartPhotoVault|{vaultId}|{purpose}");

    public static WrappedKey Wrap(ReadOnlySpan<byte> kek, ReadOnlySpan<byte> key, ReadOnlySpan<byte> aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ct = new byte[key.Length];
        var tag = new byte[TagSize];
        using var gcm = new AesGcm(kek, TagSize);
        gcm.Encrypt(nonce, key, ct, tag, aad);
        return new WrappedKey(nonce, ct, tag);
    }

    /// <summary>拆开；密钥不对或者被改过时返回 null。</summary>
    public static byte[]? Unwrap(ReadOnlySpan<byte> kek, WrappedKey w, ReadOnlySpan<byte> aad)
    {
        if (w.Nonce.Length != NonceSize || w.Tag.Length != TagSize || w.Ciphertext.Length != KeySize) return null;
        var key = new byte[w.Ciphertext.Length];
        try
        {
            using var gcm = new AesGcm(kek, TagSize);
            gcm.Decrypt(w.Nonce, w.Ciphertext, w.Tag, key, aad);
            return key;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(key);
            return null;
        }
    }

    // ---------------- 恢复密钥 ----------------

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    public const int RecoveryKeyChars = 52;   // 32 字节 = 256 位 → 52 个 Base32 字符（多 4 位，必须是 0）

    /// <summary>「ABCD-EFGH-…」13 组，每组 4 个字符。</summary>
    public static string FormatRecoveryKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeySize) throw new ArgumentException("recovery key must be 32 bytes");
        var sb = new StringBuilder(RecoveryKeyChars + 12);
        int buffer = 0, bits = 0, written = 0;
        void Emit(int v)
        {
            if (written > 0 && written % 4 == 0) sb.Append('-');
            sb.Append(Base32Alphabet[v]);
            written++;
        }
        foreach (var b in key)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                Emit((buffer >> (bits - 5)) & 31);
                bits -= 5;
            }
        }
        if (bits > 0) Emit((buffer << (5 - bits)) & 31);
        return sb.ToString();
    }

    /// <summary>
    /// 解析用户输入的恢复密钥：忽略空格、横线、大小写；容易看错的 0 → O、1 → I、8 → B（字母表里没有 0、1、8）。
    /// 格式不对返回 null。
    /// </summary>
    public static byte[]? ParseRecoveryKey(string? text)
    {
        if (text is null) return null;
        var chars = new List<int>(RecoveryKeyChars);
        foreach (var raw in text)
        {
            if (char.IsWhiteSpace(raw) || raw is '-' or '_' or '—' or '－') continue;
            var c = char.ToUpperInvariant(raw) switch { '0' => 'O', '1' => 'I', '8' => 'B', var x => x };
            int v = Base32Alphabet.IndexOf(c);
            if (v < 0) return null;
            chars.Add(v);
        }
        if (chars.Count != RecoveryKeyChars) return null;

        var key = new byte[KeySize];
        int buffer = 0, bits = 0, pos = 0;
        foreach (var v in chars)
        {
            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8)
            {
                if (pos == KeySize) break;
                key[pos++] = (byte)(buffer >> (bits - 8));
                bits -= 8;
            }
        }
        // 最后多出来的 4 位必须是 0（不然是打错了，而不是另一个密钥）
        if (pos != KeySize || (buffer & ((1 << bits) - 1)) != 0) return null;
        return key;
    }
}
