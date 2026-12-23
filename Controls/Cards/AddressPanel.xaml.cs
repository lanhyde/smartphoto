using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Cards;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls.Cards;

/// <summary>
/// 宛名面的右栏（docs/design/card-address.md 第 2 节）：收件人列表（点一个预览他的宛名，勾选的一起打印）、新建 / 编辑 / 删除、
/// CSV 导入导出、寄件人、印不印寄件人、汉数字、字体。地址簿改了马上存（<see cref="AddressBook"/>，LocalState/addresses.json）。
/// 地址是别人的个人信息：出错时日志里只写出了什么错，不写姓名地址（第 8 节）。
/// </summary>
public sealed partial class AddressPanel : UserControl
{
    private static AddressBook? s_book;
    private static Task<PostalCodes?>? s_postal;
    /// <summary>勾选的收件人（这次运行里记着，不存文件）。</summary>
    private static readonly HashSet<string> s_checked = [];
    private static string? s_currentId;

    private bool _syncing;
    private int _busy;

    /// <summary>当前的收件人、选项变了（预览要重画）。</summary>
    public event EventHandler? Changed;
    /// <summary>要提示用户的一句话（编辑器的提示条显示）。</summary>
    public event Action<string>? Message;

    public AddressPanel() => InitializeComponent();

    /// <summary>有对话框开着（编辑器这时不处理快捷键）。</summary>
    public bool IsBusy => _busy > 0;

    public AddressBook? Book => s_book;

    /// <summary>预览里显示谁：列表里选中的；没选中时 null。</summary>
    public AddressEntry? Current => s_currentId is null ? null : s_book?.Find(s_currentId);

    /// <summary>勾选的收件人（按列表的顺序）。</summary>
    public IReadOnlyList<AddressEntry> Checked => s_book?.Recipients.Where(r => s_checked.Contains(r.Id)).ToList() ?? [];

    public AddressDrawOptions Options(bool guides) => new(
        Guides: guides,
        KanjiDigits: s_book?.Data.KanjiDigits ?? true,
        Font: s_book?.Data.Font ?? "Yu Mincho",
        PrintSender: s_book?.Data.PrintSender ?? true);

    public AddressEntry? Sender => s_book?.Data.Sender;

    /// <summary>位置微调存在地址簿里的键（系统打印对话框不告诉应用选了哪台打印机，这台电脑一份）。</summary>
    private const string OffsetKey = "default";

    /// <summary>明信片纸上的位置微调（毫米，右、下为正）。</summary>
    public (double X, double Y) Offset
    {
        get
        {
            var o = s_book?.OffsetFor(OffsetKey);
            return (o?.XMm ?? 0, o?.YMm ?? 0);
        }
    }

    /// <summary>邮编数据（第一次要用时在后台读，约 0.1 秒）；读不出来时 null（地址自己填）。</summary>
    internal static Task<PostalCodes?> PostalAsync() => s_postal ??= Task.Run(() =>
    {
        try { return (PostalCodes?)PostalCodes.LoadFile(Path.Combine(AppContext.BaseDirectory, "Assets", "cards", "postal.bin.gz")); }
        catch (Exception ex) { App.LogCrash("宛名面：邮编数据读不出来", ex); return null; }
    });

    /// <summary>切到宛名面时调用：第一次读地址簿（文件坏了改名留着、提示一句），刷新列表。</summary>
    public void Show()
    {
        EnsureBook(text => Message?.Invoke(text));
        _ = PostalAsync();
        Rebuild();
        SyncOptions();
    }

    // ---------------- 列表 ----------------

