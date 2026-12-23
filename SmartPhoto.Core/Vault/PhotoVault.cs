using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Vault;

/// <summary>
/// 保险库里一张照片（或视频）的信息（docs/design/private-album.md 2.3）。加密存在照片文件的信息块里，也在索引里。
/// </summary>
public sealed record VaultItem
{
    public string Id { get; init; } = "";
    public string OriginalName { get; init; } = "";
    /// <summary>移进来之前的完整路径（移出去时默认放回这里）。</summary>
    public string? OriginalPath { get; init; }
    public string Format { get; init; } = "";
    public bool IsVideo { get; init; }
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public DateTime TakenAt { get; init; }
    public int TakenAtSource { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Orientation { get; init; } = 1;
    public int? DurationMs { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public string? CameraMake { get; init; }
    public string? CameraModel { get; init; }
    public string? ContentId { get; init; }
    public bool IsFavorite { get; init; }
    /// <summary>编辑配方（EditRecipe 的 JSON）；没编辑过 null。</summary>
    public string? RecipeJson { get; init; }
    /// <summary>用户数据（收藏、改过的日期 / 位置、配方）的 sidecar JSON，移出去时写回照片旁边；没有 null。</summary>
    public string? SidecarJson { get; init; }

    public string? LiveVideoId { get; init; }
    public string? LiveVideoName { get; init; }
    public long? LiveVideoSize { get; init; }
    public string? LiveVideoSha256 { get; init; }
    public string? ThumbnailId { get; init; }

    /// <summary>RAW+JPEG 的 RAW：属于哪一项（JPEG 那一项的 id）。界面上和它合成一项显示、一起移出 / 删除（<see cref="VaultGroups"/>）。</summary>
    public string? CompanionOf { get; init; }

    /// <summary>原文件的修改 / 创建时间（UTC）。移出去时还原：没有拍摄时间的视频、截图靠它排在原来的日子。旧版本移进来的没有。</summary>
    public DateTime? FileModifiedUtc { get; init; }
    public DateTime? FileCreatedUtc { get; init; }

    public DateTimeOffset AddedAt { get; init; }
}

/// <summary>移进保险库的一项：原文件（和实况视频、缩略图）+ 要记下的信息。</summary>
public sealed record VaultAddRequest(string PhotoPath, string? LiveVideoPath, byte[]? Thumbnail, VaultItem Info);

/// <summary>
/// 加密私密相册的保险库（docs/design/private-album.md 2）。解锁后才能用；<see cref="Lock"/> 清掉内存里的数据密钥。
/// 线程安全：改索引的操作排队。
/// </summary>
public sealed class PhotoVault : IDisposable
{
    public const string HeaderFileName = "vault.json";
    public const string IndexFileName = "index.spv";
    public const string ItemsFolderName = "items";

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        TypeInfoResolver = VaultJsonContext.Default,   // Release 裁剪后不能靠反射
    };
    private static readonly JsonSerializerOptions s_jsonIndented = new(s_json) { WriteIndented = true };

    /// <summary>按 <paramref name="o"/> 的设置取类型信息（源生成器给的，不走反射）。</summary>
    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> Info<T>(JsonSerializerOptions? o = null) =>
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)(o ?? s_json).GetTypeInfo(typeof(T));

    private readonly SemaphoreSlim _gate = new(1, 1);
    private VaultHeader _header;
    private byte[]? _dek;
    private List<VaultItem> _items = [];

    private PhotoVault(string root, VaultHeader header, byte[] dek)
    {
        Root = root;
        _header = header;
        _dek = dek;
    }

    public string Root { get; }
    public string VaultId => _header.VaultId;
    public bool IsLocked => _dek is null;

    /// <summary>照片和视频（按拍摄时间新的在前）。</summary>
    public IReadOnlyList<VaultItem> Items
    {
        get { lock (_items) return _items.OrderByDescending(i => i.TakenAt).ThenByDescending(i => i.AddedAt).ToList(); }
    }

    /// <summary>上次打开时索引读不出来、是从 .bak 或者 items 重建的（界面可以提示一下）。</summary>
    public string? IndexRecovery { get; private set; }

