using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.ViewModels;
using SmartPhoto.Views;

namespace SmartPhoto;

/// <summary>
/// 第一次打开的向导（docs/design/i18n-setup-wizard.md 第 2 节、第 5 节）。
/// 只给新用户：图库里还没有文件夹、也没做过向导。已经在用的人（有文件夹）启动时直接记成做完，不出向导。
/// </summary>
public sealed partial class MainWindow
{
    private bool _checkSetupAfterInit;

    /// <summary>窗口刚建好、图库还没载入时调用。<paramref name="libraryExisted"/>：启动前 library.db 已经在。</summary>
    public void BeginSetup(bool libraryExisted)
    {
        if (AppSettings.SetupDone) return;
        // 全新的：马上出向导，不让空图库先闪一下。库已经在的（老用户，或者上次向导做到一半关了）：载入后看有没有文件夹
        if (!libraryExisted) ShowSetup();
        else _checkSetupAfterInit = true;
    }

    /// <summary>图库载入完以后调用。</summary>
    public void AfterInitializeSetup()
    {
        if (_checkSetupAfterInit)
        {
            _checkSetupAfterInit = false;
            if (Vm.Folders.Count > 0) AppSettings.SetupDone = true;
            else ShowSetup();
        }
        if (AppSettings.SetupDone) StartUpdates();   // 向导还开着的，做完再开始
    }

    private bool _setupWired;

    /// <param name="featuresOnly">只问要开哪些功能（从简单用途换到完整功能时）。</param>
    private void ShowSetup(bool featuresOnly = false)
    {
        if (!_setupWired)
        {
            _setupWired = true;
            Setup.Completed += async (_, choices) => await FinishSetupAsync(choices);
            Setup.FeaturesChosen += async (_, choices) => await FinishFeaturesAsync(choices);
            Setup.RestartRequested += (_, _) => _ = RestartAsync();
        }
        Setup.Start(AppWindow.Id, featuresOnly);
        Setup.Visibility = Visibility.Visible;
        // 标题栏里的搜索、选择、导入在向导里用不上
        SearchHost.Visibility = TitleBarButtons.Visibility = Visibility.Collapsed;
    }

    private void HideSetup()
    {
        Setup.Visibility = Visibility.Collapsed;
        SearchHost.Visibility = TitleBarButtons.Visibility = Visibility.Visible;
    }

    private async Task ApplyFeaturesAsync(SetupChoices c)
    {
        if (c.People != Vm.PeopleEnabled) await Vm.SetPeopleEnabledAsync(c.People);
        if (c.Scene != Vm.SceneSearchEnabled) await Vm.SetSceneSearchEnabledAsync(c.Scene);
        if (c.Scene && !Vm.SceneModelInstalled) _ = Vm.DownloadSceneModelsAsync();
        if (c.OcrLanguages is { } langs) Vm.SetOcrLanguages(langs);
        if (c.MapOnline is { } online) AppSettings.MapOnline = online;
    }

    private async Task FinishSetupAsync(SetupChoices c)
    {
        AppSettings.SetupDone = true;
        // 做到最后一页的看到过这个选项；跳过的没看到，先用提示条告诉
        if (c.CheckUpdates is { } check)
        {
            AppSettings.UpdateCheckEnabled = check;
            AppSettings.UpdateCheckAnnounced = true;
        }
        // 先定用途：简单的不分析，功能的开关也不动，换到完整功能时再问
        AppSettings.FeaturesNotChosen = c.Simple;
        AppPurpose.Set(c.Simple);
        StartUpdates();
        HideSetup();
        try
        {
            if (!c.Simple) await ApplyFeaturesAsync(c);

            var errors = new System.Collections.Generic.List<string>();
            foreach (var folder in c.Folders)
                if (await Vm.AddFolderAsync(folder) is { } error) errors.Add($"{folder}\n{error}");
            if (errors.Count > 0)
            {
                await new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    RequestedTheme = CurrentTheme(Content.XamlRoot),
                    Title = L("部分文件夹无法添加"),
                    Content = string.Join("\n\n", errors),
                    CloseButtonText = L("确定"),
                }.ShowAsync();
            }
        }
        catch (Exception ex) { App.LogCrash("向导", ex); }
    }
}