    private void Rebuild()
    {
        var book = s_book;
        if (book is null) return;
        _syncing = true;
        try
        {
            s_checked.IntersectWith(book.Recipients.Select(r => r.Id));
            if (s_currentId is not null && book.Find(s_currentId) is null) s_currentId = null;
            var q = SearchBox.Text.Trim();
            List.Items.Clear();
            foreach (var r in book.Recipients)
            {
                if (q.Length > 0 && !Matches(r, q)) continue;
                var item = new ListViewItem { Content = Row(r), Tag = r.Id, IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4, 2, 4, 2) };
                List.Items.Add(item);
                if (r.Id == s_currentId) List.SelectedItem = item;
            }
            int n = book.Recipients.Count;
            RecipientsTitle.Text = n == 0 ? L("收件人") : L($"收件人（{n}）");
            EmptyText.Visibility = n == 0 ? Visibility.Visible : Visibility.Collapsed;
            ExportItem.IsEnabled = n > 0;
            UpdateCheckAll();
            CurrentActions.Visibility = Current is null ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { _syncing = false; }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool Matches(AddressEntry r, string q) =>
        new[] { r.Name.Family + r.Name.Given, r.Name.Family + " " + r.Name.Given, r.Company, r.Department, r.Address1, r.Address2, r.Zip, PostalCodes.Format(r.Zip) }
            .Concat(r.Joint.Select(j => j.Given))
            .Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase));

    private Grid Row(AddressEntry r)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var check = new CheckBox { MinWidth = 0, IsChecked = s_checked.Contains(r.Id), IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
        var id = r.Id;
        check.Click += (_, _) =>
        {
            if (check.IsChecked == true) s_checked.Add(id); else s_checked.Remove(id);
            UpdateCheckAll();
        };
        grid.Children.Add(check);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var names = string.Join(L("・"), new[] { r.DisplayName }.Concat(r.Joint.Select(j => j.Given)).Where(s => s.Length > 0));
        text.Children.Add(new TextBlock { Text = names.Length > 0 ? names : L("（无姓名）"), TextTrimming = TextTrimming.CharacterEllipsis });
        var sub = string.Join(" ", new[] { r.Zip.Length > 0 ? L("〒") + PostalCodes.Format(r.Zip) : "", r.Address1 }.Where(s => s.Length > 0));
        text.Children.Add(new TextBlock { Text = sub.Length > 0 ? sub : L("（无地址）"), FontSize = 12, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private void UpdateCheckAll()
    {
        var visible = List.Items.OfType<ListViewItem>().Select(i => (string)i.Tag).ToList();
        int on = visible.Count(s_checked.Contains);
        CheckAll.IsChecked = visible.Count > 0 && on == visible.Count ? true : on == 0 ? false : null;
        CheckAll.IsEnabled = visible.Count > 0;
    }

    private void CheckAll_Click(object sender, RoutedEventArgs e)
    {
        var visible = List.Items.OfType<ListViewItem>().Select(i => (string)i.Tag).ToList();
        bool all = visible.All(s_checked.Contains);
        foreach (var id in visible) { if (all) s_checked.Remove(id); else s_checked.Add(id); }
        foreach (var item in List.Items.OfType<ListViewItem>())
            if (item.Content is Grid { Children: [CheckBox c, ..] }) c.IsChecked = s_checked.Contains((string)item.Tag);
        UpdateCheckAll();
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => Rebuild();

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        s_currentId = (List.SelectedItem as ListViewItem)?.Tag as string;
        CurrentActions.Visibility = Current is null ? Visibility.Collapsed : Visibility.Visible;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void List_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (Current is not null) _ = EditAsync(Current);
    }

    /// <summary>预览排完版以后：地址、姓名放不下时提示一句（照样能印）。</summary>
    public void ShowFit(AddressFit? fit)
    {
        string? text = fit is null || fit.AllFit ? null
            : !fit.AddressFits ? L("地址过长，缩至最小字号仍无法容纳（仍可打印，超出部分可能印到其他位置）。可将建筑名称移至「地址 2」。")
            : !fit.NameFits ? L("姓名过长或连名过多，缩至最小字号仍无法容纳。")
            : L("寄件人地址过长，缩至最小字号仍无法容纳。");
        FitWarning.Text = text ?? "";
        FitWarning.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------------- 新建 / 编辑 / 删除 ----------------

    private void New_Click(object sender, RoutedEventArgs e) => _ = EditAsync(null);
    private void Edit_Click(object sender, RoutedEventArgs e) { if (Current is not null) _ = EditAsync(Current); }

    private async Task EditAsync(AddressEntry? existing)
    {
        if (s_book is null || IsBusy) return;
        _busy++;
        try
        {
            var result = await AddressDialogs.EditAsync(XamlRoot, existing, sender: false);
            if (result is null) return;
            if (existing is null)
            {
                var added = s_book.Add(result);
                s_currentId = added.Id;
                s_checked.Add(added.Id);
            }
            else s_book.Update(result);
            SaveBook();
            Rebuild();
        }
        finally { _busy--; }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (s_book is null || Current is not { } r || IsBusy) return;
        _busy++;
        try
        {
            if (!await AddressDialogs.ConfirmAsync(XamlRoot, L($"是否删除「{r.DisplayName}」？"), L("将从地址簿中删除此收件人。"), L("删除"))) return;
            s_book.Remove(r.Id);
            s_checked.Remove(r.Id);
            s_currentId = null;
            SaveBook();
            Rebuild();
        }
        finally { _busy--; }
    }

    private async void EditSender_Click(object sender, RoutedEventArgs e)
    {
        if (s_book is null || IsBusy) return;
        _busy++;
        try
        {
            var result = await AddressDialogs.EditAsync(XamlRoot, s_book.Data.Sender, sender: true);
            if (result is null) return;
            s_book.SetSender(result.Name.IsEmpty && result.Address1.Length == 0 && result.Zip.Length == 0 ? null : result);
            SaveBook();
            SyncOptions();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally { _busy--; }
    }

    private void SaveBook()
    {
        try { s_book?.Save(); }
        catch (Exception ex)
        {
            App.LogCrash("宛名面：地址簿存不了", ex);
            Message?.Invoke(L($"无法保存地址簿：{ex.Message}"));
        }
    }

    // ---------------- 选项 ----------------

    private void SyncOptions()
    {
        if (s_book is null) return;
        _syncing = true;
        try
        {
            var d = s_book.Data;
            PrintSenderSwitch.IsOn = d.PrintSender;
            KanjiSwitch.IsOn = d.KanjiDigits;
            FontBox.SelectedItem = FontBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == d.Font) ?? FontBox.Items[0];
            var (ox, oy) = Offset;
            OffsetXBox.Value = ox;
            OffsetYBox.Value = oy;
            var s = d.Sender;
            SenderText.Text = s is null
                ? L("尚未填写。填写一次后，每张贺卡都将使用。")
                : string.Join("\n", new[]
                {
                    string.Join(L("・"), new[] { $"{s.Name.Family} {s.Name.Given}".Trim() }.Concat(s.Joint.Select(j => j.Given)).Where(x => x.Length > 0)),
                    string.Join(" ", new[] { s.Zip.Length > 0 ? L("〒") + PostalCodes.Format(s.Zip) : "", s.Address1, s.Address2 }.Where(x => x.Length > 0)),
                }.Where(x => x.Length > 0));
        }
        finally { _syncing = false; }
    }

    private void Options_Changed(object sender, RoutedEventArgs e) => ApplyOptions();
    private void Options_Changed(object sender, SelectionChangedEventArgs e) => ApplyOptions();

    private void ApplyOptions()
    {
        if (_syncing || s_book is null) return;
        var d = s_book.Data;
        d.PrintSender = PrintSenderSwitch.IsOn;
        d.KanjiDigits = KanjiSwitch.IsOn;
        d.Font = (FontBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Yu Mincho";
        SaveBook();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Offset_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_syncing || s_book is null) return;
        s_book.SetOffset(OffsetKey, OffsetXBox.Value, OffsetYBox.Value);
        // 显示整理过的值（超出 ±5、不是 0.5 的倍数时）
        _syncing = true;
        try
        {
            var (ox, oy) = Offset;
            if (OffsetXBox.Value != ox) OffsetXBox.Value = ox;
            if (OffsetYBox.Value != oy) OffsetYBox.Value = oy;
        }
        finally { _syncing = false; }
        SaveBook();
    }

    /// <summary>设置里「删除地址簿」：删掉 addresses.json（没读过也删），清掉勾选。返回删之前有几个收件人。</summary>
    internal static int DeleteAddressBook()
    {
        var book = EnsureBook(null);
        int n = book.Recipients.Count;
        book.DeleteAll();
        s_checked.Clear();
        s_currentId = null;
        return n;
    }

    /// <summary>地址簿（还没读过就读一次）。</summary>
    internal static AddressBook EnsureBook(Action<string>? message)
    {
        if (s_book is not null) return s_book;
        var book = new AddressBook(Path.Combine(App.GetDataDirectory(), "addresses.json"));
        try
        {
            var broken = book.Load();
            if (broken is not null)
                message?.Invoke(L($"地址簿文件已损坏，已重命名保留（{Path.GetFileName(broken)}），将使用空地址簿。"));
        }
        catch (Exception ex)
        {
            App.LogCrash("宛名面：地址簿读不出来", ex);
            message?.Invoke(L($"无法读取地址簿：{ex.Message}"));
        }
        return s_book = book;
    }

    // ---------------- CSV ----------------

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (s_book is null || IsBusy) return;
        _busy++;
        try
        {
            string? path;
            try
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add(".csv");
                picker.FileTypeFilter.Add(".txt");
                path = (await picker.PickSingleFileAsync())?.Path;
            }
            catch (Exception ex) { Message?.Invoke(L($"无法打开文件选择对话框：{ex.Message}")); return; }
            if (string.IsNullOrEmpty(path)) return;
            CsvTable table;
            try
            {
                var bytes = await File.ReadAllBytesAsync(path);
                table = AddressCsv.Read(bytes);
            }
            catch (Exception ex)
            {
                App.LogCrash("宛名面：CSV 读不出来", ex);
                Message?.Invoke(L($"无法读取此文件：{ex.Message}"));
                return;
            }
            if (table.Headers.Count == 0 || table.Rows.Count == 0) { Message?.Invoke(L("此文件中没有地址（第一行须为列名）。")); return; }
            var map = await AddressDialogs.MapCsvAsync(XamlRoot, table, Path.GetFileName(path));
            if (map is null) return;
            var result = AddressCsv.Import(table, map);
            var added = s_book.AddRange(result.Entries);
            foreach (var a in added) s_checked.Add(a.Id);
            if (added.Count > 0) s_currentId = added[0].Id;
            SaveBook();
            Rebuild();
            Message?.Invoke(result.Skipped > 0
                ? L($"已导入 {added.Count} 个收件人，跳过 {result.Skipped} 行（无姓名）。")
                : L($"已导入 {added.Count} 个收件人。"));
        }
        finally { _busy--; }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (s_book is null || s_book.Recipients.Count == 0 || IsBusy) return;
        _busy++;
        try
        {
            string? path;
            try
            {
                var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
                {
                    SuggestedFileName = L($"地址簿 {DateTime.Today:yyyy-MM-dd}"),
                    DefaultFileExtension = ".csv",
                    SuggestedFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                };
                picker.FileTypeChoices.Add(L("CSV（可用 Excel 打开）"), new List<string> { ".csv" });
                path = (await picker.PickSaveFileAsync())?.Path;
            }
            catch (Exception ex) { Message?.Invoke(L($"无法打开保存对话框：{ex.Message}")); return; }
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                var tmp = path + ".partial";
                await File.WriteAllBytesAsync(tmp, AddressCsv.Export(s_book.Recipients));
                File.Move(tmp, path, overwrite: true);
                Message?.Invoke(L($"已将 {s_book.Recipients.Count} 个收件人导出至「{Path.GetFileName(path)}」。"));
            }
            catch (Exception ex)
            {
                App.LogCrash("宛名面：CSV 存不了", ex);
                Message?.Invoke(L($"无法保存：{ex.Message}"));
            }
        }
        finally { _busy--; }
    }
}
