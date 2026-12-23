using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using SmartPhoto.Imaging;
using SmartPhoto.ViewModels;
using Windows.System;

namespace SmartPhoto.Views;

/// <summary>
/// 起名字、合并到…（docs/design/people-pets.md 第 6 节）。人物页和「一个人的照片」共用。
/// 做完返回结果（之后看哪个人、撤销用的记录、提示的话），调用方显示提示条。
/// </summary>
public static class PeopleDialogs
{
    public sealed record Outcome(long PersonId, PersonMergeUndo? Merge, string Message);

    /// <summary>起名字。起了和同一类里别人一样的名字时问要不要合并。取消、没改返回 null。</summary>
    public static async Task<Outcome?> RenameAsync(XamlRoot root, MainViewModel vm, PersonSummary person)
    {
        var input = await AskNameAsync(root, person);
        if (input is null) return null;
        var name = LibraryDatabase.NormalizePersonName(input);
        if (name == person.Name) return null;
        if (name is not null && (await vm.FindPersonsByNameAsync(person.Kind, name, person.Id)) is [var same, ..])
        {
            var ask = new ContentDialog
            {
                XamlRoot = root,
                Title = L($"已存在名为「{name}」的{(person.Kind == FaceKind.Person ? L("人") : L("宠物"))}"),
                Content = L("是否为同一个？合并后照片将放在一起，可撤销。"),
                PrimaryButtonText = L("合并"),
                SecondaryButtonText = L("否，两者同名"),
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            switch (await ask.ShowAsync())
            {
                case ContentDialogResult.Primary:
                    var undo = await vm.MergePersonsAsync(person.Id, same);
                    return undo is null ? null : new Outcome(same, undo, L($"已合并到「{name}」"));
                case ContentDialogResult.None:
                    return null;
            }
        }
        await vm.RenamePersonAsync(person.Id, name);
        return new Outcome(person.Id, null, name is null ? L("已移除名字") : L($"已命名为「{name}」"));
    }

    /// <summary>合并到…：选另一个人，把这个人并进去。取消返回 null。</summary>
    public static async Task<Outcome?> MergeAsync(XamlRoot root, MainViewModel vm, PersonSummary person)
    {
        var all = await vm.GetPersonsAsync();
        var targets = PeopleShelf.MergeTargets(all, person);
        if (await PickAsync(root, vm.FaceAvatars, person, targets) is not { } target) return null;
        var undo = await vm.MergePersonsAsync(person.Id, target.Id);
        if (undo is null) return null;
        var into = target.Name ?? person.Name;
        return new Outcome(target.Id, undo, into is null ? L("已合并") : L($"已合并到「{into}」"));
    }

    private static async Task<string?> AskNameAsync(XamlRoot root, PersonSummary person)
    {
        var box = new TextBox
        {
            Text = person.Name ?? "",
            PlaceholderText = person.Kind == FaceKind.Person ? L("姓名、昵称") : L("宠物的名字"),
            MaxLength = 60,
        };
        box.SelectAll();
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = person.Name is null ? L("命名") : L("重命名"),
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    box,
                    new TextBlock
                    {
                        Text = L("名字仅保存在本机，不写入照片。留空则移除名字。"),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"],
                    },
                },
            },
            PrimaryButtonText = L("确定"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { e.Handled = true; dialog.Hide(); dialog.Tag = "ok"; }
        };
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary || dialog.Tag is "ok" ? box.Text : null;
    }

    private static async Task<PersonSummary?> PickAsync(XamlRoot root, FaceAvatarService avatars, PersonSummary from,
        IReadOnlyList<PersonSummary> targets)
    {
        PersonSummary? picked = null;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = L($"将{PeopleShelf.DisplayName(from)}合并到…"),
            CloseButtonText = L("取消"),
        };
        if (targets.Count == 0)
        {
            dialog.Content = new TextBlock
            {
                Text = from.Kind == FaceKind.Person ? L("人物页面中没有其他可合并的人。") : L("人物页面中没有其他可合并的宠物。"),
                TextWrapping = TextWrapping.Wrap,
            };
            await dialog.ShowAsync();
            return null;
        }
        var grid = new GridView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = true,
            MaxHeight = 440,
        };
        foreach (var t in targets)
        {
            var (name, count) = PeopleShelf.Caption(t);
            var item = new StackPanel { Width = 92, Spacing = 2, Padding = new Thickness(2, 6, 2, 6), Tag = t };
            item.Children.Add(new PersonAvatar(t.CoverFaceId, t.Kind, avatars, 64) { HorizontalAlignment = HorizontalAlignment.Center });
            item.Children.Add(new TextBlock
            {
                Text = name ?? count,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = (Brush)Application.Current.Resources[name is null ? "AppTextSecondaryBrush" : "AppTextPrimaryBrush"],
            });
            if (t.Hidden)
                item.Children.Add(new TextBlock
                {
                    Text = L("已隐藏"),
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"],
                });
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, name is null ? count : L($"{name}，{count}"));
            grid.Items.Add(item);
        }
        grid.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is FrameworkElement { Tag: PersonSummary p }) { picked = p; dialog.Hide(); }
        };
        dialog.Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = L("点击要合并到的目标。合并后可撤销。"),
                    FontSize = 12,
                    Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"],
                },
                grid,
            },
        };
        await dialog.ShowAsync();
        return picked;
    }
}
