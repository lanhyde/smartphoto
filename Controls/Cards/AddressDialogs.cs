using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Cards;

namespace SmartPhoto.Controls.Cards;

/// <summary>宛名面的对话框：编辑收件人 / 寄件人（填邮编自动带出地址）、CSV 导入时每列对应什么、确认。</summary>
internal static class AddressDialogs
{
    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string content, string primary)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root, RequestedTheme = ElementTheme.Dark, Title = title, Content = content,
            PrimaryButtonText = primary, CloseButtonText = L("取消"), DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // ---------------- 编辑收件人 / 寄件人 ----------------

    /// <summary>
    /// 编辑一条（<paramref name="existing"/> 为 null 时新建）。<paramref name="sender"/>：寄件人（没有敬称、公司）。
    /// 返回改好的一份（还没整理，交给 <see cref="AddressBook"/>）；取消返回 null。
    /// </summary>
    public static async Task<AddressEntry?> EditAsync(XamlRoot root, AddressEntry? existing, bool sender)
    {
        var e = existing?.Clone() ?? new AddressEntry();
        var panel = new StackPanel { Spacing = 10, Width = 460 };

        // 邮编 → 地址
        var zip = new TextBox { Header = L("邮政编码"), PlaceholderText = "123-4567", Text = e.Zip.Length > 0 ? PostalCodes.Format(e.Zip) : "", Width = 160, HorizontalAlignment = HorizontalAlignment.Left, MaxLength = 10 };
        var zipStatus = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 6) };
        var fillLink = new HyperlinkButton { Visibility = Visibility.Collapsed, Padding = new Thickness(4, 0, 4, 0), FontSize = 12, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 4) };
        var towns = new ComboBox { PlaceholderText = L("该邮政编码对应多个町域，请选择一个"), Visibility = Visibility.Collapsed, MinWidth = 280 };
        var zipRow = new Grid { ColumnSpacing = 12 };
        zipRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        zipRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        zipRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        zipRow.Children.Add(zip);
        Grid.SetColumn(zipStatus, 1); zipRow.Children.Add(zipStatus);
        Grid.SetColumn(fillLink, 2); zipRow.Children.Add(fillLink);
        panel.Children.Add(zipRow);
        panel.Children.Add(towns);

        var address1 = new TextBox { Header = L("地址 1（写至番地）"), Text = e.Address1 };
        var address2 = new TextBox { Header = L("地址 2（建筑名称/房间号）"), Text = e.Address2 };
        panel.Children.Add(address1);
        panel.Children.Add(address2);

        TextBox? company = null, department = null;
        if (!sender)
        {
            company = new TextBox { Header = L("公司名（可留空）"), Text = e.Company };
            department = new TextBox { Header = L("部门名称（可留空）"), Text = e.Department };
            var org = TwoColumns(company, department);
            panel.Children.Add(org);
        }

        var family = new TextBox { Header = L("姓"), Text = e.Name.Family };
        var given = new TextBox { Header = L("名"), Text = e.Name.Given };
        ComboBox? honorific = sender ? null : Honorific(e.Name.Honorific);
        panel.Children.Add(NameRow(family, given, honorific));

        panel.Children.Add(new TextBlock { Text = sender ? L("连名（与家人联名寄出时填写；同姓者姓氏留空）") : L("连名（最多 3 人；同姓者姓氏留空）"), FontSize = 12, Opacity = 0.75, Margin = new Thickness(0, 6, 0, 0) });
        var joints = new List<(TextBox Family, TextBox Given, ComboBox? Hon)>();
        for (int i = 0; i < AddressBook.MaxJoint; i++)
        {
            var j = i < e.Joint.Count ? e.Joint[i] : new AddressName();
            var jf = new TextBox { PlaceholderText = L("姓（同姓者留空）"), Text = j.Family };
            var jg = new TextBox { PlaceholderText = L("名"), Text = j.Given };
            var jh = sender ? null : Honorific(j.Honorific);
            panel.Children.Add(NameRow(jf, jg, jh));
            joints.Add((jf, jg, jh));
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ElementTheme.Dark,
            Title = sender ? L("寄件人") : existing is null ? L("新建收件人") : L("编辑收件人"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 16, 0) },
            PrimaryButtonText = L("保存"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
        };

        void Validate()
        {
            // 收件人要有名字或公司名；寄件人可以都空着（= 清掉寄件人）
            dialog.IsPrimaryButtonEnabled = sender
                || family.Text.Trim().Length > 0 || given.Text.Trim().Length > 0 || (company?.Text.Trim().Length ?? 0) > 0;
        }
        family.TextChanged += (_, _) => Validate();
        given.TextChanged += (_, _) => Validate();
        if (company is not null) company.TextChanged += (_, _) => Validate();
        Validate();

        // 邮编填满 7 位：查出地址。住所 1 空着（或者还是上次自动填的）就直接填，不然给个「填进去」
        string? lastAuto = null;
        int lookup = 0;
        async void LookUp()
        {
            int mine = ++lookup;
            towns.Visibility = Visibility.Collapsed;
            fillLink.Visibility = Visibility.Collapsed;
            var norm = PostalCodes.Normalize(zip.Text);
            if (norm is null)
            {
                zipStatus.Text = zip.Text.Trim().Length == 0 ? "" : L("7 位数字");
                return;
            }
            var postal = await AddressPanel.PostalAsync();
            if (mine != lookup) return;
            var found = postal?.Find(norm) ?? [];
            if (found.Count == 0)
            {
                zipStatus.Text = postal is null ? L("无法读取邮政编码数据，请手动填写地址") : L("未找到该邮政编码，请手动填写地址");
                return;
            }
            if (found.Count == 1)
            {
                Offer(found[0].Joined);
                return;
            }
            zipStatus.Text = L($"共 {found.Count} 个町域");
            towns.Items.Clear();
            foreach (var a in found) towns.Items.Add(new ComboBoxItem { Content = a.Town.Length > 0 ? a.Joined : a.Joined + L("（町域不定）"), Tag = a.Joined });
            towns.Visibility = Visibility.Visible;
            // 已经填的地址和其中一个对得上：不用再选
            var match = found.FirstOrDefault(a => a.Town.Length > 0 && address1.Text.StartsWith(a.Joined, StringComparison.Ordinal));
            if (match is not null) towns.SelectedItem = towns.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == match.Joined);
        }
        void Offer(string joined)
        {
            var current = address1.Text.Trim();
            if (current.Length == 0 || current == lastAuto)
            {
                address1.Text = joined;
                lastAuto = joined;
                zipStatus.Text = L("已填入地址 1，请继续填写番地");
                address1.Focus(FocusState.Programmatic);
                address1.SelectionStart = address1.Text.Length;
            }
            else if (current.StartsWith(joined, StringComparison.Ordinal))
                zipStatus.Text = "✓ " + joined;
            else
            {
                zipStatus.Text = "";
                fillLink.Content = L($"→ {joined}（填入）");
                fillLink.Tag = joined;
                fillLink.Visibility = Visibility.Visible;
            }
        }
        towns.SelectionChanged += (_, _) =>
        {
            if (towns.SelectedItem is ComboBoxItem { Tag: string joined } && !address1.Text.StartsWith(joined, StringComparison.Ordinal)) Offer(joined);
        };
        fillLink.Click += (_, _) =>
        {
            if (fillLink.Tag is not string joined) return;
            address1.Text = joined;
            lastAuto = joined;
            fillLink.Visibility = Visibility.Collapsed;
            zipStatus.Text = L("已填入地址 1，请继续填写番地");
            address1.Focus(FocusState.Programmatic);
            address1.SelectionStart = address1.Text.Length;
        };
        zip.TextChanged += (_, _) => LookUp();
        if (zip.Text.Length > 0) LookUp();

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        e.Zip = zip.Text;
        e.Address1 = address1.Text;
        e.Address2 = address2.Text;
        e.Company = company?.Text ?? "";
        e.Department = department?.Text ?? "";
        e.Name = new AddressName { Family = family.Text, Given = given.Text, Honorific = HonorificOf(honorific) };
        e.Joint = joints.Select(j => new AddressName { Family = j.Family.Text, Given = j.Given.Text, Honorific = HonorificOf(j.Hon) }).ToList();
        return e;
    }

    private static ComboBox Honorific(string value)
    {
        var box = new ComboBox { IsEditable = true, Width = 96, VerticalAlignment = VerticalAlignment.Bottom };
        foreach (var h in AddressBook.Honorifics) box.Items.Add(h);
        box.Text = string.IsNullOrWhiteSpace(value) ? AddressBook.DefaultHonorific : value;
        if (box.Items.Contains(box.Text)) box.SelectedItem = box.Text;
        return box;
    }

    private static string HonorificOf(ComboBox? box) =>
        box is null ? AddressBook.DefaultHonorific : (box.Text?.Trim() is { Length: > 0 } t ? t : box.SelectedItem as string ?? AddressBook.DefaultHonorific);

    private static Grid NameRow(TextBox family, TextBox given, ComboBox? honorific)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(family);
        Grid.SetColumn(given, 1);
        g.Children.Add(given);
        if (honorific is not null)
        {
            Grid.SetColumn(honorific, 2);
            g.Children.Add(honorific);
        }
        return g;
    }

    private static Grid TwoColumns(FrameworkElement a, FrameworkElement b)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(a);
        Grid.SetColumn(b, 1);
        g.Children.Add(b);
        return g;
    }

    // ---------------- CSV 每列对应什么 ----------------

    private static readonly (AddressField Field, string Label)[] FieldLabels =
    [
        (AddressField.Ignore, L("（不导入）")),
        (AddressField.Family, L("姓")),
        (AddressField.Given, L("名")),
        (AddressField.FullName, L("姓名（同一列，以空格分隔）")),
        (AddressField.Honorific, L("敬称")),
        (AddressField.Zip, L("邮政编码")),
        (AddressField.Prefecture, L("都道府县")),
        (AddressField.City, L("市区町村")),
        (AddressField.Address1, L("地址 1")),
        (AddressField.Address2, L("地址 2（建筑名称）")),
        (AddressField.Company, L("公司名")),
        (AddressField.Department, L("部门名称")),
        (AddressField.Joint1, L("连名 1")),
        (AddressField.Joint1Honorific, L("连名 1 的敬称")),
        (AddressField.Joint2, L("连名 2")),
        (AddressField.Joint2Honorific, L("连名 2 的敬称")),
        (AddressField.Joint3, L("连名 3")),
        (AddressField.Joint3Honorific, L("连名 3 的敬称")),
    ];

    /// <summary>导入 CSV 前：每列对应什么（先按列名猜好），下面给第一行的值看。取消返回 null。</summary>
    public static async Task<AddressField[]?> MapCsvAsync(XamlRoot root, CsvTable table, string fileName)
    {
        var map = AddressCsv.GuessMapping(table.Headers);
        var panel = new StackPanel { Spacing = 8, Width = 480 };
        panel.Children.Add(new TextBlock
        {
            Text = L($"「{fileName}」：{table.Rows.Count} 行（{table.EncodingName}）。已根据列名自动匹配各列，如有错误请修改；设为「不导入」的列将被忽略。"),
            TextWrapping = TextWrapping.Wrap, FontSize = 13,
        });
        var warning = new TextBlock { Text = L("至少需要包含姓、名、姓名或公司名其中一列。"), FontSize = 12, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 153, 153)) };
        var boxes = new List<ComboBox>();
        for (int i = 0; i < table.Headers.Count; i++)
        {
            int col = i;
            var sample = table.Rows.Select(r => r[col].Trim()).FirstOrDefault(v => v.Length > 0) ?? "";
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock { Text = table.Headers[i].Length > 0 ? table.Headers[i] : L($"（第 {i + 1} 列）"), TextTrimming = TextTrimming.CharacterEllipsis });
            label.Children.Add(new TextBlock { Text = sample.Length > 0 ? L("例：") + sample.Replace("\r", " ").Replace("\n", " ") : L("（空）"), FontSize = 12, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
            g.Children.Add(label);
            var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var (_, text) in FieldLabels) box.Items.Add(text);
            box.SelectedIndex = Array.FindIndex(FieldLabels, f => f.Field == map[i]);
            Grid.SetColumn(box, 1);
            g.Children.Add(box);
            panel.Children.Add(g);
            boxes.Add(box);
        }
        panel.Children.Add(warning);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ElementTheme.Dark,
            Title = L("从 CSV 导入"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 16, 0) },
            PrimaryButtonText = L($"导入 {table.Rows.Count} 行"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
        };
        AddressField[] Current() => boxes.Select(b => FieldLabels[Math.Max(0, b.SelectedIndex)].Field).ToArray();
        void Validate()
        {
            bool ok = AddressCsv.HasName(Current());
            dialog.IsPrimaryButtonEnabled = ok;
            warning.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        }
        foreach (var b in boxes) b.SelectionChanged += (_, _) => Validate();
        Validate();
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? Current() : null;
    }
}
