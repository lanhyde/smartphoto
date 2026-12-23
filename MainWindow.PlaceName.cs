using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SmartPhoto.Core.Geo;

namespace SmartPhoto;

/// <summary>
/// 手动改地名（docs/design/place-override.md）：大图里点地名 › 改地名…，或者多选后「调整 ▾ › 改地名…」。
/// 只改地名，坐标不动；从附近的地名 / 用过的名字里挑，或者自己写。改完提示带「撤销」。
/// 面板没有地图，用对话框（和调整日期一样），不用 <see cref="Controls.LocationPicker"/> 那样的覆盖层。
/// </summary>
public sealed partial class MainWindow
{
    private async Task RenamePlaceAsync(IReadOnlyList<long> ids, bool fromViewer)
    {
        if (ids.Count == 0) return;
        try
        {
            var ctx = await Vm.GetPlaceNameContextAsync(ids.ToList());
            if (ctx.Located == 0)
            {
                var msg = ctx.Total > 1 ? L("所选项目均无位置信息，请先「调整位置」，再修改地名") : L("此照片无位置信息，请先「调整位置」，再修改地名");
                if (fromViewer && Viewer.IsOpen) Viewer.ShowMessage(msg); else ShowResult(msg);
                return;
            }
            bool many = ctx.Total > 1;

            var box = new TextBox
            {
                Text = ctx.Current ?? "",
                MaxLength = PlaceNameTable.MaxLength,
                PlaceholderText = L("地名，例如：上野、外婆家"),
                MinWidth = 380,
            };
            box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };

            var panel = new StackPanel { Spacing = 12, MinWidth = 420 };
            panel.Children.Add(box);

            var lists = new Grid { ColumnSpacing = 24 };
            lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (ctx.Nearby.Count > 0)
                lists.Children.Add(PickList(L("附近的地名"),
                    ctx.Nearby.Select(n => (n.Name, n.Name == ctx.Auto ? L("当前") : n.Km < 0.5 ? "" : $"{n.Km:0.#} km")), box, 0));
            if (ctx.Recent.Count > 0)
                lists.Children.Add(PickList(L("最近使用"), ctx.Recent.Select(r => (r, "")), box, ctx.Nearby.Count > 0 ? 1 : 0));
            if (lists.Children.Count > 0) panel.Children.Add(lists);

            var notes = new List<string>();
            if (ctx.Auto is not null) notes.Add(L($"自动地名：{ctx.Auto}") + (many ? L("（第一张）") : ""));
            if (ctx.Located < ctx.Total) notes.Add(L($"其中 {ctx.Total - ctx.Located:N0} 项无位置信息，将不作修改"));
            notes.Add(L("仅修改地名，照片的位置不变；搜索原地名仍可找到。"));
            panel.Children.Add(new TextBlock
            {
                Text = string.Join("\n", notes),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = SecondaryBrush,
            });

            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                RequestedTheme = CurrentTheme(Content.XamlRoot),
                Title = many ? L($"修改 {ctx.Located:N0} 项的地名") : L("修改地名"),
                Content = panel,
                PrimaryButtonText = L("确定"),
                SecondaryButtonText = ctx.AnyCustom ? L("恢复为自动地名") : "",
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            box.KeyDown += (_, e) =>
            {
                if (e.Key != Windows.System.VirtualKey.Enter) return;
                e.Handled = true;
                dialog.Hide();
                _placeNameEnter = true;
            };
            _placeNameEnter = false;
            var result = await dialog.ShowAsync();
            if (_placeNameEnter) result = ContentDialogResult.Primary;
            if (fromViewer && Viewer.IsOpen) Viewer.Focus(FocusState.Programmatic);

            string? name;
            if (result == ContentDialogResult.Secondary) name = null;
            else if (result == ContentDialogResult.Primary)
            {
                name = PlaceNameTable.Normalize(box.Text);   // 空的、或者和自动地名一样：就是复原（Vm 按每张自己的自动地名判断）
            }
            else return;

            var (before, changed) = await Vm.SetPlaceNameAsync(ids.ToList(), name);
            if (changed == 0) return;
            var skipped = ctx.Total - ctx.Located;
            if (name == ctx.Auto && !many) name = null;   // 提示里说「复原」
            string message = name is null
                ? many ? L($"已将 {changed:N0} 项恢复为自动地名") : L("已恢复为自动地名")
                : many ? L($"已将 {changed:N0} 项的地名改为{name}") : L($"已修改地名：{name}");
            if (skipped > 0) message += L($"（{skipped:N0} 项无位置信息，未修改）");
            if (many && changed < ctx.Located) message += L($"（{ctx.Located - changed:N0} 项无需更改）");
            AfterDateLocationChange(message, before, fromViewer);
        }
        catch (Exception ex)
        {
            App.LogCrash("改地名", ex);
        }
    }

    private bool _placeNameEnter;

    /// <summary>一列可以点的名字：点了填进输入框。</summary>
    private static StackPanel PickList(string header, IEnumerable<(string Name, string Note)> items, TextBox box, int column)
    {
        var list = new StackPanel { Spacing = 0 };
        Grid.SetColumn(list, column);
        list.Children.Add(new TextBlock { Text = header, FontSize = 12, Foreground = SecondaryBrush, Margin = new Thickness(0, 0, 0, 4) });
        foreach (var (name, note) in items)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
            var noteText = new TextBlock { Text = note, FontSize = 12, Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(noteText, 1);
            row.Children.Add(noteText);
            var button = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 4, 8, 4),
            };
            button.Click += (_, _) =>
            {
                box.Text = name;
                box.Focus(FocusState.Programmatic);
                box.SelectionStart = name.Length;
            };
            list.Children.Add(button);
        }
        return list;
    }
}
