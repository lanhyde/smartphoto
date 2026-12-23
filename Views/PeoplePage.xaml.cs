using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>
/// 人物页（docs/design/people-pets.md 第 2 节）。人和宠物由后台识别、分组好，这里只排（PeopleShelf）：
/// 人物、宠物两节，藏起来的在最下面。人一般几十个，卡片直接建出来，不用虚拟化的模板。
/// </summary>
public sealed partial class PeoplePage : UserControl
{
    private MainViewModel? _vm;
    private bool _dirty = true;
    private bool _showHidden;
    private int _version;
    private IReadOnlyList<PersonSummary> _all = [];

    public PeoplePage()
    {
        InitializeComponent();
    }

    /// <summary>点头像、右键「看全部照片」。</summary>
    public event EventHandler<PersonSummary>? ShowPersonRequested;

    /// <summary>关着时「到设置里打开」。</summary>
    public event EventHandler? OpenSettingsRequested;

    public void Initialize(MainViewModel vm)
    {
        _vm = vm;
        vm.FaceResultsChanged += (_, _) => Invalidate();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Timeline)) Invalidate();     // 照片删了、移进私密相册
            else if (e.PropertyName == nameof(MainViewModel.FaceStatus) && Visibility == Visibility.Visible) UpdateStatus();
        };
    }

    /// <summary>切到这一页时调。</summary>
    public void OnShown()
    {
        if (_dirty) _ = RebuildAsync();
        else UpdateStatus();
    }

    private void Invalidate()
    {
        _dirty = true;
        if (Visibility == Visibility.Visible) _ = RebuildAsync();
    }

    private async Task RebuildAsync()
    {
        if (_vm is null) return;
        _dirty = false;
        int version = ++_version;
        IReadOnlyList<PersonSummary> all;
        try { all = await _vm.GetPersonsAsync(); }
        catch (Exception ex) { App.LogCrash("人物页", ex); return; }
        if (version != _version) return;
        _all = all;
        double offset = Scroller.VerticalOffset;
        var shelf = PeopleShelf.Arrange(all);
        SectionsHost.Children.Clear();
        HiddenHost.Children.Clear();
        if (shelf.People.Count > 0)
        {
            SectionsHost.Children.Add(Header(L("人物"), top: true));
            SectionsHost.Children.Add(Grid(shelf.People));
        }
        if (shelf.Pets.Count > 0)
        {
            SectionsHost.Children.Add(Header(L("宠物"), top: SectionsHost.Children.Count == 0));
            SectionsHost.Children.Add(Note(L("宠物识别尚处于试验阶段，识别错误时可合并或隐藏。")));
            SectionsHost.Children.Add(Grid(shelf.Pets));
        }
        var hidden = shelf.Hidden;
        HiddenToggle.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HiddenToggle.Content = _showHidden ? L($"收起已隐藏项（{hidden.Count}）") : L($"显示已隐藏项（{hidden.Count}）");
        HiddenHost.Visibility = _showHidden && hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_showHidden && hidden.Count > 0) HiddenHost.Children.Add(Grid(hidden));
        UpdateStatus();
        // 改名字、藏起来以后不跳回最上面
        if (offset > 0)
        {
            Scroller.UpdateLayout();
            Scroller.ChangeView(null, offset, null, disableAnimation: true);
        }
    }

    private int VisibleCount => PeopleShelf.Arrange(_all) is var s ? s.People.Count + s.Pets.Count : 0;

    /// <summary>副标题和空页面：正在识别（带进度）、关着、不可用、找不到人。</summary>
    private void UpdateStatus()
    {
        if (_vm is null) return;
        var privacy = L("SmartPhoto 在本机识别照片中的人物和宠物，数据不会离开此电脑");
        var status = _vm.FaceAnalysis;
        int count = VisibleCount;
        string? progress = status?.Phase switch
        {
            FacePhase.Recognizing when status.Total > 0 => L($"正在查找照片中的人物和宠物（{status.Done:N0} / {status.Total:N0}）"),
            FacePhase.Loading => L("正在查找照片中的人物和宠物…"),
            FacePhase.Grouping => L("正在分组…"),
            FacePhase.Waiting when status.Total > status.Done => L($"将在扫描、缩略图生成等完成后继续（{status.Done:N0} / {status.Total:N0}）"),
            _ => null,
        };
        bool off = status is null || status.Phase is FacePhase.Off or FacePhase.Unavailable;
        SubtitleText.Text = off ? "" : privacy + (count > 0 && progress is not null ? $" · {progress}" : "");
        EmptyPanel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenSettingsButton.Visibility = Visibility.Collapsed;
        if (count > 0) { EmptyRing.IsActive = false; return; }
        bool busy = progress is not null;
        EmptyRing.IsActive = busy;
        EmptyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (status is null || status.Phase == FacePhase.Unavailable)
        {
            EmptyTitle.Text = L("人物识别不可用");
            EmptyDetail.Text = L("无法加载识别模型。其他功能不受影响。");
        }
        else if (status.Phase == FacePhase.Off)
        {
            EmptyTitle.Text = L("人物识别已关闭");
            EmptyDetail.Text = L("开启后，SmartPhoto 将在本机把同一个人、同一只猫狗的照片归为一组。数据不会离开此电脑。");
            OpenSettingsButton.Visibility = Visibility.Visible;
        }
        else if (busy)
        {
            EmptyTitle.Text = L("正在查找照片中的人物和宠物…");
            EmptyDetail.Text = (progress == L("正在查找照片中的人物和宠物…") ? "" : progress + L("。")) + L("首次识别需要一段时间，已找到的结果将先显示。");
        }
        else
        {
            EmptyTitle.Text = L("尚未找到人物");
            EmptyDetail.Text = L($"同一个人至少有 {PeopleShelf.MinPersonPhotos} 张照片、同一只宠物至少有 {PeopleShelf.MinPetPhotos} 张照片时，才会显示在此处。");
        }
    }

    private void HiddenToggle_Click(object sender, RoutedEventArgs e)
    {
        _showHidden = !_showHidden;
        _ = RebuildAsync();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty);

    private static TextBlock Header(string text, bool top) => new()
    {
        Text = text,
        FontSize = 20,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, top ? 16 : 28, 0, 4),
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppTextPrimaryBrush"],
    };

    private static TextBlock Note(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Margin = new Thickness(0, -2, 0, 4),
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppTextSecondaryBrush"],
    };

    private ItemsRepeater Grid(IReadOnlyList<PersonSummary> persons) => new()
    {
        Layout = new UniformGridLayout
        {
            MinItemWidth = PersonCard.AvatarSize + 28,
            MinItemHeight = PersonCard.AvatarSize + 56,
            MinColumnSpacing = 8,
            MinRowSpacing = 8,
        },
        ItemsSource = persons.Select(Card).ToList(),
    };

    private PersonCard Card(PersonSummary p)
    {
        var card = new PersonCard(p, _vm!.FaceAvatars);
        card.Invoked += (_, _) => ShowPersonRequested?.Invoke(this, p);
        var menu = new MenuFlyout();
        menu.Items.Add(Item(p.Name is null ? L("命名…") : L("重命名…"), "", () => _ = RenameAsync(p)));
        menu.Items.Add(Item(L("合并到…"), "", () => _ = MergeAsync(p)));
        menu.Items.Add(p.Hidden
            ? Item(L("显示"), "", () => _ = SetHiddenAsync(p, false))
            : Item(L("隐藏"), "", () => _ = SetHiddenAsync(p, true)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(L("查看全部照片"), "", () => ShowPersonRequested?.Invoke(this, p)));
        card.ContextFlyout = menu;
        return card;
    }

    private static MenuFlyoutItem Item(string text, string glyph, Action click)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => click();
        return item;
    }

    private async Task RenameAsync(PersonSummary p)
    {
        try { Show(await PeopleDialogs.RenameAsync(XamlRoot, _vm!, p)); }
        catch (Exception ex) { App.LogCrash("人物：起名字", ex); }
    }

    private async Task MergeAsync(PersonSummary p)
    {
        try { Show(await PeopleDialogs.MergeAsync(XamlRoot, _vm!, p)); }
        catch (Exception ex) { App.LogCrash("人物：合并", ex); }
    }

    private async Task SetHiddenAsync(PersonSummary p, bool hidden)
    {
        try
        {
            await _vm!.SetPersonHiddenAsync(p.Id, hidden);
            var who = PeopleShelf.DisplayName(p);
            ShowResult(hidden ? L($"已隐藏{who}（可在页面底部「显示已隐藏项」中找到）") : L($"已重新显示{who}"),
                L("撤销"), () => _vm.SetPersonHiddenAsync(p.Id, !hidden));
        }
        catch (Exception ex) { App.LogCrash("人物：藏起来", ex); }
    }

    private void Show(PeopleDialogs.Outcome? outcome)
    {
        if (outcome is null) return;
        if (outcome.Merge is { } undo)
            ShowResult(outcome.Message, L("撤销"), async () =>
            {
                if (!await _vm!.UndoMergeAsync(undo)) ShowResult(L("无法撤销：合并后已有更改"));
            });
        else ShowResult(outcome.Message);
    }

    /// <summary>页面上方的提示条（和图库的一样：有按钮时 10 秒、没有时 6 秒后收起）。</summary>
    public void ShowResult(string message, string? actionText = null, Func<Task>? action = null)
    {
        ResultBar.Message = message;
        if (actionText is not null && action is not null)
        {
            var button = new Button { Content = actionText };
            button.Click += async (_, _) =>
            {
                ResultBar.IsOpen = false;
                try { await action(); }
                catch (Exception ex) { App.LogCrash("人物页提示条的按钮", ex); }
            };
            ResultBar.ActionButton = button;
        }
        else ResultBar.ActionButton = null;
        ResultBar.IsOpen = true;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(action is null ? 6 : 10);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => { if (ResultBar.Message == message) ResultBar.IsOpen = false; };
        timer.Start();
    }
}
