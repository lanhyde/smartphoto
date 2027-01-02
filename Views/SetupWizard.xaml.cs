using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Localization;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>向导选好的东西。跳过时：不加文件夹，功能按默认（人物开、按内容搜索关、文字识别按系统语言、地图到时候再问）。</summary>
/// <param name="Simple">「简单看图和调色」：功能那几项不算数。</param>
public sealed record SetupChoices(bool Simple, IReadOnlyList<string> Folders, bool People, bool Scene, IReadOnlyList<string>? OcrLanguages, bool? MapOnline, bool? CheckUpdates)
{
    public static SetupChoices Defaults => new(Simple: false, [], People: true, Scene: false, OcrLanguages: null, MapOnline: null, CheckUpdates: null);
}

/// <summary>
/// 第一次打开的向导（docs/design/i18n-setup-wizard.md 第 2 节）。只收集选择，不改任何设置；
/// 做完或跳过时发 <see cref="Completed"/>，由主窗口去设。只有换语言是马上存的（要重新打开才生效）。
/// </summary>
public sealed partial class SetupWizard : UserControl
{
    private enum Page { Language, Purpose, Folders, Features, Done }

    private Page _page;
    private bool _featuresOnly;
    private WindowId _windowId;
    private readonly List<string> _folders = [];
    private readonly Dictionary<string, string> _ocrNames = new(StringComparer.OrdinalIgnoreCase);

    public SetupWizard()
    {
        InitializeComponent();
    }

    /// <summary>做完（带选择）或跳过（<see cref="SetupChoices.Defaults"/>）。</summary>
    public event EventHandler<SetupChoices>? Completed;

    /// <summary>只问功能时（<see cref="Start"/> 的 featuresOnly）：选好了；null = 取消。</summary>
    public event EventHandler<SetupChoices?>? FeaturesChosen;

    /// <summary>换了界面语言：主窗口重新打开应用（语言和下次从哪一步开始已经存好）。</summary>
    public event EventHandler? RestartRequested;

    /// <param name="featuresOnly">只出「需要使用哪些功能」这一页：设置里从简单用途换到完整功能时。</param>
    public void Start(WindowId windowId, bool featuresOnly = false)
    {
        _windowId = windowId;
        _featuresOnly = featuresOnly;
        SkipButton.Content = featuresOnly ? L("取消") : L("跳过");
        ToolTipService.SetToolTip(SkipButton, featuresOnly ? null : L("不添加文件夹，其他均使用默认设置。以后均可在「设置」中更改。"));

        LanguageButtons.Items.Clear();
        var current = Loc.Language;
        foreach (var (tag, name) in Loc.Supported)
        {
            LanguageButtons.Items.Add(new RadioButton { Content = name, Tag = tag });
            if (tag == current) LanguageButtons.SelectedIndex = LanguageButtons.Items.Count - 1;
        }
        LanguageButtons.SelectionChanged += (_, _) =>
            LanguageRestartNote.Visibility = SelectedLanguage() is { } t && t != Loc.Language ? Visibility.Visible : Visibility.Collapsed;

        _folders.Clear();
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (pictures.Length > 0 && Directory.Exists(pictures)) _folders.Add(pictures);
        BuildFolderList();

        SceneText.Text = L($"搜索「海边」「生日蛋糕」「猫」等词语即可找到照片。需要先从 Hugging Face 下载 {MainViewModel.SceneModelSizeText} 的模型，之后全部在本机计算，不会上传照片。");

        OcrList.Children.Clear();
        var installed = Imaging.WinRtOcrRecognizer.InstalledLanguages();
        var defaults = Imaging.WinRtOcrRecognizer.DefaultLanguages();
        _ocrNames.Clear();
        foreach (var (tag, name) in installed) _ocrNames[tag] = name;
        foreach (var (tag, name) in installed)
            OcrList.Children.Add(new CheckBox { Content = L($"{name}（{tag}）"), Tag = tag, IsChecked = defaults.Contains(tag) });
        OcrNoneText.Visibility = installed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdatePanel.Visibility = Platform.UpdateService.IsAvailable ? Visibility.Visible : Visibility.Collapsed;

        // 换语言重新打开以后：从语言后面那一步接着来
        var resume = AppSettings.SetupResumePage;
        AppSettings.SetupResumePage = 0;
        ShowPage(featuresOnly ? Page.Features : resume > 0 ? Page.Purpose : Page.Language);
    }

    private string? SelectedLanguage() => (LanguageButtons.SelectedItem as RadioButton)?.Tag as string;

    private bool IsSimple => PurposeButtons.SelectedIndex == 1;

