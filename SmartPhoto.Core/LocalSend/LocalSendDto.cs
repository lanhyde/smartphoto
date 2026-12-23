using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartPhoto.Core.LocalSend;

/// <summary>LocalSend 协议 v2 的 JSON（docs/design/localsend.md 2；github.com/localsend/protocol）。</summary>
public sealed record LocalSendDevice
{
    public string Alias { get; init; } = "";
    public string Version { get; init; } = LocalSendProtocol.Version;
    public string? DeviceModel { get; init; }
    public string? DeviceType { get; init; }
    public string Fingerprint { get; init; } = "";
    public int Port { get; init; } = LocalSendProtocol.DefaultPort;
    public string Protocol { get; init; } = "https";
    public bool Download { get; init; }
    /// <summary>组播时才有：true = 宣告（别人要回应），false = 回应。</summary>
    public bool? Announce { get; init; }
}

public sealed record LocalSendFileMetadata
{
    public DateTimeOffset? Modified { get; init; }
    public DateTimeOffset? Accessed { get; init; }
}

public sealed record LocalSendFile
{
    public string Id { get; init; } = "";
    public string FileName { get; init; } = "";
    public long Size { get; init; }
    public string? FileType { get; init; }
    public string? Sha256 { get; init; }
    public string? Preview { get; init; }
    public LocalSendFileMetadata? Metadata { get; init; }
}

public sealed record LocalSendPrepareUpload
{
    public LocalSendDevice Info { get; init; } = new();
    public Dictionary<string, LocalSendFile> Files { get; init; } = new();
}

public sealed record LocalSendPrepareUploadResponse
{
    public string SessionId { get; init; } = "";
    public Dictionary<string, string> Files { get; init; } = new();
}

public static class LocalSendProtocol
{
    public const string Version = "2.1";
    public const int DefaultPort = 53317;
    public const string MulticastAddress = "224.0.0.167";
    public const string ApiPrefix = "/api/localsend/v2/";

    // 类型信息用源生成器给（Release 裁剪后不能靠反射）
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = LocalSendJsonContext.Default,
    };

    public static T? Parse<T>(ReadOnlySpan<byte> json) where T : class
    {
        try { return JsonSerializer.Deserialize(json, Info<T>()); }
        catch (JsonException) { return null; }
    }

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Info<T>());

    private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> Info<T>() =>
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)Json.GetTypeInfo(typeof(T));
}

[JsonSerializable(typeof(LocalSendDevice))]
[JsonSerializable(typeof(LocalSendPrepareUpload))]
[JsonSerializable(typeof(LocalSendPrepareUploadResponse))]
internal sealed partial class LocalSendJsonContext : JsonSerializerContext;
