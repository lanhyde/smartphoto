using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using SmartPhoto.Views;

namespace SmartPhoto;

/// <summary>
/// 人物与宠物（docs/design/people-pets.md 第 2 节）：人物页的入口、一个人的照片（和回忆的「看全部照片」一样：
/// 主区域换成这些照片的网格，标题上方「← 人物」，侧边栏仍然选着「人物」），标题旁「起名字」「更多」。
/// </summary>
public sealed partial class MainWindow
{
    private PersonSummary? _personShown;
    private HashSet<long> _personPhotoIds = [];
    private int _personVersion;

    private void InitializePeople()
    {
        PeoplePageView.Initialize(Vm);
        PeoplePageView.ShowPersonRequested += (_, p) => _ = ShowPersonPhotosAsync(p.Id);
        PeoplePageView.OpenSettingsRequested += (_, _) => NavSettings.IsChecked = true;
        // 正在看的这个人变了（新识别的照片归进来、合并、改名字）：重新读
        Vm.FaceResultsChanged += (_, _) => { if (_section == Section.PersonPhotos && _personShown is { } p) _ = ShowPersonPhotosAsync(p.Id, refresh: true); };
        // 搜索结果里有名字：名字、分组变了时重新搜（和文字识别一样）
        Vm.FaceResultsChanged += Vm_OcrResultsChanged;
        // 大图信息里的「人物」：点名字关掉大图，看他 / 她的照片（侧边栏换到「人物」）
        Viewer.PeopleResolver = async id =>
            (await Vm.GetPhotoPeopleAsync(id)).Select(p => (p.Id, p.Name ?? (p.Kind == FaceKind.Person ? L("未命名的人物") : L("未命名的宠物")))).ToList();
        Viewer.ShowPersonRequested += (_, id) => ShowPersonFromViewer(id);
        // 起了名字以后后台算出这个人的回忆：「放映回忆」按钮跟着出来
        Vm.MemoriesChanged += (_, _) => UpdatePersonMemoryButton();
    }

    /// <summary>正在看的这个人的回忆（起了名字、照片够的才有）。</summary>
    private StoredMemory? PersonMemory() =>
        _personShown is { } p ? Vm.StoredMemories.FirstOrDefault(m => m.Id == $"person:{p.Id}") : null;

    private void UpdatePersonMemoryButton() =>
        PersonMemoryButton.Visibility = PersonMemory() is not null ? Visibility.Visible : Visibility.Collapsed;

    private void PersonMemory_Click(object sender, RoutedEventArgs e)
    {
        if (PersonMemory() is { } m) PlayMemory(m);
    }

    /// <summary>
    /// 打开一个人的照片。refresh：已经在看，只换照片和标题（不滚回最上面）；这个人没了（被合并走了）回到人物页。
    /// </summary>
    private async Task ShowPersonPhotosAsync(long personId, bool refresh = false)
    {
        int version = ++_personVersion;
        try
        {
            var persons = await Vm.GetPersonsAsync();
            var ids = await Vm.GetPersonPhotoIdsAsync(personId);
            if (version != _personVersion) return;
            if (refresh && _section != Section.PersonPhotos) return;
            var person = persons.FirstOrDefault(p => p.Id == personId);
            if (person is null)
            {
                if (_section == Section.PersonPhotos) ShowSection(Section.People);
                return;
            }
            _personShown = person;
            PersonNameButtonText.Text = person.Name is null ? L("命名") : L("重命名");
            UpdatePersonMemoryButton();
            BuildPersonMenu();
            _ = UpdateSuggestionsAsync(person, version);
            if (refresh)
            {
                if (!ids.SetEquals(_personPhotoIds))
                {
                    _personPhotoIds = ids;
                    TimelineView.SetIndex(CurrentViewIndex());
                }
                ApplyHeader();
                return;
            }
            _personPhotoIds = ids;
            ShowSection(Section.PersonPhotos);
        }
        catch (Exception ex) { App.LogCrash("人物：打开照片", ex); }
    }

    private void ShowPersonFromViewer(long personId)
    {
        Viewer.Close();
        if (_section == Section.Search) SearchBox.Text = "";
        // 侧边栏先选中「人物」（Nav_Checked 会显示人物页），再打开这个人的照片
        if (NavPeople.IsChecked != true) NavPeople.IsChecked = true;
        _ = ShowPersonPhotosAsync(personId);
    }

    private string PersonTitle() => _personShown is { } p ? p.Name ?? (p.Kind == FaceKind.Person ? L("未命名的人物") : L("未命名的宠物")) : L("人物");

    private async void PersonName_Click(object sender, RoutedEventArgs e)
    {
        if (_personShown is not { } p) return;
        try { await AfterPersonChangeAsync(await PeopleDialogs.RenameAsync(Content.XamlRoot, Vm, p)); }
        catch (Exception ex) { App.LogCrash("人物：起名字", ex); }
    }

