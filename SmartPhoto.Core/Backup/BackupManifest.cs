using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.Backup;

/// <summary>备份里的一个文件是什么（docs/design/backup.md 第 3 节）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BackupFileKind>))]
public enum BackupFileKind
{
    /// <summary>图库里的照片、视频（包括实况照片的视频部分、RAW）。</summary>
    Photo,
    /// <summary>照片旁边的 .smartphoto.json。</summary>
    Sidecar,
    /// <summary>图库数据库的快照（只有用户数据，每次备份都重新打一份）。</summary>
    Database,
    /// <summary>导入的 LUT。</summary>
    Lut,
    /// <summary>私密相册的保险库文件（本来就是加密的，原样放）。</summary>
    Vault,
}

/// <summary>
/// 一个备份文件夹的清单 <c>backup.json</c>：每次备份写完（核对过）一个包就更新一次，所以总是完整的——
/// 恢复时只看最新的这一份就知道每个文件在哪个包里；下次备份（增量）也靠它（第 4 节）。
/// </summary>
public sealed class BackupManifest
{
    /// <summary>清单格式。比程序认识的新时不读（和配方一样）。</summary>
    public const int CurrentFormat = 1;

    public const string FileName = "backup.json";

    /// <summary>包里那份清单的位置。</summary>
    public const string EntryName = "SmartPhoto/backup.json";

    public int Format { get; set; } = CurrentFormat;
    /// <summary>写这份清单的程序版本（只是给人看）。</summary>
    public string? App { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public List<BackupArchiveInfo> Archives { get; set; } = [];
    public List<BackupEntry> Entries { get; set; } = [];

    public string Serialize() => JsonSerializer.Serialize(this, BackupJsonContext.Default.BackupManifest);

    /// <summary>读清单。格式比程序新时抛 <see cref="NotSupportedException"/>，坏了抛 <see cref="FormatException"/>。</summary>
    public static BackupManifest Parse(string json)
    {
        BackupManifest? m;
        try { m = JsonSerializer.Deserialize(json, BackupJsonContext.Default.BackupManifest); }
        catch (JsonException ex) { throw new FormatException(L("备份清单已损坏：") + ex.Message, ex); }
        if (m is null) throw new FormatException(L("备份清单为空"));
        if (m.Format > CurrentFormat) throw new NotSupportedException(L($"此备份由新版本 SmartPhoto 创建（格式 {m.Format}），请先更新程序"));
        if (m.Format < 1) throw new FormatException(L($"备份清单格式无效：{m.Format}"));
        return m;
    }

    /// <summary>读备份文件夹里的清单；没有时 null。</summary>
    public static BackupManifest? Load(string folder)
    {
        var path = Path.Combine(folder, FileName);
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
    }

    /// <summary>写到备份文件夹（先写临时文件再换掉，写到一半断电不会留下半个清单）。</summary>
    public void Save(string folder)
    {
        var path = Path.Combine(folder, FileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Serialize());
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>备份文件夹里的一个包。</summary>
public sealed class BackupArchiveInfo
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public int Files { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>清单里的一个文件。</summary>
public sealed class BackupEntry
{
    /// <summary>备份时它在这台电脑上的完整路径（恢复到原来的位置用；增量时按它对上）。数据库快照是 <see cref="BackupFile.DatabaseSource"/>。</summary>
    public string Source { get; set; } = "";
    /// <summary>在包里的路径（「照片/E_Belinda_个人文件/2019/IMG_0001.JPG」）。</summary>
    public string Entry { get; set; } = "";
    /// <summary>在哪个包里（文件名）。</summary>
    public string Archive { get; set; } = "";
    public long Size { get; set; }
    /// <summary>文件修改时间（UTC ticks）。</summary>
    public long MTime { get; set; }
    /// <summary>内容指纹（图库的 content_fp，十六进制）；还没算的照片、sidecar 等是 null。移动过位置的照片靠它认出来。</summary>
    public string? Fp { get; set; }
    public uint Crc { get; set; }
    public BackupFileKind Kind { get; set; }
    /// <summary>备份时在图库里的 id（和包里数据库快照里的对得上，恢复时合并用户数据靠它）。</summary>
    public long? PhotoId { get; set; }
    /// <summary>图库里已经没有了（包里的还留着，第 10 节第 5 条）。</summary>
    public bool Deleted { get; set; }
}

// 源生成：发布版开了裁剪，不能靠反射序列化
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    WriteIndented = false)]
[JsonSerializable(typeof(BackupManifest))]
internal sealed partial class BackupJsonContext : JsonSerializerContext;