    public static bool Exists(string root) => File.Exists(Path.Combine(root, HeaderFileName));

    // ---------------- 创建 / 解锁 ----------------

    /// <summary>新建保险库。返回保险库和恢复密钥（只显示这一次）。文件夹里已经有保险库时抛异常。</summary>
    public static async Task<(PhotoVault Vault, string RecoveryKey)> CreateAsync(string root, string password, KdfParams? kdf = null,
        CancellationToken ct = default)
    {
        if (Exists(root)) throw new IOException(L("此文件夹中已有保险库。"));
        if (string.IsNullOrEmpty(password)) throw new ArgumentException(L("密码不能为空"), nameof(password));
        kdf ??= KdfParams.Default;
        Directory.CreateDirectory(Path.Combine(root, ItemsFolderName));

        var dek = VaultKeys.NewKey();
        var recovery = VaultKeys.NewKey();
        var vaultId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var salt = RandomNumberGenerator.GetBytes(16);
        var pwKey = await Task.Run(() => VaultKeys.DerivePasswordKey(password, salt, kdf), ct);
        try
        {
            var header = new VaultHeader
            {
                VaultId = vaultId,
                CreatedAt = DateTimeOffset.UtcNow,
                Kdf = new KdfDto(kdf.MemoryKiB, kdf.Iterations, kdf.Parallelism, Convert.ToBase64String(salt)),
                Password = KeyDto.From(VaultKeys.Wrap(pwKey, dek, VaultKeys.Purpose(vaultId, "password"))),
                Recovery = KeyDto.From(VaultKeys.Wrap(recovery, dek, VaultKeys.Purpose(vaultId, "recovery"))),
            };
            WriteHeader(root, header);
            WriteReadme(root);
            var vault = new PhotoVault(root, header, dek);
            await vault.SaveIndexAsync(ct);
            return (vault, VaultKeys.FormatRecoveryKey(recovery));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwKey);
            CryptographicOperations.ZeroMemory(recovery);
        }
    }

    /// <summary>用主密码解锁。密码不对返回 null。</summary>
    public static async Task<PhotoVault?> UnlockAsync(string root, string password, CancellationToken ct = default)
    {
        var header = ReadHeader(root);
        var kdf = header.Kdf.ToParams();
        var pwKey = await Task.Run(() => VaultKeys.DerivePasswordKey(password, Convert.FromBase64String(header.Kdf.Salt), kdf), ct);
        try
        {
            var dek = VaultKeys.Unwrap(pwKey, header.Password.ToKey(), VaultKeys.Purpose(header.VaultId, "password"));
            return dek is null ? null : await OpenAsync(root, header, dek, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwKey);
        }
    }

    /// <summary>用恢复密钥解锁（忘记密码时）。格式不对或者不是这个保险库的返回 null。之后应该让用户设新密码。</summary>
    public static async Task<PhotoVault?> UnlockWithRecoveryKeyAsync(string root, string recoveryKey, CancellationToken ct = default)
    {
        var header = ReadHeader(root);
        var key = VaultKeys.ParseRecoveryKey(recoveryKey);
        if (key is null) return null;
        try
        {
            var dek = VaultKeys.Unwrap(key, header.Recovery.ToKey(), VaultKeys.Purpose(header.VaultId, "recovery"));
            return dek is null ? null : await OpenAsync(root, header, dek, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    // ---------------- Windows Hello（docs/design/private-album.md 2.2） ----------------
    // 应用用 Hello 的密钥对 HelloChallenge 签名 → SHA-256 → 32 字节，交给这里包 / 拆数据密钥。
    // Core 不碰 Hello 本身，方便测试。

    /// <summary>不用解锁也能读的：保险库 id（Hello 签名的挑战里要用）。读不出来返回 null。</summary>
    public static string? ReadVaultId(string root)
    {
        try { return ReadHeader(root).VaultId; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultCryptoException) { return null; }
    }

    /// <summary>这个保险库开了 Windows Hello 快速解锁。</summary>
    public static bool HasHello(string root)
    {
        try { return ReadHeader(root).Hello is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultCryptoException) { return false; }
    }

    /// <summary>Hello 要签名的固定内容（每个保险库不一样）。</summary>
    public static byte[] HelloChallenge(string vaultId) => VaultKeys.Purpose(vaultId, "hello-challenge");

    /// <summary>用 Hello 派生的密钥解锁。不对（凭据换过、Hello 关掉了）返回 null。</summary>
    public static async Task<PhotoVault?> UnlockWithHelloKeyAsync(string root, byte[] helloKey, CancellationToken ct = default)
    {
        var header = ReadHeader(root);
        if (header.Hello is null || helloKey.Length != VaultKeys.KeySize) return null;
        var dek = VaultKeys.Unwrap(helloKey, header.Hello.ToKey(), VaultKeys.Purpose(header.VaultId, "hello"));
        return dek is null ? null : await OpenAsync(root, header, dek, ct);
    }

    public bool HelloEnabled => _header.Hello is not null;

    /// <summary>打开 Hello 快速解锁（已经开着就换成这把密钥）。</summary>
    public async Task EnableHelloAsync(byte[] helloKey, CancellationToken ct = default)
    {
        if (helloKey.Length != VaultKeys.KeySize) throw new ArgumentException(L("密钥长度不对"), nameof(helloKey));
        var dek = Dek();
        await _gate.WaitAsync(ct);
        try
        {
            _header = _header with { Hello = KeyDto.From(VaultKeys.Wrap(helloKey, dek, VaultKeys.Purpose(VaultId, "hello"))) };
            WriteHeader(Root, _header);
        }
        finally { _gate.Release(); }
    }

    /// <summary>关掉 Hello 快速解锁（vault.json 里那一份删掉）。</summary>
    public async Task DisableHelloAsync(CancellationToken ct = default)
    {
        Dek();
        await _gate.WaitAsync(ct);
        try
        {
            _header = _header with { Hello = null };
            WriteHeader(Root, _header);
        }
        finally { _gate.Release(); }
    }

    private static async Task<PhotoVault> OpenAsync(string root, VaultHeader header, byte[] dek, CancellationToken ct)
    {
        var vault = new PhotoVault(root, header, dek);
        await vault.LoadIndexAsync(ct);
        return vault;
    }

    /// <summary>改主密码（只重新包数据密钥，照片不用重新加密）。旧密码立刻失效。</summary>
    public async Task ChangePasswordAsync(string newPassword, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(newPassword)) throw new ArgumentException(L("密码不能为空"), nameof(newPassword));
        var dek = Dek();
        var salt = RandomNumberGenerator.GetBytes(16);
        var kdf = _header.Kdf.ToParams();   // 参数沿用这个保险库的
        var pwKey = await Task.Run(() => VaultKeys.DerivePasswordKey(newPassword, salt, kdf), ct);
        try
        {
            await _gate.WaitAsync(ct);
            try
            {
                _header = _header with
                {
                    Kdf = _header.Kdf with { Salt = Convert.ToBase64String(salt) },
                    Password = KeyDto.From(VaultKeys.Wrap(pwKey, dek, VaultKeys.Purpose(VaultId, "password"))),
                };
                WriteHeader(Root, _header);
            }
            finally { _gate.Release(); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwKey);
        }
    }

    /// <summary>换一个新的恢复密钥（旧的立刻失效）。返回新的，只显示这一次。</summary>
    public async Task<string> RegenerateRecoveryKeyAsync(CancellationToken ct = default)
    {
        var dek = Dek();
        var recovery = VaultKeys.NewKey();
        try
        {
            await _gate.WaitAsync(ct);
            try
            {
                _header = _header with { Recovery = KeyDto.From(VaultKeys.Wrap(recovery, dek, VaultKeys.Purpose(VaultId, "recovery"))) };
                WriteHeader(Root, _header);
            }
            finally { _gate.Release(); }
            return VaultKeys.FormatRecoveryKey(recovery);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(recovery);
        }
    }

    /// <summary>上锁：清掉内存里的数据密钥和索引。之后这个对象不能再用，要重新解锁。</summary>
    public void Lock()
    {
        if (_dek is { } k) CryptographicOperations.ZeroMemory(k);
        _dek = null;
        lock (_items) _items = [];
    }

    public void Dispose() => Lock();

    private byte[] Dek() => _dek ?? throw new InvalidOperationException(L("保险库已锁定。"));

    // ---------------- 加 / 读 / 删 ----------------

    /// <summary>
    /// 加密一张照片（和实况视频、缩略图）进保险库，解密核对后才算成功（docs/design/private-album.md 3.1 第 2–4 步）。
    /// 失败时不留下半截文件，抛异常；原文件不动（删原文件是调用方的事）。
    /// </summary>
    public async Task<VaultItem> AddAsync(VaultAddRequest req, CancellationToken ct = default)
    {
        var dek = Dek();
        var id = NewId();
        var written = new List<(string Tmp, string Final, string? Sha)>();
        try
        {
            string? liveId = null, thumbId = null;
            string? liveSha = null;
            long? liveSize = null;
            if (req.LiveVideoPath is not null)
            {
                liveId = NewId();
                (liveSha, liveSize) = await EncryptFileAsync(req.LiveVideoPath, liveId, VaultFileKind.LiveVideo, Owner(id), written, ct);
            }
            if (req.Thumbnail is { Length: > 0 } thumb)
            {
                thumbId = NewId();
                await EncryptBytesAsync(thumb, thumbId, VaultFileKind.Thumbnail, Owner(id), written, ct);
            }

            // 照片本身：先算出 SHA-256 和大小写进信息块。信息块在内容前面，所以先读一遍原文件算哈希
            var (sha, size) = await HashFileAsync(req.PhotoPath, ct);
            var item = req.Info with
            {
                Id = id,
                Size = size,
                Sha256 = sha,
                LiveVideoId = liveId,
                LiveVideoName = req.LiveVideoPath is null ? null : Path.GetFileName(req.LiveVideoPath),
                LiveVideoSize = liveSize,
                LiveVideoSha256 = liveSha,
                ThumbnailId = thumbId,
                AddedAt = DateTimeOffset.UtcNow,
            };
            var (writtenSha, _) = await EncryptFileAsync(req.PhotoPath, id, VaultFileKind.Photo, JsonSerializer.SerializeToUtf8Bytes(item, Info<VaultItem>()), written, ct);
            if (writtenSha != sha) throw new IOException(L($"{Path.GetFileName(req.PhotoPath)} 在加密过程中被修改。"));

            // 核对：每个加密文件完整解密一遍，哈希要和原文件一样
            foreach (var (tmp, _, expected) in written)
            {
                await using var input = OpenRead(tmp);
                var (_, _, decSha, _) = await VaultFile.DecryptAsync(input, null, dek, VaultId, ct);
                if (expected is not null && decSha != expected) throw new IOException(L("加密后的文件校验失败。"));
            }

            foreach (var (tmp, final, _) in written) File.Move(tmp, final);
            written.Clear();

            await _gate.WaitAsync(ct);
            try
            {
                lock (_items) _items.Add(item);
                await SaveIndexCoreAsync(ct);
            }
            finally { _gate.Release(); }
            return item;
        }
        catch
        {
            foreach (var (tmp, final, _) in written)
            {
                TryDelete(tmp);
                TryDelete(final);
            }
            throw;
        }
    }

    /// <summary>解密照片 / 实况视频 / 缩略图写到 <paramref name="output"/>，核对 SHA-256。</summary>
    public async Task DecryptAsync(VaultItem item, VaultFileKind part, Stream output, CancellationToken ct = default)
    {
        var dek = Dek();
        var fileId = part switch
        {
            VaultFileKind.Photo => item.Id,
            VaultFileKind.LiveVideo => item.LiveVideoId,
            VaultFileKind.Thumbnail => item.ThumbnailId,
            _ => null,
        } ?? throw new InvalidOperationException(L("此项目不包含该部分。"));
        await using var input = OpenRead(ItemPath(fileId));
        var (kind, _, sha, _) = await VaultFile.DecryptAsync(input, output, dek, VaultId, ct);
        if (kind != part) throw new VaultCryptoException(L("文件类型不正确"));
        var expected = part switch { VaultFileKind.Photo => item.Sha256, VaultFileKind.LiveVideo => item.LiveVideoSha256, _ => null };
        if (expected is not null && !string.Equals(sha, expected, StringComparison.OrdinalIgnoreCase))
            throw new VaultCryptoException(L("解密后的内容与记录不一致"));
    }

    /// <summary>
    /// 按块解密的只读流（放视频用：只解正在读的那一块，不整个读进内存，可以拖进度条）。用完要关。
    /// 和 <see cref="DecryptAsync"/> 不同，不核对整个文件的 SHA-256（要读完整个文件），每一块的 GCM 校验照做。
    /// </summary>
    public async Task<VaultReadStream> OpenReadStreamAsync(VaultItem item, VaultFileKind part, CancellationToken ct = default)
    {
        var dek = Dek();
        var fileId = part switch
        {
            VaultFileKind.Photo => item.Id,
            VaultFileKind.LiveVideo => item.LiveVideoId,
            _ => null,
        } ?? throw new InvalidOperationException(L("此项目不包含该部分。"));
        var input = new FileStream(ItemPath(fileId), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: false);
        try { return await VaultFile.OpenReadStreamAsync(input, dek, VaultId, part, ct); }
        catch { input.Dispose(); throw; }
    }

    /// <summary>整个读进内存（看大图、缩略图用；不写临时文件）。</summary>
    public async Task<byte[]> ReadAllAsync(VaultItem item, VaultFileKind part, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await DecryptAsync(item, part, ms, ct);
        return ms.ToArray();
    }

    public bool Has(VaultItem item, VaultFileKind part) => part switch
    {
        VaultFileKind.Photo => true,
        VaultFileKind.LiveVideo => item.LiveVideoId is not null,
        VaultFileKind.Thumbnail => item.ThumbnailId is not null,
        _ => false,
    };

    /// <summary>从保险库删掉（移出去之后、或者用户要彻底删除）。</summary>
    public async Task RemoveAsync(VaultItem item, CancellationToken ct = default)
    {
        Dek();
        await _gate.WaitAsync(ct);
        try
        {
            lock (_items) _items.RemoveAll(i => i.Id == item.Id);
            await SaveIndexCoreAsync(ct);
        }
        finally { _gate.Release(); }
        foreach (var fid in new[] { item.Id, item.LiveVideoId, item.ThumbnailId })
            if (fid is not null) TryDelete(ItemPath(fid));
    }

    /// <summary>改收藏之类的信息（只改索引；照片文件里的信息块在重建索引时才会用到，旧的也无妨）。</summary>
    public async Task UpdateAsync(VaultItem item, CancellationToken ct = default)
    {
        Dek();
        await _gate.WaitAsync(ct);
        try
        {
            lock (_items)
            {
                int i = _items.FindIndex(x => x.Id == item.Id);
                if (i < 0) return;
                _items[i] = item;
            }
            await SaveIndexCoreAsync(ct);
        }
        finally { _gate.Release(); }
    }

    // ---------------- 索引 ----------------

    private async Task LoadIndexAsync(CancellationToken ct)
    {
        var path = Path.Combine(Root, IndexFileName);
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var items = await ReadIndexFileAsync(candidate, ct);
                lock (_items) _items = items;
                if (candidate != path) IndexRecovery = L("索引已损坏，已使用上一次的备份。");
                if (candidate != path || MissingItemFiles()) await RebuildIfIncompleteAsync(ct);
                return;
            }
            catch (Exception ex) when (ex is VaultCryptoException or JsonException or IOException) { }
        }
        await RebuildIndexAsync(ct);
        IndexRecovery = L("无法读取索引，已根据保险库中的文件重建。");
    }

    private bool MissingItemFiles()
    {
        lock (_items) return _items.Any(i => !File.Exists(ItemPath(i.Id)));
    }

    /// <summary>从 .bak 读的：可能少了最近加的项目 → 和 items 文件夹对一下，有出入就重建。</summary>
    private async Task RebuildIfIncompleteAsync(CancellationToken ct)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        lock (_items)
            foreach (var i in _items)
                foreach (var fid in new[] { i.Id, i.LiveVideoId, i.ThumbnailId })
                    if (fid is not null) known.Add(fid);
        var onDisk = Directory.Exists(ItemsDir) ? Directory.EnumerateFiles(ItemsDir, "*.spv").Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal) : [];
        if (!onDisk.SetEquals(known)) await RebuildIndexAsync(ct);
    }

    /// <summary>读 items 里每个照片文件的信息块，重建索引。读不出来的文件跳过（不删）。</summary>
    public async Task RebuildIndexAsync(CancellationToken ct = default)
    {
        var dek = Dek();
        var items = new List<VaultItem>();
        if (Directory.Exists(ItemsDir))
            foreach (var file in Directory.EnumerateFiles(ItemsDir, "*.spv"))
            {
                try
                {
                    await using var input = OpenRead(file);
                    var (kind, meta) = await VaultFile.ReadMetaAsync(input, dek, VaultId, ct);
                    if (kind == VaultFileKind.Photo && JsonSerializer.Deserialize(meta, Info<VaultItem>()) is { } item
                        && item.Id == Path.GetFileNameWithoutExtension(file))
                        items.Add(item);
                }
                catch (Exception ex) when (ex is VaultCryptoException or JsonException or IOException) { }
            }
        lock (_items) _items = items;
        await _gate.WaitAsync(ct);
        try { await SaveIndexCoreAsync(ct); }
        finally { _gate.Release(); }
    }

    private async Task<List<VaultItem>> ReadIndexFileAsync(string path, CancellationToken ct)
    {
        await using var input = OpenRead(path);
        using var ms = new MemoryStream();
        var (kind, _, _, _) = await VaultFile.DecryptAsync(input, ms, Dek(), VaultId, ct);
        if (kind != VaultFileKind.Index) throw new VaultCryptoException(L("不是索引文件"));
        return JsonSerializer.Deserialize(ms.ToArray(), Info<List<VaultItem>>()) ?? [];
    }

    private async Task SaveIndexAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { await SaveIndexCoreAsync(ct); }
        finally { _gate.Release(); }
    }

    /// <summary>在 _gate 里调用：写 .tmp → 原来的变成 .bak → .tmp 改名。</summary>
    private async Task SaveIndexCoreAsync(CancellationToken ct)
    {
        List<VaultItem> snapshot;
        lock (_items) snapshot = [.. _items];
        var path = Path.Combine(Root, IndexFileName);
        var tmp = path + ".tmp";
        await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(snapshot, Info<List<VaultItem>>())))
        {
            await VaultFile.WriteAsync(json, output, VaultFileKind.Index, Dek(), VaultId, Array.Empty<byte>(), ct);
            await output.FlushAsync(ct);
            output.Flush(flushToDisk: true);
        }
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
        else File.Move(tmp, path);
    }

    // ---------------- 文件 ----------------

    private string ItemsDir => Path.Combine(Root, ItemsFolderName);

    private string ItemPath(string fileId) => Path.Combine(ItemsDir, fileId + ".spv");

    private async Task<(string Sha256, long Length)> EncryptFileAsync(string source, string fileId, VaultFileKind kind, byte[] meta,
        List<(string Tmp, string Final, string? Sha)> written, CancellationToken ct)
    {
        var final = ItemPath(fileId);
        var tmp = final + ".tmp";
        int slot = written.Count;
        written.Add((tmp, final, null));
        Directory.CreateDirectory(ItemsDir);
        (string Sha256, long Length) result;
        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            result = await VaultFile.WriteAsync(input, output, kind, Dek(), VaultId, meta, ct);
            await output.FlushAsync(ct);
            output.Flush(flushToDisk: true);
        }
        written[slot] = (tmp, final, result.Sha256);   // 核对时解密出来要和这个一样
        return result;
    }

    private async Task EncryptBytesAsync(byte[] data, string fileId, VaultFileKind kind, byte[] meta,
        List<(string Tmp, string Final, string? Sha)> written, CancellationToken ct)
    {
        var final = ItemPath(fileId);
        var tmp = final + ".tmp";
        int slot = written.Count;
        written.Add((tmp, final, null));
        Directory.CreateDirectory(ItemsDir);
        string sha;
        await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var input = new MemoryStream(data, writable: false))
        {
            (sha, _) = await VaultFile.WriteAsync(input, output, kind, Dek(), VaultId, meta, ct);
            await output.FlushAsync(ct);
            output.Flush(flushToDisk: true);
        }
        written[slot] = (tmp, final, sha);
    }

    private static async Task<(string Sha256, long Length)> HashFileAsync(string path, CancellationToken ct)
    {
        await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        var hash = await SHA256.HashDataAsync(s, ct);
        return (Convert.ToHexString(hash), s.Length);
    }

    /// <summary>附属文件（缩略图、实况视频）的元数据：<c>{"owner":"…"}</c>（以前是匿名类型，写出来的字节一样）。</summary>
    private static byte[] Owner(string photoId) =>
        JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["owner"] = photoId }, VaultJsonContext.Default.DictionaryStringString);

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception) { }
    }

    // ---------------- vault.json ----------------

    private static VaultHeader ReadHeader(string root)
    {
        var path = Path.Combine(root, HeaderFileName);
        VaultHeader? header;
        try { header = JsonSerializer.Deserialize(File.ReadAllBytes(path), Info<VaultHeader>()); }
        catch (JsonException) { header = null; }
        if (header is null || header.Format != VaultHeader.CurrentFormat || header.Kdf.Algorithm != "argon2id")
            throw new VaultCryptoException(header is { Format: > VaultHeader.CurrentFormat }
                ? L("此保险库由新版本的 SmartPhoto 创建。") : L("保险库的 vault.json 已损坏。"));
        return header;
    }

    /// <summary>先写 .tmp 再原子替换（不留旧的备份：改了密码以后旧密码不能再用）。</summary>
    private static void WriteHeader(string root, VaultHeader header)
    {
        var path = Path.Combine(root, HeaderFileName);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, header, Info<VaultHeader>(s_jsonIndented));
            fs.Flush(flushToDisk: true);
        }
        if (File.Exists(path)) File.Replace(tmp, path, null, ignoreMetadataErrors: true);
        else File.Move(tmp, path);
    }

    private static void WriteReadme(string root)
    {
        try
        {
            File.WriteAllText(Path.Combine(root, "README.txt"),
                L("此文件夹是 SmartPhoto 的私密相册（加密保险库）。\r\n\r\n") +
                L("其中的照片只能通过 SmartPhoto 和您的主密码（或恢复密钥）打开。\r\n") +
                L("请勿修改、重命名或删除此处的文件；可将整个文件夹复制到其他位置进行备份。\r\n") +
                L("如果忘记主密码且没有恢复密钥，照片将无法找回。\r\n"));
        }
        catch (IOException) { }
    }
}