    /// <summary>标题旁「更多」的菜单（打开这个人、他变了时重建：空的 MenuFlyout 点了不弹出，不能等 Opening 再填）。</summary>
    private void BuildPersonMenu()
    {
        PersonMoreMenu.Items.Clear();
        if (_personShown is not { } p) return;
        var merge = new MenuFlyoutItem { Text = L("合并到…"), Icon = new FontIcon { Glyph = "" } };
        merge.Click += async (_, _) =>
        {
            try { await AfterPersonChangeAsync(await PeopleDialogs.MergeAsync(Content.XamlRoot, Vm, p)); }
            catch (Exception ex) { App.LogCrash("人物：合并", ex); }
        };
        PersonMoreMenu.Items.Add(merge);
        var hide = new MenuFlyoutItem
        {
            Text = p.Hidden ? L("在人物页面显示") : L("隐藏"),
            Icon = new FontIcon { Glyph = p.Hidden ? "" : "" },
        };
        hide.Click += async (_, _) =>
        {
            try
            {
                await Vm.SetPersonHiddenAsync(p.Id, !p.Hidden);
                var who = PeopleShelf.DisplayName(p);
                ShowResult(p.Hidden ? L($"{who}已重新显示在人物页面上") : L($"已隐藏{who}（可在人物页面底部的「显示已隐藏项」中找到）"),
                    L("撤销"), () => Vm.SetPersonHiddenAsync(p.Id, p.Hidden));
            }
            catch (Exception ex) { App.LogCrash("人物：藏起来", ex); }
        };
        PersonMoreMenu.Items.Add(hide);
    }

    /// <summary>起名字、合并以后：看合并进去的那个人，提示条（合并可以撤销，撤销后回到原来那个人）。</summary>
    private async Task AfterPersonChangeAsync(PeopleDialogs.Outcome? outcome)
    {
        if (outcome is null) return;
        if (outcome.Merge is { } undo)
        {
            await ShowPersonPhotosAsync(outcome.PersonId);
            ShowResult(outcome.Message, L("撤销"), async () =>
            {
                if (await Vm.UndoMergeAsync(undo)) await ShowPersonPhotosAsync(undo.From);
                else ShowResult(L("无法撤销：合并后已有更改"));
            });
        }
        else ShowResult(outcome.Message);
    }

    // ---------------- 改错（第 5 步） ----------------

    private IReadOnlyList<FaceCropSource> _suggestions = [];

    /// <summary>「这不是 ××」按钮上的字。</summary>
    private string NotPersonText() => _personShown switch
    {
        { Name: { } name } => L($"这不是{name}"),
        { Kind: FaceKind.Person } => L("这不是此人"),
        _ => L("这不是此宠物"),
    };

    /// <summary>标题旁「可能也是他 / 她（N）」：后台算候选，有才显示。</summary>
    private async Task UpdateSuggestionsAsync(PersonSummary person, int version)
    {
        try
        {
            var list = await Vm.SuggestFacesAsync(person.Id);
            if (version != _personVersion || _personShown?.Id != person.Id) return;
            _suggestions = list;
            PersonSuggestButton.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var who = person.Kind == FaceKind.Person ? L("他 / 她") : L("它");
            PersonSuggestText.Text = list.Count >= ViewModels.MainViewModel.MaxFaceSuggestions
                ? L($"可能也是{who}（{list.Count:N0}+）") : L($"可能也是{who}（{list.Count:N0}）");
        }
        catch (Exception ex) { App.LogCrash("人物：可能也是", ex); }
    }

    private async void PersonSuggest_Click(object sender, RoutedEventArgs e)
    {
        if (_personShown is not { } p || _suggestions.Count == 0) return;
        try
        {
            var result = await FaceReviewDialog.ShowAsync(Content.XamlRoot, Vm, p, _suggestions);
            Vm.NotifyPeopleChanged();   // 刷新这个人的照片、候选、人物页
            if (result.Yes + result.No > 0)
                ShowResult(result.Yes > 0 && result.No > 0 ? L($"已添加 {result.Yes:N0} 张，{result.No:N0} 张不是")
                         : result.Yes > 0 ? L($"已添加 {result.Yes:N0} 张") : L($"{result.No:N0} 张不是，今后不再询问"));
        }
        catch (Exception ex) { App.LogCrash("人物：可能也是", ex); }
    }

    /// <summary>多选几张 →「这不是 ××」：这个人在这几张里的脸拿出来，可以撤销。</summary>
    private async void SelNotPerson_Click(object sender, RoutedEventArgs e)
    {
        var ids = TimelineView.SelectedIds;
        if (_personShown is not { } p || ids.Count == 0) return;
        try
        {
            var undo = await Vm.RejectFacesAsync(p.Id, ids.ToList());
            EndSelection();
            if (undo is null) return;
            int photos = ids.Count;
            ShowResult(L($"已从{(p.Name is null ? L("此组") : L($"「{p.Name}」"))}中移除 {photos:N0} 张"), L("撤销"), async () =>
            {
                if (!await Vm.UndoRejectFacesAsync(undo)) ShowResult(L("无法撤销：此组已不存在"));
            });
        }
        catch (Exception ex) { App.LogCrash("人物：这不是", ex); }
    }
}
