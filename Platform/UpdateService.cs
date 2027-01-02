using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using SmartPhoto.Core.Updates;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Platform;

/// <summary>
/// 检查新版本（docs/design/update-and-purpose.md 第 2、3 节）：只有安装包版有。启动 30 秒后查，开着时每 24 小时查一次。
/// 只在界面线程上用。
/// </summary>
internal static class UpdateService
{
    private static readonly HttpClient Http = UpdateCheck.CreateClient();
    private static DispatcherQueueTimer? _timer;
    private static DateTime? _lastFailure;

    /// <summary>打包版（开发版）不检查。</summary>
    public static bool IsAvailable => !AppInfo.IsPackaged;

    /// <summary>有要提示的新版本。同一版可能触发多次。</summary>
    public static event Action<Version>? Found;

    /// <summary>
    /// 启动时（有向导的话在做完以后）调一次。还没告诉过用户会联网检查的（从旧版升级、跳过了向导），
    /// 这次只告诉，不联网，下次打开应用才开始查。
    /// </summary>
    /// <returns>要告诉用户。</returns>
    public static bool Start(DispatcherQueue queue)
    {
        if (!IsAvailable || _timer is not null) return false;
        if (!AppSettings.UpdateCheckAnnounced)
        {
            AppSettings.UpdateCheckAnnounced = true;
            return AppSettings.UpdateCheckEnabled;
        }
        _timer = queue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(30);
        _timer.Tick += async (timer, _) =>
        {
            timer.Interval = TimeSpan.FromMinutes(30);
            try
            {
                if (UpdateCheck.IsDue(AppSettings.Updates, _lastFailure, DateTime.UtcNow)) await FetchAsync();
                if (UpdateCheck.ToAnnounce(AppSettings.Updates, AppInfo.Version, DateTime.UtcNow) is { } r) Found?.Invoke(r.Version);
            }
            catch (Exception e) { App.LogCrash("检查新版本", e); }
        };
        _timer.Start();
        return false;
    }

    /// <summary>「检查新版本」：马上查，不管开关、跳过和发布了多久。</summary>
    /// <returns>查没查到；有新版本时是哪一版。</returns>
    public static async Task<(bool Ok, Version? Newer)> CheckNowAsync() =>
        await FetchAsync() is not { } r ? (false, null) : (true, UpdateCheck.IsNewer(r.Version, AppInfo.Version) ? r.Version : null);

    public static void Skip(Version version) => AppSettings.Updates = AppSettings.Updates with { Skipped = version };

    public static void Snooze() => AppSettings.Updates = AppSettings.Updates with { SnoozedUntilUtc = DateTime.UtcNow + UpdateCheck.Snooze };

    private static async Task<LatestRelease?> FetchAsync()
    {
        var latest = await UpdateCheck.FetchAsync(Http);
        if (latest is null) _lastFailure = DateTime.UtcNow;
        // 等的时候用户可能改了开关，所以这时再读一次
        else AppSettings.Updates = AppSettings.Updates with { LastCheckUtc = DateTime.UtcNow, Latest = latest };
        return latest;
    }
}
