using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using SmartPhoto.ViewModels;
using SmartPhoto.Views;

namespace SmartPhoto;

/// <summary>用途（docs/design/update-and-purpose.md 第 4、5 节）：侧边栏等处的入口跟着变，设置里换用途。</summary>
public sealed partial class MainWindow
{
    private void InitializePurpose()
    {
        AppPurpose.Changed += ApplyPurpose;
        SettingsPage.PurposeRequested += async (_, simple) =>
        {
            try { await ChangePurposeAsync(simple); }
            catch (Exception ex) { App.LogCrash("换用途", ex); }
            finally { SettingsPage.ApplyPurpose(); }
        };
        ApplyPurpose();
    }

    private void ApplyPurpose()
    {
        var full = AppPurpose.IsFull ? Visibility.Visible : Visibility.Collapsed;
        NavMemories.Visibility = NavMap.Visibility = NavPeople.Visibility = NavCardButton.Visibility = SelCardButton.Visibility = full;
        SearchBox.PlaceholderText = AppPurpose.IsFull ? L("搜索日期、地点、照片中的文字…") : L("搜索日期、地点、文件名…");
        SettingsPage.ApplyPurpose();
        if (AppPurpose.IsSimple && _section is Section.Memories or Section.Map or Section.People or Section.MapPlace or Section.MemoryPhotos or Section.PersonPhotos or Section.LocationSuggest)
            NavLibrary.IsChecked = true;
    }

    /// <summary>
    /// 设置里换用途。不删数据、不动各个功能的开关。向导里选的是简单、第一次换到完整时，先问要开哪些功能
    /// （已经有人物的除外：比如恢复过备份，在那一页不选「人物」会把名字删掉）。
    /// </summary>
    private async Task ChangePurposeAsync(bool simple)
    {
        if (!simple && AppSettings.FeaturesNotChosen)
        {
            if ((await Vm.GetPersonsAsync()).Any()) AppSettings.FeaturesNotChosen = false;
            else
            {
                ShowSetup(featuresOnly: true);   // 选好以后在 FinishFeaturesAsync 里换
                return;
            }
        }
        AppPurpose.Set(simple);
    }

    /// <summary>选好了要开的功能；null = 取消，用途不变。</summary>
    private async Task FinishFeaturesAsync(SetupChoices? c)
    {
        HideSetup();
        try
        {
            if (c is null) return;
            await ApplyFeaturesAsync(c);
            AppSettings.FeaturesNotChosen = false;
            AppPurpose.Set(false);   // 功能都设好再换，不然没选的也会先开始分析
        }
        catch (Exception ex) { App.LogCrash("选功能", ex); }
        finally { SettingsPage.ApplyPurpose(); }
    }
}
