using System;
using System.IO;
using System.Linq;
using SmartPhoto.Core.Localization;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Localization;

/// <summary>启动时定下界面语言（docs/design/i18n-setup-wizard.md 第 3.5 节、第 5 节）。要在创建任何窗口之前调用。</summary>
internal static class LanguageStartup
{
    public static string TableDirectory => Path.Combine(AppContext.BaseDirectory, "Assets", "i18n");

    /// <param name="existingUser">已经有图库数据（library.db 已经在）：没选过语言时保持简体中文。</param>
    public static void Apply(bool existingUser)
    {
        string[] system;
        try { system = Windows.System.UserProfile.GlobalizationPreferences.Languages.ToArray(); }
        catch (Exception) { system = []; }
        var lang = Loc.Resolve(AppSettings.UiLanguage, existingUser, system);
        AppSettings.UiLanguage = lang;
#if DEBUG
        // 调试版：LocalState\i18n-language.txt 里写一个语言标签（qps = 假语言），这次运行就用它，不改设置
        try
        {
            var flag = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "i18n-language.txt");
            if (File.Exists(flag) && File.ReadAllText(flag).Trim() is { Length: > 0 } forced) lang = forced;
        }
        catch (Exception) { }
#endif
        if (Loc.Use(lang, TableDirectory) is { } problem) App.LogCrash("界面语言", new InvalidDataException(problem));

        // 系统自带的控件（右键菜单、日期选择器）和汉字字形都跟着界面语言（第 3.4 节）。
        // 不打包（MSI 版）时没有这个设置（抛 0x80073D54），系统控件跟着系统语言（docs/design/release.md 第 13.1 节）
        if (lang != Loc.PseudoLanguage && SmartPhoto.Platform.AppInfo.IsPackaged)
        {
            try { Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = lang; }
            catch (Exception ex) { App.LogCrash("界面语言", ex); }
        }
    }
}
