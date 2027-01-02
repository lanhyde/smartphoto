using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SmartPhoto.Platform;

namespace SmartPhoto.ViewModels;

/// <summary>
/// 应用设置。打包运行时放在 ApplicationData.LocalSettings；
/// 不打包运行时（MSI 版，docs/design/release.md 第 13.1 节）放在数据文件夹里的 settings.json。
/// </summary>
public static class AppSettings
{
    private static Windows.Foundation.Collections.IPropertySet? Store
    {
        get
        {
            if (!AppInfo.IsPackaged) return null;
            try
            {
                var settings = Windows.Storage.ApplicationData.Current.LocalSettings;
                // 调试版的测试用户（App.TestProfile）：设置放在单独的一组里
                return App.TestProfile is { } p
                    ? settings.CreateContainer("profile-" + p, Windows.Storage.ApplicationDataCreateDisposition.Always).Values
                    : settings.Values;
            }
            catch (Exception) { return null; }
        }
    }

    private static T? Get<T>(string key)
    {
        object? v = null;
        if (Store is { } s) s.TryGetValue(key, out v);
        else v = SettingsFile.Get(key);
        return v is T t ? t : default;
    }

    private static void Set(string key, object value)
    {
        if (Store is { } s) s[key] = value;
        else SettingsFile.Set(key, value);
    }

    /// <summary>从手机导入的目标根文件夹。默认「图片\SmartPhoto」。</summary>
    public static string ImportRoot
    {
        get => Get<string>(nameof(ImportRoot)) is { Length: > 0 } p ? p : DefaultImportRoot;
        set => Set(nameof(ImportRoot), value);
    }

    /// <summary>上次导出用的选项（docs/design/export-share.md 第 2 节）。</summary>
    public static Core.Metadata.ExportOptions ExportOptions
    {
        get => Core.Metadata.ExportOptions.Parse(Get<string>(nameof(ExportOptions)), Core.Metadata.ExportOptions.Default);
        set => Set(nameof(ExportOptions), value.Serialize());
    }

    /// <summary>上次分享用的选项；默认去掉位置。</summary>
    public static Core.Metadata.ExportOptions ShareOptions
    {
        get => Core.Metadata.ExportOptions.Parse(Get<string>(nameof(ShareOptions)), Core.Metadata.ExportOptions.ShareDefault);
        set => Set(nameof(ShareOptions), value.Serialize());
    }

    // ---------------- 幻灯片放映（docs/design/slideshow.md） ----------------

    /// <summary>每张几秒：3 / 5 / 8，默认 5。</summary>
    public static int SlideshowSeconds
    {
        get => Get<object>(nameof(SlideshowSeconds)) is int s and >= 1 and <= 60 ? s : 5;
        set => Set(nameof(SlideshowSeconds), value);
    }

    /// <summary>推拉（Ken Burns），默认开。</summary>
    public static bool SlideshowKenBurns
    {
        get => Get<object>(nameof(SlideshowKenBurns)) is not bool b || b;
        set => Set(nameof(SlideshowKenBurns), value);
    }

    /// <summary>转场：淡入淡出 / 推拉 / 缩放 / 滑动 / 随机。没设过时沿用以前的「推拉」开关（默认推拉）。</summary>
    public static Core.Timeline.SlideTransition SlideshowTransition
    {
        get => Core.Timeline.SlideTransitions.Parse(Get<string>(nameof(SlideshowTransition)))
               ?? (SlideshowKenBurns ? Core.Timeline.SlideTransition.KenBurns : Core.Timeline.SlideTransition.Fade);
        set => Set(nameof(SlideshowTransition), value.ToString());
    }

    /// <summary>随机顺序，默认关。</summary>
    public static bool SlideshowShuffle
    {
        get => Get<object>(nameof(SlideshowShuffle)) is bool b && b;
        set => Set(nameof(SlideshowShuffle), value);
    }

    /// <summary>背景音乐的文件路径；null = 没有音乐。</summary>
    public static string? SlideshowMusic
    {
        get => Get<string>(nameof(SlideshowMusic)) is { Length: > 0 } p ? p : null;
        set => Set(nameof(SlideshowMusic), value ?? "");
    }

    /// <summary>回忆导出视频上次的清晰度（画面高度）：1080（默认）或 720（docs/design/memory-export.md）。</summary>
    public static int MemoryVideoHeight
    {
        get => Get<object>(nameof(MemoryVideoHeight)) is 720 ? 720 : 1080;
        set => Set(nameof(MemoryVideoHeight), value == 720 ? 720 : 1080);
    }

