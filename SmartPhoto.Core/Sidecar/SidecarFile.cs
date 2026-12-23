using System.Globalization;
using System.Text;
using System.Text.Json;
using SmartPhoto.Core.Editing;

namespace SmartPhoto.Core.Sidecar;

/// <summary>改过的位置：<see cref="UserLocationState.Set"/> / <see cref="UserLocationState.Suggested"/> 带经纬度，<see cref="UserLocationState.Removed"/> 不带。</summary>
public sealed record SidecarLocation(UserLocationState State, double Latitude = 0, double Longitude = 0);

/// <summary>
/// 一张照片存在 sidecar 里的用户数据（docs/design/sidecar.md 2.2）：收藏、改过的拍摄时间、改过的位置、改过的地名、编辑配方。
/// </summary>
/// <param name="TakenAt">改过的拍摄时间，本地时间、不带时区（和数据库一样）。</param>
public sealed record SidecarData(
    DateTime UpdatedAtUtc,
    bool Favorite = false,
    DateTime? TakenAt = null,
    SidecarLocation? Location = null,
    EditRecipe? Edit = null,
    string? Place = null)
{
    /// <summary>什么都没有：不需要 sidecar（有的话删掉）。</summary>
    public bool IsEmpty => !Favorite && TakenAt is null && Location is null && Place is null && (Edit is null || Edit.IsIdentity);

    /// <summary>除了修改时间以外都一样。</summary>
    public bool SameContent(SidecarData other) =>
        Favorite == other.Favorite && TakenAt == other.TakenAt && Location == other.Location && Place == other.Place
        && (Edit is null || Edit.IsIdentity ? other.Edit is null || other.Edit.IsIdentity
            : other.Edit is not null && EditRecipeJson.Serialize(Edit.Normalized()) == EditRecipeJson.Serialize(other.Edit.Normalized()));
}

public enum SidecarReadStatus
{
    Ok,
    /// <summary>没有这个文件。</summary>
    Missing,
    /// <summary>格式版本（或里面的配方版本）比程序新：不读，也不能覆盖。</summary>
    TooNew,
    /// <summary>不是 JSON、不是 SmartPhoto 的、字段不对：不读，也不覆盖。</summary>
    Invalid,
}

/// <summary>
/// 照片旁边的 <c>IMG_1234.JPG.smartphoto.json</c>：读、写、删。原图永远不动。
/// </summary>
public static class SidecarFile
{
    public const string Suffix = ".smartphoto.json";
    public const int CurrentVersion = 1;
    private const string AppName = "SmartPhoto";
    private const string TakenAtFormat = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF";

    public static string PathFor(string photoPath) => photoPath + Suffix;

    public static bool IsSidecarName(string fileName) =>
        fileName.Length > Suffix.Length && fileName.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>sidecar 的路径（或文件名）去掉后缀，就是照片的。</summary>
    public static string PhotoPathOf(string sidecarPath) => sidecarPath[..^Suffix.Length];

    // ---------------- 格式 ----------------

