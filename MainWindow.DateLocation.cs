using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core;
using SmartPhoto.Core.Editing;

namespace SmartPhoto;

/// <summary>
/// 修改拍摄日期和位置（式样书 docs/design/date-location.md）：
///   · 大图里点日期、或者多选后「调整 ▾ › 调整日期和时间…」弹对话框；
///   · 一张：直接设日期和时间；多张：整体平移（默认）或全部设成同一天；
///   · 大图里点地名旁的铅笔 / 「添加位置」、或者多选后「调整 ▾ › 调整位置…」打开调整位置面板（<see cref="Controls.LocationPicker"/>）；
///   · 改完提示「已调整 N 项的日期 · 撤销」，10 秒内可以撤销。
/// </summary>
public sealed partial class MainWindow
{

    private void InitializeDateLocation()
    {
        Viewer.AdjustDateRequested += async (_, id) => await AdjustDateAsync([id], fromViewer: true);
        Viewer.AdjustLocationRequested += async (_, id) => await AdjustLocationAsync([id], fromViewer: true);
        Viewer.RenamePlaceRequested += async (_, id) => await RenamePlaceAsync([id], fromViewer: true);
        LocationPanel.Initialize(Vm.SearchPlaces, Vm.PlaceNameAt);
        // 导出时写进改过的拍摄时间和位置（3.6）
        Viewer.ExportOverrides = id => Vm.GetDateLocation([id]) is [var state] ? Core.Metadata.ExifOverrides.From(state) : null;
        // 视频存帧、导出剪辑过的视频：用最终的拍摄时间和位置（用户改过的优先）
        Viewer.TakenInfo = id => Vm.GetDateLocation([id]) is [var s] ? s.Effective() : (null, null);
        Viewer.TextLength = Vm.OcrTextLength;
        Viewer.FaceBoxes = Vm.GetPersonFaceBoxes;
    }

    // ---------------- 多选栏的「调整」菜单 ----------------

    private void SelAdjustMenu_Opening(object? sender, object e)
    {
        var ids = TimelineView.SelectedIds;
        SelAdjustMenu.Items.Clear();
        var date = new MenuFlyoutItem { Text = L("调整日期和时间…"), Icon = new FontIcon { Glyph = "\uE787" } };
        date.Click += async (_, _) => await AdjustDateAsync(ids.ToList(), fromViewer: false);
        SelAdjustMenu.Items.Add(date);
        var location = new MenuFlyoutItem { Text = L("调整位置…"), Icon = new FontIcon { Glyph = "\uE707" } };
        location.Click += async (_, _) => await AdjustLocationAsync(ids.ToList(), fromViewer: false);
        SelAdjustMenu.Items.Add(location);
        var rename = new MenuFlyoutItem { Text = L("修改地名…"), Icon = new FontIcon { Glyph = "" } };
        rename.Click += async (_, _) => await RenamePlaceAsync(ids.ToList(), fromViewer: false);
        SelAdjustMenu.Items.Add(rename);
        SelAdjustMenu.Items.Add(new MenuFlyoutSeparator());
        var revert = new MenuFlyoutItem { Text = L("复原为文件中的日期和位置"), Icon = new FontIcon { Glyph = "\uE7A7" } };
        revert.Click += async (_, _) => await RevertAsync(ids.ToList(), date: true, location: true, fromViewer: false);
        SelAdjustMenu.Items.Add(revert);
        AddCopyPasteItems(SelAdjustMenu, ids.ToList());
    }

    // ---------------- 调整日期和时间 ----------------