    /// <summary>回忆导出视频上次选的画面：竖屏 9:16（true）或横屏 16:9（false，默认）（docs/design/memory-export.md 第 13 节）。</summary>
    public static bool MemoryVideoPortrait
    {
        get => Get<object>(nameof(MemoryVideoPortrait)) is true;
        set => Set(nameof(MemoryVideoPortrait), value);
    }

    /// <summary>回忆导出视频上次存到的文件夹；没有（或不在了）用「视频」文件夹。</summary>
    public static string MemoryVideoFolder
    {
        get => Get<string>(nameof(MemoryVideoFolder)) is { Length: > 0 } p && System.IO.Directory.Exists(p)
            ? p : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        set => Set(nameof(MemoryVideoFolder), value);
    }

    /// <summary>通过 LocalSend 接收（docs/design/localsend.md）。默认关；打开后一直开着。</summary>
    public static bool LocalSendEnabled
    {
        get => Get<bool>(nameof(LocalSendEnabled));
        set => Set(nameof(LocalSendEnabled), value);
    }

    /// <summary>自动接收的设备：证书指纹 → 设备名。存成「指纹\t名字」一行一个。</summary>
    public static IReadOnlyDictionary<string, string> LocalSendTrusted
    {
        get
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in (Get<string>(nameof(LocalSendTrusted)) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var tab = line.IndexOf('\t');
                if (tab > 0) map[line[..tab]] = line[(tab + 1)..];
            }
            return map;
        }
        set => Set(nameof(LocalSendTrusted), string.Join("\n", value.Select(kv => $"{kv.Key}\t{kv.Value.Replace('\n', ' ').Replace('\t', ' ')}")));
    }

    /// <summary>用户在 developer.spotify.com 注册的应用的 Client ID（公开值，不是密钥）；null = 没填。</summary>
    public static string? SpotifyClientId
    {
        get => Get<string>(nameof(SpotifyClientId)) is { Length: > 0 } p ? p : null;
        set => Set(nameof(SpotifyClientId), value?.Trim() ?? "");
    }

    /// <summary>在照片旁边保存编辑信息（docs/design/sidecar.md）。默认开。</summary>
    public static bool SaveSidecars
    {
        get => Get<object>(nameof(SaveSidecars)) is not bool b || b;
        set => Set(nameof(SaveSidecars), value);
    }

    /// <summary>识别照片里的人物和宠物（docs/design/people-pets.md 第 7 节、第 11 节第 3 条）。默认开；关掉时删掉全部人脸数据。</summary>
    public static bool PeopleEnabled
    {
        get => Get<object>(nameof(PeopleEnabled)) is not bool b || b;
        set => Set(nameof(PeopleEnabled), value);
    }

    /// <summary>按照片内容搜索（docs/design/scene-search.md 第 7 节）。默认开；关掉时删掉全部内容特征。</summary>
    public static bool SceneSearchEnabled
    {
        get => Get<object>(nameof(SceneSearchEnabled)) is not bool b || b;
        set => Set(nameof(SceneSearchEnabled), value);
    }

    /// <summary>大图的查询面板里显示「在维基百科上看」（docs/design/visual-lookup.md 第 8 节）。默认显示。</summary>
    public static bool LookupWikipediaButton
    {
        get => Get<object>(nameof(LookupWikipediaButton)) is not bool b || b;
        set => Set(nameof(LookupWikipediaButton), value);
    }

    /// <summary>上次卡通化每百万像素用了几秒（估进度用）；没用过为 null。</summary>
    public static double? CartoonSecondsPerMegapixel
    {
        get => double.TryParse(Get<string>(nameof(CartoonSecondsPerMegapixel)), System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
        set => Set(nameof(CartoonSecondsPerMegapixel), value?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "");
    }

    public static string DefaultImportRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "SmartPhoto");

    /// <summary>上次清理旧缩略图缓存：什么时候（UTC ticks，0 = 没清理过）、删了几个文件、多少字节。</summary>
    public static (long AtUtcTicks, int Files, long Bytes) LastThumbnailCleanup
    {
        get => (Get<long>("ThumbCleanupAt"), Get<int>("ThumbCleanupFiles"), Get<long>("ThumbCleanupBytes"));
        set
        {
            Set("ThumbCleanupAt", value.AtUtcTicks);
            Set("ThumbCleanupFiles", value.Files);
            Set("ThumbCleanupBytes", value.Bytes);
        }
    }

    /// <summary>
    /// 文字识别用哪几种语言（式样书 docs/design/ocr.md 第 9 节第 1 条）。没设过时按系统装了的语言自动选；
    /// 设过的里面已经被卸载的语言会被去掉。
    /// </summary>
    public static IReadOnlyList<string> OcrLanguages
    {
        get
        {
            var stored = Get<string>(nameof(OcrLanguages));
            if (stored is null) return Imaging.WinRtOcrRecognizer.DefaultLanguages();
            var installed = Imaging.WinRtOcrRecognizer.InstalledLanguages().Select(l => l.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return stored.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(installed.Contains).ToList();
        }
        set => Set(nameof(OcrLanguages), string.Join(",", value));
    }

    /// <summary>
    /// 地图用不用在线街道地图（式样书 docs/design/map.md 第 9 节第 1 条）：null = 还没问过，第一次打开地图时问。
    /// </summary>
    public static bool? MapOnline
    {
        get => Get<string>(nameof(MapOnline)) switch { "1" => true, "0" => false, _ => null };
        set => Set(nameof(MapOnline), value switch { true => "1", false => "0", null => "" });
    }

    /// <summary>上次看的地图位置（经度, 纬度, 缩放级别）；没看过为 null。</summary>
    public static (double Lng, double Lat, double Zoom)? MapView
    {
        get
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return Get<string>(nameof(MapView))?.Split(',') is [var a, var b, var c]
                   && double.TryParse(a, inv, out var lng) && double.TryParse(b, inv, out var lat) && double.TryParse(c, inv, out var z)
                ? (lng, lat, z) : null;
        }
        set => Set(nameof(MapView), value is { } v
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{v.Lng},{v.Lat},{v.Zoom}") : "");
    }

    /// <summary>
    /// 「调整位置」里最近用过的位置（最新的在前，最多 8 个；docs/design/date-location.md 3.4）。
    /// 存成一行一个「纬度 Tab 经度 Tab 名字」。
    /// </summary>
    public static IReadOnlyList<(double Lat, double Lon, string Label)> RecentLocations
    {
        get
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var list = new List<(double, double, string)>();
            foreach (var line in (Get<string>(nameof(RecentLocations)) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Split('\t') is [var a, var b, var name]
                    && double.TryParse(a, inv, out var lat) && double.TryParse(b, inv, out var lon))
                    list.Add((lat, lon, name));
            }
            return list;
        }
        set => Set(nameof(RecentLocations), string.Join('\n', value.Select(r => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{r.Lat:R}\t{r.Lon:R}\t{r.Label.Replace('\t', ' ').Replace('\n', ' ')}"))));
    }

    /// <summary>用户确认过目标文件夹（第一次导入时问一次）。</summary>
    public static bool ImportRootConfirmed
    {
        get => Get<bool>(nameof(ImportRootConfirmed));
        set => Set(nameof(ImportRootConfirmed), value);
    }

    /// <summary>颜色模式：0 = 跟随系统（默认），1 = 浅色，2 = 深色。设置 › 外观。</summary>
    public static int ColorMode
    {
        get => Get<int>(nameof(ColorMode)) is var m and >= 0 and <= 2 ? m : 0;
        set => Set(nameof(ColorMode), value);
    }

    /// <summary>「最近删除」按哪个日期排：拍摄日期（默认）/ 删除日期。</summary>
    public static Core.Timeline.TimelineDateKey TrashSortKey
    {
        get => Get<int>(nameof(TrashSortKey)) == (int)Core.Timeline.TimelineDateKey.TrashedAt
            ? Core.Timeline.TimelineDateKey.TrashedAt : Core.Timeline.TimelineDateKey.TakenAt;
        set => Set(nameof(TrashSortKey), (int)value);
    }

    /// <summary>「最近删除」旧的在前；默认新的在前。</summary>
    public static bool TrashSortAscending
    {
        get => Get<bool>(nameof(TrashSortAscending));
        set => Set(nameof(TrashSortAscending), value);
    }

    /// <summary>私密相册的保险库文件夹（docs/design/private-album.md）。默认「文档\SmartPhoto Private」，第一次设置时可以换。</summary>
    public static string VaultRoot
    {
        get => Get<string>(nameof(VaultRoot)) is { Length: > 0 } p ? p : DefaultVaultRoot;
        set => Set(nameof(VaultRoot), value);
    }

    public static string DefaultVaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SmartPhoto Private");

    /// <summary>设置过私密相册（之后文件夹找不到了，就提示「可能在拔掉的硬盘上」，而不是当成第一次用）。</summary>
    public static bool VaultConfigured
    {
        get => Get<bool>(nameof(VaultConfigured));
        set => Set(nameof(VaultConfigured), value);
    }

    /// <summary>移进私密相册后数据库的空闲空间没清成（数据库正被别处用着）：下次启动再清。</summary>
    public static bool VaultScrubPending
    {
        get => Get<bool>(nameof(VaultScrubPending));
        set => Set(nameof(VaultScrubPending), value);
    }

    // ---------------- 界面语言（docs/design/i18n-setup-wizard.md 第 5 节） ----------------

    /// <summary>界面语言（Loc.Supported 里的标签）；null = 还没定过，启动时按 Loc.Resolve 定下来存好。</summary>
    public static string? UiLanguage
    {
        get => Get<string>(nameof(UiLanguage)) is { Length: > 0 } s ? s : null;
        set => Set(nameof(UiLanguage), value ?? "");
    }

    /// <summary>第一次打开的向导做完或跳过了（已经在用的人启动时直接记成做完）。</summary>
    public static bool SetupDone
    {
        get => Get<bool>(nameof(SetupDone));
        set => Set(nameof(SetupDone), value);
    }

    /// <summary>向导里换了语言、重新打开以后从第几步接着来（0 = 从头）。用一次就清掉。</summary>
    public static int SetupResumePage
    {
        get => Get<int>(nameof(SetupResumePage));
        set => Set(nameof(SetupResumePage), value);
    }

    // ---------------- 用途（docs/design/update-and-purpose.md 第 4、5 节） ----------------

    /// <summary>「简单看图和调色」。用 <see cref="AppPurpose"/> 读和改。</summary>
    public static bool SimpleMode
    {
        get => Get<bool>(nameof(SimpleMode));
        set => Set(nameof(SimpleMode), value);
    }

    /// <summary>向导里选了简单用途，还没问过要开哪些功能：第一次换到「完整功能」时问。</summary>
    public static bool FeaturesNotChosen
    {
        get => Get<bool>(nameof(FeaturesNotChosen));
        set => Set(nameof(FeaturesNotChosen), value);
    }

    // ---------------- 检查新版本（docs/design/update-and-purpose.md） ----------------

    public static bool UpdateCheckEnabled
    {
        get => Get<object>(nameof(UpdateCheckEnabled)) is not bool b || b;
        set => Set(nameof(UpdateCheckEnabled), value);
    }

    /// <summary>已经告诉过用户会联网检查。没告诉过之前不自动查。</summary>
    public static bool UpdateCheckAnnounced
    {
        get => Get<bool>(nameof(UpdateCheckAnnounced));
        set => Set(nameof(UpdateCheckAnnounced), value);
    }

    /// <summary>更新检查记住的东西（开关用 <see cref="UpdateCheckEnabled"/> 改，这里只读）。</summary>
    public static Core.Updates.UpdateState Updates
    {
        get
        {
            static DateTime? Time(string key) => Get<long>(key) is > 0 and var t && t <= DateTime.MaxValue.Ticks ? new DateTime(t, DateTimeKind.Utc) : null;
            static Version? Number(string key) => Core.Updates.UpdateCheck.ParseVersion(Get<string>(key));
            return new(UpdateCheckEnabled, Time("UpdateLastCheck"),
                Number("UpdateLatest") is { } v && Time("UpdateLatestPublished") is { } at ? new(v, at) : null,
                Number("UpdateSkipped"), Time("UpdateSnoozedUntil"));
        }
        set
        {
            Set("UpdateLastCheck", value.LastCheckUtc?.Ticks ?? 0L);
            Set("UpdateLatest", value.Latest?.Version.ToString() ?? "");
            Set("UpdateLatestPublished", value.Latest?.PublishedUtc.Ticks ?? 0L);
            Set("UpdateSkipped", value.Skipped?.ToString() ?? "");
            Set("UpdateSnoozedUntil", value.SnoozedUntilUtc?.Ticks ?? 0L);
        }
    }

    // ---------------- 备份（docs/design/backup.md） ----------------

    /// <summary>上次备份到哪个文件夹（下次默认还用它，增量靠它）。</summary>
    public static string BackupFolder
    {
        get => Get<string>(nameof(BackupFolder)) ?? "";
        set => Set(nameof(BackupFolder), value);
    }

    /// <summary>分包时每个包最大多少 GB；0 = 打成一个文件。默认 4（FAT32 的 U 盘放得下）。</summary>
    public static int BackupMaxGb
    {
        get => Get<int?>(nameof(BackupMaxGb)) ?? 4;
        set => Set(nameof(BackupMaxGb), value);
    }

    /// <summary>私密相册一起备份（第 10 节第 8 条，默认带上）。</summary>
    public static bool BackupIncludeVault
    {
        get => !Get<bool>("BackupSkipVault");
        set => Set("BackupSkipVault", !value);
    }
}