    /// <summary>这次要走的几步：简单用途不问功能。</summary>
    private List<Page> Steps() => _featuresOnly ? [Page.Features]
        : IsSimple ? [Page.Language, Page.Purpose, Page.Folders, Page.Done]
        : [Page.Language, Page.Purpose, Page.Folders, Page.Features, Page.Done];

    private void ShowPage(Page page)
    {
        _page = page;
        static Visibility On(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        LanguagePage.Visibility = On(page == Page.Language);
        PurposePage.Visibility = On(page == Page.Purpose);
        FoldersPage.Visibility = On(page == Page.Folders);
        FeaturesPage.Visibility = On(page == Page.Features);
        DonePage.Visibility = On(page == Page.Done);
        StepText.Visibility = On(!_featuresOnly);
        BackButton.Visibility = On(page != Page.Language && !_featuresOnly);
        SkipButton.Visibility = On(page != Page.Done);
        NextButton.Content = _featuresOnly ? L("完成") : page == Page.Done ? L("开始使用") : L("下一步");
        UpdateStepText();
        if (page == Page.Done) SummaryText.Text = Summary();
    }

    private void UpdateStepText()
    {
        var steps = Steps();
        StepText.Text = L($"第 {steps.IndexOf(_page) + 1} 步，共 {steps.Count} 步");
    }

    private void Purpose_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StepText is not null && PurposeButtons is not null) UpdateStepText();
    }

    private void BuildFolderList()
    {
        FolderList.Children.Clear();
        foreach (var path in _folders)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new FontIcon { Glyph = "", FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
            var text = new TextBlock { Text = path, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "", FontSize = 12 },
                Padding = new Thickness(8, 6, 8, 6),
                Tag = path,
            };
            ToolTipService.SetToolTip(remove, L("不添加此文件夹"));
            remove.Click += (s, _) => { _folders.Remove((string)((Button)s).Tag); BuildFolderList(); };
            Grid.SetColumn(text, 1);
            Grid.SetColumn(remove, 2);
            row.Children.Add(icon);
            row.Children.Add(text);
            row.Children.Add(remove);
            FolderList.Children.Add(row);
        }
        NoFoldersText.Visibility = _folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(_windowId) { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            var result = await picker.PickSingleFolderAsync();
            if (result is null) return;
            if (!_folders.Contains(result.Path, StringComparer.OrdinalIgnoreCase)) _folders.Add(result.Path);
            BuildFolderList();
        }
        catch (Exception ex) { App.LogCrash("向导选文件夹", ex); }
    }

    private SetupChoices Choices() => new(
        IsSimple,
        _folders.ToList(),
        PeopleCheck.IsChecked == true,
        SceneCheck.IsChecked == true,
        OcrList.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList(),
        MapCheck.IsChecked == true,
        Platform.UpdateService.IsAvailable ? UpdateCheckBox.IsChecked == true : null);

    private string Summary()
    {
        var c = Choices();
        var lines = new List<string>
        {
            c.Folders.Count == 0 ? L("照片文件夹：暂不添加") : L($"照片文件夹：{string.Join(L("、"), c.Folders.Select(Path.GetFileName))}"),
            c.Simple ? L("用途：简单看图和调色") : L("用途：完整功能"),
        };
        if (!c.Simple) lines.AddRange([
            c.People ? L("人物与宠物：开启") : L("人物与宠物：关闭"),
            c.Scene ? L($"按内容搜索：开启（立即开始下载 {MainViewModel.SceneModelSizeText}）") : L("按内容搜索：关闭"),
            c.OcrLanguages is { Count: > 0 } o ? L($"照片里的文字：{string.Join(L("、"), o.Select(t => _ocrNames.GetValueOrDefault(t, t)))}") : L("照片中的文字：不识别"),
            c.MapOnline == true ? L("地图：在线地图") : L("地图：简易地图"),
        ]);
        return string.Join("\n", lines);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        var steps = Steps();
        int i = steps.IndexOf(_page);
        if (i > 0) ShowPage(steps[i - 1]);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_page == Page.Language && SelectedLanguage() is { } lang && lang != Loc.Language)
        {
            AppSettings.UiLanguage = lang;
            AppSettings.SetupResumePage = 1;
            RestartRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (_featuresOnly) { FeaturesChosen?.Invoke(this, Choices() with { Simple = false }); return; }
        var steps = Steps();
        int i = steps.IndexOf(_page);
        if (i < steps.Count - 1) { ShowPage(steps[i + 1]); return; }
        Completed?.Invoke(this, Choices());
    }

    /// <summary>跳过：已经选了的用途照样算数，其余用默认的。</summary>
    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (_featuresOnly) FeaturesChosen?.Invoke(this, null);
        else Completed?.Invoke(this, SetupChoices.Defaults with { Simple = IsSimple });
    }
}