    public static string Serialize(SidecarData data)
    {
        using var mem = new MemoryStream();
        using (var w = new Utf8JsonWriter(mem, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("app", AppName);
            w.WriteNumber("v", CurrentVersion);
            w.WriteString("updatedAt", DateTime.SpecifyKind(data.UpdatedAtUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture));
            if (data.Favorite) w.WriteBoolean("favorite", true);
            if (data.TakenAt is { } t) w.WriteString("takenAt", t.ToString(TakenAtFormat, CultureInfo.InvariantCulture));
            if (data.Location is { } loc)
            {
                w.WriteStartObject("location");
                if (loc.State == UserLocationState.Removed) w.WriteBoolean("removed", true);
                else
                {
                    w.WriteNumber("lat", loc.Latitude);
                    w.WriteNumber("lon", loc.Longitude);
                    w.WriteString("source", loc.State == UserLocationState.Suggested ? "suggested" : "user");
                }
                w.WriteEndObject();
            }
            if (data.Place is { Length: > 0 } place) w.WriteString("place", place);
            if (data.Edit is { IsIdentity: false } recipe)
            {
                w.WritePropertyName("edit");
                using var doc = JsonDocument.Parse(EditRecipeJson.Serialize(recipe.Normalized()));
                doc.RootElement.WriteTo(w);
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(mem.ToArray());
    }

    public static (SidecarReadStatus Status, SidecarData? Data) Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("app", out var app) || app.GetString() != AppName
                || !root.TryGetProperty("v", out var v) || !v.TryGetInt32(out int version) || version < 1)
                return (SidecarReadStatus.Invalid, null);
            if (version > CurrentVersion) return (SidecarReadStatus.TooNew, null);

            if (!root.TryGetProperty("updatedAt", out var u)
                || !DateTime.TryParse(u.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var updated))
                return (SidecarReadStatus.Invalid, null);

            bool favorite = root.TryGetProperty("favorite", out var f) && f.ValueKind == JsonValueKind.True;

            DateTime? takenAt = null;
            if (root.TryGetProperty("takenAt", out var ta))
            {
                if (!DateTime.TryParseExact(ta.GetString(), TakenAtFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                    return (SidecarReadStatus.Invalid, null);
                takenAt = DateTime.SpecifyKind(t, DateTimeKind.Unspecified);
            }

            SidecarLocation? location = null;
            if (root.TryGetProperty("location", out var l))
            {
                if (l.ValueKind != JsonValueKind.Object) return (SidecarReadStatus.Invalid, null);
                if (l.TryGetProperty("removed", out var r) && r.ValueKind == JsonValueKind.True)
                    location = new SidecarLocation(UserLocationState.Removed);
                else if (l.TryGetProperty("lat", out var lat) && lat.TryGetDouble(out double la) && la is >= -90 and <= 90
                         && l.TryGetProperty("lon", out var lon) && lon.TryGetDouble(out double lo) && lo is >= -180 and <= 180)
                {
                    var state = l.TryGetProperty("source", out var s) && s.GetString() == "suggested"
                        ? UserLocationState.Suggested : UserLocationState.Set;
                    location = new SidecarLocation(state, la, lo);
                }
                else return (SidecarReadStatus.Invalid, null);
            }

            // 改过的地名（docs/design/place-override.md）；不是字符串的当没有
            string? place = root.TryGetProperty("place", out var pl) && pl.ValueKind == JsonValueKind.String
                ? Geo.PlaceNameTable.Normalize(pl.GetString()) : null;

            EditRecipe? edit = null;
            if (root.TryGetProperty("edit", out var e))
            {
                try { edit = EditRecipeJson.Parse(e.GetRawText()); }
                catch (NotSupportedException) { return (SidecarReadStatus.TooNew, null); }
                if (edit.IsIdentity) edit = null;
            }

            return (SidecarReadStatus.Ok, new SidecarData(updated, favorite, takenAt, location, edit, place));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return (SidecarReadStatus.Invalid, null);
        }
    }

    // ---------------- 文件 ----------------

    public static (SidecarReadStatus Status, SidecarData? Data) Read(string sidecarPath)
    {
        string json;
        try { json = File.ReadAllText(sidecarPath, Encoding.UTF8); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return (SidecarReadStatus.Missing, null); }
        return Parse(json);
    }

    /// <summary>
    /// 把照片的 sidecar 写成 <paramref name="data"/>；data 为 null 或什么都没有时删掉 sidecar。
    /// 先写临时文件再改名。已有的 sidecar 是新版本写的、或者不是我们的格式时不碰它，返回 false。
    /// 返回写出后文件的修改时间（UTC ticks；删掉了是 null）。IO 失败（只读、拔了）时抛异常，调用方保留「待写」。
    /// </summary>
    public static bool TryWrite(string photoPath, SidecarData? data, out long? writtenMTimeTicks)
    {
        writtenMTimeTicks = null;
        var path = PathFor(photoPath);
        if (File.Exists(path) && Read(path).Status is SidecarReadStatus.TooNew or SidecarReadStatus.Invalid)
            return false;

        if (data is null || data.IsEmpty)
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Serialize(data), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
        writtenMTimeTicks = File.GetLastWriteTimeUtc(path).Ticks;
        return true;
    }
}
