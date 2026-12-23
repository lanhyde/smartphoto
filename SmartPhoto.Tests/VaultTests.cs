using System.Security.Cryptography;
using System.Text;
using SmartPhoto.Core.Vault;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>加密私密相册的保险库（docs/design/private-album.md）。</summary>
public sealed class VaultTests : IDisposable
{
    /// <summary>测试用小参数（Argon2id 默认 64 MiB × 3 次太慢）；有一个测试专门用默认参数。</summary>
    private static readonly KdfParams Fast = new(1024, 1, 1);

    private readonly TempDir _dir = new();
    private string VaultRoot => _dir.File("vault");

    public void Dispose() => _dir.Dispose();

    private static readonly byte[] Dek = RandomNumberGenerator.GetBytes(32);
    private const string Id = "0123456789abcdef0123456789abcdef";

    private static async Task<byte[]> EncryptAsync(byte[] plain, VaultFileKind kind = VaultFileKind.Photo, string meta = "{\"a\":1}")
    {
        using var output = new MemoryStream();
        var (sha, len) = await VaultFile.WriteAsync(new MemoryStream(plain), output, kind, Dek, Id, Encoding.UTF8.GetBytes(meta), CancellationToken.None);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(plain)), sha);
        Assert.Equal(plain.Length, len);
        return output.ToArray();
    }

    private static async Task<byte[]> DecryptAsync(byte[] file, byte[]? dek = null, string id = Id)
    {
        using var output = new MemoryStream();
        await VaultFile.DecryptAsync(new MemoryStream(file), output, dek ?? Dek, id, CancellationToken.None);
        return output.ToArray();
    }

    // ---------------- 密钥 ----------------

    [Fact]
    public void Wrap_RightKeyAndPurpose_Only()
    {
        var kek = VaultKeys.NewKey();
        var dek = VaultKeys.NewKey();
        var w = VaultKeys.Wrap(kek, dek, VaultKeys.Purpose("v1", "password"));
        Assert.Equal(dek, VaultKeys.Unwrap(kek, w, VaultKeys.Purpose("v1", "password")));
        Assert.Null(VaultKeys.Unwrap(VaultKeys.NewKey(), w, VaultKeys.Purpose("v1", "password")));   // 别的密钥
        Assert.Null(VaultKeys.Unwrap(kek, w, VaultKeys.Purpose("v1", "recovery")));                   // 挪去当别的用途
        Assert.Null(VaultKeys.Unwrap(kek, w, VaultKeys.Purpose("v2", "password")));                   // 别的保险库
        w.Ciphertext[0] ^= 1;
        Assert.Null(VaultKeys.Unwrap(kek, w, VaultKeys.Purpose("v1", "password")));
    }

    [Fact]
    public void PasswordKey_DependsOnPasswordSaltAndNormalization()
    {
        var salt = new byte[16];
        var a = VaultKeys.DerivePasswordKey("café", salt, Fast);
        Assert.Equal(32, a.Length);
        Assert.Equal(a, VaultKeys.DerivePasswordKey("café", salt, Fast));   // 组合字符和预组合字符是同一个密码
        Assert.NotEqual(a, VaultKeys.DerivePasswordKey("Café", salt, Fast));
        Assert.NotEqual(a, VaultKeys.DerivePasswordKey("café", [1, .. new byte[15]], Fast));
    }

    [Fact]
    public void RecoveryKey_RoundTrip_AndForgivingInput()
    {
        var key = VaultKeys.NewKey();
        var text = VaultKeys.FormatRecoveryKey(key);
        Assert.Matches("^([A-Z2-7]{4}-){12}[A-Z2-7]{4}$", text);
        Assert.Equal(key, VaultKeys.ParseRecoveryKey(text));
        Assert.Equal(key, VaultKeys.ParseRecoveryKey(text.ToLowerInvariant().Replace("-", " ")));
        Assert.Equal(key, VaultKeys.ParseRecoveryKey("  " + text.Replace("-", "") + "\r\n"));
        Assert.Equal(key, VaultKeys.ParseRecoveryKey(text.Replace('O', '0').Replace('I', '1').Replace('B', '8')));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ABCD-EFGH")]                 // 太短
    [InlineData("ABCD-EFGH-ABCD-EFGH-ABCD-EFGH-ABCD-EFGH-ABCD-EFGH-ABCD-EFGH-ABCD-EFGH")]   // 太长
    [InlineData("ABCD-EFGH-ABCD-EFGH-ABCD-EFGH-ABCD-EFGH-ABCD-EFGH-ABCD-EFGH-ABC!")]       // 不认识的字符
    [InlineData("AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAB")]       // 多出来的 4 位不是 0
    public void RecoveryKey_RejectsMalformed(string text) => Assert.Null(VaultKeys.ParseRecoveryKey(text));

    // ---------------- 文件格式 ----------------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(VaultFile.ChunkSize)]
    [InlineData(VaultFile.ChunkSize + 1)]
    [InlineData(3 * VaultFile.ChunkSize - 7)]
    public async Task File_RoundTrip(int size)
    {
        var plain = RandomNumberGenerator.GetBytes(size);
        var file = await EncryptAsync(plain);
        Assert.Equal(plain, await DecryptAsync(file));
        var (kind, meta) = await VaultFile.ReadMetaAsync(new MemoryStream(file), Dek, Id, CancellationToken.None);
        Assert.Equal(VaultFileKind.Photo, kind);
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(meta));
        // 不含明文
        if (size >= 16) Assert.Equal(-1, file.AsSpan().IndexOf(plain.AsSpan(0, 16)));
    }

    [Fact]
    public async Task File_TamperingIsDetected()
    {
        var plain = RandomNumberGenerator.GetBytes(2 * VaultFile.ChunkSize + 100);
        var file = await EncryptAsync(plain);
        int headerAndMeta = 8 + 60 + 4 + 7 + 16;
        int block = 4 + VaultFile.ChunkSize + 16;

        foreach (var pos in new[] { 5, 20, headerAndMeta - 3, headerAndMeta + 10, headerAndMeta + block + 50, file.Length - 5 })
        {
            var bad = (byte[])file.Clone();
            bad[pos] ^= 0x40;
            await Assert.ThrowsAsync<VaultCryptoException>(() => DecryptAsync(bad));
        }

        // 截掉最后一块（前两块都是完整的，但没有标着「最后」）
        await Assert.ThrowsAsync<VaultCryptoException>(() => DecryptAsync(file[..(headerAndMeta + 2 * block)]));
        // 后面多了东西
        await Assert.ThrowsAsync<VaultCryptoException>(() => DecryptAsync([.. file, 0]));
        // 调换前两块
        var swapped = (byte[])file.Clone();
        file.AsSpan(headerAndMeta, block).CopyTo(swapped.AsSpan(headerAndMeta + block));
        file.AsSpan(headerAndMeta + block, block).CopyTo(swapped.AsSpan(headerAndMeta));
        await Assert.ThrowsAsync<VaultCryptoException>(() => DecryptAsync(swapped));
        // 别的密钥、别的保险库
        await Assert.ThrowsAsync<VaultCryptoException>(() => DecryptAsync(file, VaultKeys.NewKey()));
        await Assert.ThrowsAsync<VaultCryptoException>(() => DecryptAsync(file, id: "ffffffffffffffffffffffffffffffff"));
        await Assert.ThrowsAsync<VaultCryptoException>(() => DecryptAsync("not a vault file at all"u8.ToArray()));
    }

    [Fact]
    public async Task File_KindIsAuthenticated()
    {
        var file = await EncryptAsync([1, 2, 3], VaultFileKind.Thumbnail);
        file[5] = (byte)VaultFileKind.Photo;   // 把缩略图冒充成照片
        await Assert.ThrowsAsync<VaultCryptoException>(() => DecryptAsync(file));
    }

    // ---------------- 保险库 ----------------

    private string Photo(string name, int size)
    {
        var data = RandomNumberGenerator.GetBytes(size);
        return _dir.Write(name, data);
    }

    private static VaultItem Info(string name) => new()
    {
        OriginalName = name, Format = "jpg", TakenAt = new DateTime(2024, 5, 1, 9, 30, 0), Width = 4000, Height = 3000,
        Latitude = 35.6, Longitude = 139.7, IsFavorite = true, RecipeJson = "{\"v\":1}",
    };

    [Fact]
    public async Task Vault_CreateAddReopenWithPasswordAndRecoveryKey()
    {
        var (vault, recovery) = await PhotoVault.CreateAsync(VaultRoot, "correct horse", Fast);
        var heic = Photo("IMG_0001.HEIC", 300_000);
        var mov = Photo("IMG_0001.MOV", 2 * VaultFile.ChunkSize + 5);
        var item = await vault.AddAsync(new VaultAddRequest(heic, mov, [9, 9, 9], Info("IMG_0001.HEIC")));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(heic))), item.Sha256);
        Assert.Equal("IMG_0001.MOV", item.LiveVideoName);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(VaultRoot, "items"), "*.spv").Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(VaultRoot, "items"), "*.tmp"));
        vault.Lock();
        Assert.True(vault.IsLocked);
        await Assert.ThrowsAsync<InvalidOperationException>(() => vault.ReadAllAsync(item, VaultFileKind.Photo));

        Assert.Null(await PhotoVault.UnlockAsync(VaultRoot, "wrong"));
        using var again = (await PhotoVault.UnlockAsync(VaultRoot, "correct horse"))!;
        var got = Assert.Single(again.Items);
        Assert.Equal(item with { }, got);
        Assert.Equal(File.ReadAllBytes(heic), await again.ReadAllAsync(got, VaultFileKind.Photo));
        Assert.Equal(File.ReadAllBytes(mov), await again.ReadAllAsync(got, VaultFileKind.LiveVideo));
        Assert.Equal([9, 9, 9], await again.ReadAllAsync(got, VaultFileKind.Thumbnail));

        Assert.Null(await PhotoVault.UnlockWithRecoveryKeyAsync(VaultRoot, "AAAA"));
        Assert.Null(await PhotoVault.UnlockWithRecoveryKeyAsync(VaultRoot, VaultKeys.FormatRecoveryKey(VaultKeys.NewKey())));
        using var viaRecovery = (await PhotoVault.UnlockWithRecoveryKeyAsync(VaultRoot, recovery.ToLowerInvariant()))!;
        Assert.Single(viaRecovery.Items);

        // vault.json 里没有明文的密钥或信息
        var header = File.ReadAllText(Path.Combine(VaultRoot, "vault.json"));
        Assert.DoesNotContain("IMG_0001", header);
        Assert.Contains("argon2id", header);
    }

    [Fact]
    public async Task Vault_DefaultKdfParams_Work()
    {
        var (vault, _) = await PhotoVault.CreateAsync(VaultRoot, "pw");
        vault.Dispose();
        Assert.Contains("\"memoryKiB\": 65536", File.ReadAllText(Path.Combine(VaultRoot, "vault.json")));
        using var v = await PhotoVault.UnlockAsync(VaultRoot, "pw");
        Assert.NotNull(v);
    }

    [Fact]
    public async Task Vault_ChangePasswordAndRecoveryKey_OldOnesStopWorking()
    {
        var (vault, recovery) = await PhotoVault.CreateAsync(VaultRoot, "old", Fast);
        await vault.AddAsync(new VaultAddRequest(Photo("a.jpg", 1000), null, null, Info("a.jpg")));
        await vault.ChangePasswordAsync("new");
        var newRecovery = await vault.RegenerateRecoveryKeyAsync();
        vault.Dispose();

        Assert.Null(await PhotoVault.UnlockAsync(VaultRoot, "old"));
        Assert.Null(await PhotoVault.UnlockWithRecoveryKeyAsync(VaultRoot, recovery));
        using var a = await PhotoVault.UnlockAsync(VaultRoot, "new");
        Assert.Single(a!.Items);
        using var b = await PhotoVault.UnlockWithRecoveryKeyAsync(VaultRoot, newRecovery);
        Assert.Single(b!.Items);
        Assert.False(File.Exists(Path.Combine(VaultRoot, "vault.json.tmp")));
    }

    [Fact]
    public async Task Vault_Hello_WrapsDekAndCanBeTurnedOff()
    {
        var (vault, _) = await PhotoVault.CreateAsync(VaultRoot, "pw", Fast);
        await vault.AddAsync(new VaultAddRequest(Photo("a.jpg", 1000), null, null, Info("a.jpg")));
        var helloKey = RandomNumberGenerator.GetBytes(32);
        Assert.False(PhotoVault.HasHello(VaultRoot));
        Assert.Null(await PhotoVault.UnlockWithHelloKeyAsync(VaultRoot, helloKey));   // 还没开
        await vault.EnableHelloAsync(helloKey);
        Assert.Equal(vault.VaultId, PhotoVault.ReadVaultId(VaultRoot));
        vault.Dispose();

        Assert.True(PhotoVault.HasHello(VaultRoot));
        Assert.Null(await PhotoVault.UnlockWithHelloKeyAsync(VaultRoot, RandomNumberGenerator.GetBytes(32)));
        // Hello 那一份不能当恢复密钥用（AAD 里的用途不同）
        Assert.Null(await PhotoVault.UnlockWithRecoveryKeyAsync(VaultRoot, VaultKeys.FormatRecoveryKey(helloKey)));
        using (var a = await PhotoVault.UnlockWithHelloKeyAsync(VaultRoot, helloKey))
        {
            Assert.Single(a!.Items);
            await a.DisableHelloAsync();
        }
        Assert.False(PhotoVault.HasHello(VaultRoot));
        Assert.Null(await PhotoVault.UnlockWithHelloKeyAsync(VaultRoot, helloKey));
        using var b = await PhotoVault.UnlockAsync(VaultRoot, "pw");   // 密码不受影响
        Assert.NotNull(b);
    }

    [Fact]
    public async Task Vault_IndexBroken_UsesBackupOrRebuilds()
    {
        var (vault, _) = await PhotoVault.CreateAsync(VaultRoot, "pw", Fast);
        await vault.AddAsync(new VaultAddRequest(Photo("a.jpg", 1000), null, null, Info("a.jpg")));
        await vault.AddAsync(new VaultAddRequest(Photo("b.jpg", 2000), Photo("b.mov", 3000), [1], Info("b.jpg")));
        vault.Dispose();
        var index = Path.Combine(VaultRoot, "index.spv");

        // 索引坏了：用 .bak（少了最后加的 b）→ 和 items 对不上 → 重建，两张都在
        File.WriteAllBytes(index, [1, 2, 3]);
        using (var v = (await PhotoVault.UnlockAsync(VaultRoot, "pw"))!)
        {
            Assert.Equal(["a.jpg", "b.jpg"], v.Items.Select(i => i.OriginalName).Order());
            Assert.NotNull(v.IndexRecovery);
            var b = v.Items.Single(i => i.OriginalName == "b.jpg");
            Assert.Equal([1], await v.ReadAllAsync(b, VaultFileKind.Thumbnail));
        }

        // 两个都没了：从 items 重建
        File.Delete(index);
        File.Delete(index + ".bak");
        using (var v = (await PhotoVault.UnlockAsync(VaultRoot, "pw"))!)
        {
            Assert.Equal(2, v.Items.Count);
            Assert.Equal("{\"v\":1}", v.Items[0].RecipeJson);
        }
    }

    [Fact]
    public async Task Vault_Remove_DeletesAllParts()
    {
        var (vault, _) = await PhotoVault.CreateAsync(VaultRoot, "pw", Fast);
        var item = await vault.AddAsync(new VaultAddRequest(Photo("b.jpg", 2000), Photo("b.mov", 3000), [1], Info("b.jpg")));
        await vault.RemoveAsync(item);
        Assert.Empty(vault.Items);
        Assert.Empty(Directory.GetFiles(Path.Combine(VaultRoot, "items")));
        vault.Dispose();
    }

    [Fact]
    public async Task Vault_AddFails_LeavesNothingBehind()
    {
        var (vault, _) = await PhotoVault.CreateAsync(VaultRoot, "pw", Fast);
        var photo = Photo("a.jpg", 1000);
        await Assert.ThrowsAnyAsync<IOException>(() => vault.AddAsync(new VaultAddRequest(photo, _dir.File("missing.mov"), [1], Info("a.jpg"))));
        Assert.Empty(vault.Items);
        Assert.Empty(Directory.GetFiles(Path.Combine(VaultRoot, "items")));
        Assert.True(File.Exists(photo));
        vault.Dispose();
    }

    [Fact]
    public async Task Vault_CannotCreateTwice()
    {
        var (vault, _) = await PhotoVault.CreateAsync(VaultRoot, "pw", Fast);
        vault.Dispose();
        await Assert.ThrowsAsync<IOException>(() => PhotoVault.CreateAsync(VaultRoot, "pw2", Fast));
    }
}