/// <summary>vault.json（明文）。</summary>
public sealed record VaultHeader
{
    public const int CurrentFormat = 1;
    public int Format { get; init; } = CurrentFormat;
    public string App { get; init; } = "SmartPhoto";
    public string VaultId { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public KdfDto Kdf { get; init; } = new(0, 0, 0, "");
    public KeyDto Password { get; init; } = new("", "", "");
    public KeyDto Recovery { get; init; } = new("", "", "");
    public KeyDto? Hello { get; init; }
}

public sealed record KdfDto(int MemoryKiB, int Iterations, int Parallelism, string Salt)
{
    public string Algorithm { get; init; } = "argon2id";
    public KdfParams ToParams() => new(MemoryKiB, Iterations, Parallelism);
}

public sealed record KeyDto(string Nonce, string Ciphertext, string Tag)
{
    public static KeyDto From(WrappedKey k) => new(Convert.ToBase64String(k.Nonce), Convert.ToBase64String(k.Ciphertext), Convert.ToBase64String(k.Tag));

    public WrappedKey ToKey()
    {
        try { return new WrappedKey(Convert.FromBase64String(Nonce), Convert.FromBase64String(Ciphertext), Convert.FromBase64String(Tag)); }
        catch (FormatException) { throw new VaultCryptoException(L("保险库的 vault.json 已损坏。")); }
    }
}

[JsonSerializable(typeof(VaultItem))]
[JsonSerializable(typeof(List<VaultItem>))]
[JsonSerializable(typeof(VaultHeader))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class VaultJsonContext : JsonSerializerContext;
