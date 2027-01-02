using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmartPhoto.Core.Updates;

/// <summary>GitHub 上最新的正式版。</summary>
/// <param name="Version">三段（MSI 只比前三段）。</param>
public sealed record LatestRelease(Version Version, DateTime PublishedUtc);

/// <summary>更新检查记住的东西，存在设置里。</summary>
/// <param name="LastCheckUtc">上次成功查到的时间。</param>
/// <param name="Latest">上次查到的版本：不用每次打开应用都联网，也能接着提示。</param>
/// <param name="Skipped">「跳过此版本」。</param>
/// <param name="SnoozedUntilUtc">点了 ×，到这个时间再提示。</param>
public sealed record UpdateState(bool Enabled, DateTime? LastCheckUtc, LatestRelease? Latest, Version? Skipped, DateTime? SnoozedUntilUtc);

/// <summary>
/// 检查新版本（docs/design/update-and-purpose.md 第 3 节）：只读 GitHub 上公开的版本号，只提示，不下载、不安装。
/// 从返回里只取版本号和发布时间；要打开的网页写在应用里，不用返回的网址和文字。
/// </summary>
public static partial class UpdateCheck
{
    public const string Url = "https://api.github.com/repos/lanhyde/smartphoto/releases/latest";

    /// <summary>查到以后隔这么久再查。</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    /// <summary>没查到，隔这么久再试。</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(6);
    /// <summary>发布满这么久才自动提示：下载页和 winget 有时间跟上，新版有严重问题也来得及撤下。</summary>
    public static readonly TimeSpan MinimumAge = TimeSpan.FromHours(24);
    /// <summary>点 × 以后隔这么久再提示。</summary>
    public static readonly TimeSpan Snooze = TimeSpan.FromDays(7);

    /// <summary>GitHub 要求带程序名。不带版本号，也不带别的标识。</summary>
    public static HttpClient CreateClient(HttpMessageHandler? handler = null)
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(10);
        http.MaxResponseContentBufferSize = 1 << 20;
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(new ProductHeaderValue("SmartPhoto")));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    /// <summary>连不上、返回的不对时 null。</summary>
    public static async Task<LatestRelease?> FetchAsync(HttpClient http, CancellationToken ct = default)
    {
        try
        {
            using var response = await http.GetAsync(Url, ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)) : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    internal static LatestRelease? Parse(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement is { ValueKind: JsonValueKind.Object } root
                   && root.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String
                   && root.TryGetProperty("published_at", out var at) && at.ValueKind == JsonValueKind.String
                   && ParseVersion(tag.GetString()) is { } version && at.TryGetDateTimeOffset(out var published)
                ? new LatestRelease(version, published.UtcDateTime) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>「v1.2.0」「1.2.0.0」→ 1.2.0；别的样子 null。</summary>
    public static Version? ParseVersion(string? text) =>
        text is not null && VersionPattern().Match(text) is { Success: true } m
            ? new Version(Number(m, 1), Number(m, 2), Number(m, 3)) : null;

    private static int Number(Match m, int group) => int.Parse(m.Groups[group].ValueSpan, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\Av?([0-9]{1,5})\.([0-9]{1,5})\.([0-9]{1,5})(?:\.[0-9]{1,5})?\z")]
    private static partial Regex VersionPattern();

    public static bool IsNewer(Version latest, Version current) => ThreeParts(latest) > ThreeParts(current);

    public static Version ThreeParts(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>现在该不该自动联网查。</summary>
    /// <param name="lastFailureUtc">这次打开应用以后，上次没查到的时间。</param>
    public static bool IsDue(UpdateState state, DateTime? lastFailureUtc, DateTime nowUtc) =>
        state.Enabled && Passed(state.LastCheckUtc, Interval, nowUtc) && Passed(lastFailureUtc, RetryAfter, nowUtc);

    /// <summary>要自动提示的版本；不用提示时 null。</summary>
    public static LatestRelease? ToAnnounce(UpdateState state, Version current, DateTime nowUtc) =>
        state is { Enabled: true, Latest: { } latest } && IsNewer(latest.Version, current)
        && (state.Skipped is null || IsNewer(latest.Version, state.Skipped))
        && latest.PublishedUtc + MinimumAge <= nowUtc
        // 电脑的时间往回调过：最多也只等一个 Snooze
        && (state.SnoozedUntilUtc is not { } until || nowUtc >= until || until - nowUtc > Snooze)
            ? latest : null;

    /// <summary>记下的时间比现在还晚（电脑的时间往回调过）时当作已经过了。</summary>
    private static bool Passed(DateTime? since, TimeSpan wait, DateTime nowUtc) =>
        since is not { } t || t > nowUtc || nowUtc - t >= wait;
}