    private async Task AdjustDateAsync(IReadOnlyList<long> ids, bool fromViewer)
    {
        if (ids.Count == 0) return;
        try
        {
            var states = await Task.Run(() => Vm.GetDateLocation(ids));
            if (states.Count == 0) return;
            var photos = states.Select(s => (s.Id, new DateTime(s.TakenAtTicks, DateTimeKind.Unspecified))).ToList();
            var earliest = photos.Min(p => p.Item2);
            bool many = photos.Count > 1;
            bool anyUser = states.Any(s => s.UserTakenAtTicks is not null);

            var datePicker = new CalendarDatePicker
            {
                // 日历控件按本地时区显示：都用本地时间的午夜，避免负时区差一天
                Date = LocalMidnight(earliest),
                DateFormat = L("{year.full}年{month.integer}月{day.integer}日"),
                // 应用里的字都是中文：日历的月份、星期也用中文（不设的话跟 Windows 显示语言走，英文系统上是「December」「Su Mo」）。
                // 弹出来的日历是另一个 CalendarView，选择器自己的 Language 传不过去，要用 CalendarViewStyle 设
                Language = "zh-CN",
                CalendarViewStyle = ChineseCalendarStyle(),
                MinDate = LocalMidnight(new DateTime(1800, 1, 1)),
                MaxDate = LocalMidnight(DateTime.Today.AddYears(1)),
                IsTodayHighlighted = false,
            };
            var timePicker = new TimePicker { ClockIdentifier = "24HourClock", MinuteIncrement = 1, Time = earliest.TimeOfDay };
            var shiftOption = new RadioButton { Content = L("整体平移：将最早的一张设为下方时间，其余保持原有间隔"), IsChecked = true, GroupName = "AdjustMode" };
            var sameDayOption = new RadioButton { Content = L("全部设为同一天（保持原有先后顺序）"), GroupName = "AdjustMode" };
            var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = SecondaryBrush };

            var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
            panel.Children.Add(new TextBlock
            {
                Text = many
                    ? L($"最早：{Describe(earliest)}　最晚：{Describe(photos.Max(p => p.Item2))}")
                    : L($"当前：{Describe(earliest)} · {SourceName(states[0].TakenAtSource)}"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = SecondaryBrush,
            });
            if (many)
            {
                panel.Children.Add(shiftOption);
                panel.Children.Add(sameDayOption);
            }
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            row.Children.Add(datePicker);
            row.Children.Add(timePicker);
            panel.Children.Add(row);
            if (many) panel.Children.Add(preview);

            // 选的时间：日期 + 时分，秒保留最早那张原来的（全部设成同一天时从 0 秒开始）
            DateTime Chosen(bool keepSeconds) =>
                (datePicker.Date?.ToLocalTime().Date ?? earliest.Date) + timePicker.Time + (keepSeconds ? TimeSpan.FromSeconds(earliest.Second) : TimeSpan.Zero);

            void UpdatePreview()
            {
                if (sameDayOption.IsChecked == true)
                    preview.Text = L($"{photos.Count:N0} 项将从 {Chosen(false):HH:mm} 起按原有顺序排列，每张间隔 1 秒。");
                else
                    preview.Text = L($"{photos.Count:N0} 项均 {DateAdjust.DescribeDelta(DateAdjust.ShiftDelta(photos, Chosen(true)))}。");
            }
            datePicker.DateChanged += (_, _) => UpdatePreview();
            timePicker.TimeChanged += (_, _) => UpdatePreview();
            shiftOption.Checked += (_, _) => UpdatePreview();
            sameDayOption.Checked += (_, _) => UpdatePreview();
            UpdatePreview();

            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                RequestedTheme = CurrentTheme(Content.XamlRoot),
                Title = many ? L($"调整 {photos.Count:N0} 项的日期和时间") : L("调整日期和时间"),
                Content = panel,
                PrimaryButtonText = L("调整"),
                SecondaryButtonText = anyUser ? L("复原为文件中的日期") : "",
                CloseButtonText = L("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Secondary)
            {
                await RevertAsync(ids, date: true, location: false, fromViewer);
                return;
            }
            if (result != ContentDialogResult.Primary) return;

            IReadOnlyList<(long, DateTime)> values = !many
                ? [(photos[0].Id, Chosen(true))]
                : sameDayOption.IsChecked == true
                    ? DateAdjust.SameDay(photos, Chosen(false))
                    : DateAdjust.Shift(photos, Chosen(true));
            if (values.All(v => photos.Any(p => p.Id == v.Item1 && p.Item2 == v.Item2))) return;   // 什么都没变

            var before = await Vm.SetTakenAtAsync(values);
            AfterDateLocationChange(many ? L($"已调整 {values.Count:N0} 项的日期") : L("已调整日期"), before, fromViewer);
        }
        catch (Exception ex)
        {
            App.LogCrash("调整日期", ex);
        }
    }

    // ---------------- 调整位置 ----------------

    private async Task AdjustLocationAsync(IReadOnlyList<long> ids, bool fromViewer)
    {
        if (ids.Count == 0 || LocationPanel.IsOpen) return;
        try
        {
            var states = await Task.Run(() => Vm.GetDateLocation(ids));
            if (states.Count == 0) return;
            bool many = states.Count > 1;
            // 一张、或者几张都在同一处时，面板先显示现在的位置
            var located = states.Where(s => s.Latitude is not null && s.Longitude is not null).ToList();
            (double, double)? current = located.Count == states.Count
                                        && located.All(s => s.Latitude == located[0].Latitude && s.Longitude == located[0].Longitude)
                ? (located[0].Latitude!.Value, located[0].Longitude!.Value) : null;

            var r = await LocationPanel.PickAsync(
                many ? L($"调整 {states.Count:N0} 项的位置") : located.Count > 0 ? L("调整位置") : L("添加位置"),
                current, canRemove: located.Count > 0, canRevert: states.Any(s => s.UserLocation != UserLocationState.None));
            if (fromViewer && Viewer.IsOpen) Viewer.Focus(FocusState.Programmatic);
            if (r is not { } pick) return;

            switch (pick.Kind)
            {
                case Controls.LocationPickKind.Set:
                    Controls.LocationPicker.Remember(pick.Latitude, pick.Longitude, pick.Label ?? "");
                    if (current is { } c && c.Item1 == pick.Latitude && c.Item2 == pick.Longitude) return;   // 没动
                    var before = await Vm.SetLocationAsync(ids.ToList(), (pick.Latitude, pick.Longitude));
                    var where = string.IsNullOrEmpty(pick.Label) ? "" : L($"：{pick.Label}");
                    AfterDateLocationChange(many ? L($"已将 {ids.Count:N0} 项的位置设为{pick.Label}") : L($"已调整位置{where}"), before, fromViewer);
                    break;
                case Controls.LocationPickKind.Remove:
                    var removed = await Vm.SetLocationAsync(ids.ToList(), null);
                    AfterDateLocationChange(many ? L($"已删除 {ids.Count:N0} 项的位置") : L("已删除位置"), removed, fromViewer);
                    break;
                case Controls.LocationPickKind.Revert:
                    await RevertAsync(ids, date: false, location: true, fromViewer);
                    break;
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("调整位置", ex);
        }
    }

    // ---------------- 复原 ----------------

    private async Task RevertAsync(IReadOnlyList<long> ids, bool date, bool location, bool fromViewer)
    {
        if (ids.Count == 0) return;
        try
        {
            var before = await Vm.RevertDateLocationAsync(ids.ToList(), date, location);
            var what = (date, location) switch { (true, true) => L("日期和位置"), (true, false) => L("日期"), _ => L("位置") };
            AfterDateLocationChange(ids.Count > 1 ? L($"已将 {ids.Count:N0} 项复原为文件中的{what}") : L($"已复原为文件中的{what}"), before, fromViewer);
        }
        catch (Exception ex)
        {
            App.LogCrash("复原日期和位置", ex);
        }
    }

    /// <summary>改完：退出多选、提示，带「撤销」（大图里用大图自己的提示条）。</summary>
    private void AfterDateLocationChange(string message, IReadOnlyList<DateLocationState> before, bool fromViewer)
    {
        Func<Task> undo = async () =>
        {
            await Vm.UndoDateLocationAsync(before);
            if (Viewer.IsOpen) Viewer.ShowMessage(L("已撤销"));
            else ShowResult(L("已撤销"));
        };
        if (fromViewer && Viewer.IsOpen)
        {
            Viewer.ShowActionToast(message, L("撤销"), undo);
            return;
        }
        EndSelection();
        ShowResult(message, L("撤销"), undo);
    }

    private static DateTimeOffset LocalMidnight(DateTime d) => new(DateTime.SpecifyKind(d.Date, DateTimeKind.Local));

    /// <summary>日历弹出层用中文的月份、星期。</summary>
    private static Style ChineseCalendarStyle()
    {
        var style = new Style(typeof(CalendarView));
        style.Setters.Add(new Setter(FrameworkElement.LanguageProperty, "zh-CN"));
        return style;
    }

    private static string Describe(DateTime d) => LocDate.Format(d, DateStyle.DateTimeWeekday);

    private static string SourceName(TakenAtSource source) => source switch
    {
        TakenAtSource.ExifOriginal => L("EXIF 拍摄时间"),
        TakenAtSource.ExifDigitized => L("EXIF 数字化时间"),
        TakenAtSource.ExifModified => L("EXIF 修改时间"),
        TakenAtSource.VideoCreationDate => L("视频拍摄时间"),
        TakenAtSource.VideoMovieHeader => L("视频创建时间"),
        TakenAtSource.FileName => L("文件名中的日期"),
        TakenAtSource.UserSet => L("已手动调整"),
        _ => L("文件中无拍摄时间，已使用文件修改时间"),
    };

    private static Microsoft.UI.Xaml.Media.Brush SecondaryBrush =>
        (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppTextSecondaryBrush"];
}
