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
public sealed record SetupChoices(IReadOnlyList<string> Folders, bool People, bool Scene, IReadOnlyList<string>? OcrLanguages, bool? MapOnline)
{
    public static SetupChoices Defaults => new([], People: true, Scene: false, OcrLanguages: null, MapOnline: null);
}

/// <summary>
/// 第一次打开的向导（docs/design/i18n-setup-wizard.md 第 2 节）。只收集选择，不改任何设置；
/// 做完或跳过时发 <see cref="Completed"/>，由主窗口去设。只有换语言是马上存的（要重新打开才生效）。
/// </summary>
public sealed partial class SetupWizard : UserControl
{
    private const int Pages = 4;
    private int _page;
    private WindowId _windowId;
    private readonly List<string> _folders = [];
    private readonly Dictionary<string, string> _ocrNames = new(StringComparer.OrdinalIgnoreCase);

    public SetupWizard()
    {
        InitializeComponent();
    }

    /// <summary>做完（带选择）或跳过（<see cref="SetupChoices.Defaults"/>）。</summary>
    public event EventHandler<SetupChoices>? Completed;

    /// <summary>换了界面语言：主窗口重新打开应用（语言和下次从哪一步开始已经存好）。</summary>
    public event EventHandler? RestartRequested;

    public void Start(WindowId windowId)
    {
        _windowId = windowId;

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

        // 换语言重新打开以后：从语言后面那一步接着来
        var resume = AppSettings.SetupResumePage;
        AppSettings.SetupResumePage = 0;
        ShowPage(resume is > 0 and < Pages ? resume : 0);
    }

    private string? SelectedLanguage() => (LanguageButtons.SelectedItem as RadioButton)?.Tag as string;

    private void ShowPage(int page)
    {
        _page = page;
        LanguagePage.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        FoldersPage.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        FeaturesPage.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        DonePage.Visibility = page == 3 ? Visibility.Visible : Visibility.Collapsed;
        StepText.Text = L($"第 {page + 1} 步，共 {Pages} 步");
        BackButton.Visibility = page > 0 ? Visibility.Visible : Visibility.Collapsed;
        SkipButton.Visibility = page < Pages - 1 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = page == Pages - 1 ? L("开始使用") : L("下一步");
        if (page == 3) SummaryText.Text = Summary();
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
        _folders.ToList(),
        PeopleCheck.IsChecked == true,
        SceneCheck.IsChecked == true,
        OcrList.Children.OfType<CheckBox>().Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList(),
        MapCheck.IsChecked == true);

    private string Summary()
    {
        var c = Choices();
        var lines = new List<string>
        {
            c.Folders.Count == 0 ? L("照片文件夹：暂不添加") : L($"照片文件夹：{string.Join(L("、"), c.Folders.Select(Path.GetFileName))}"),
            c.People ? L("人物与宠物：开启") : L("人物与宠物：关闭"),
            c.Scene ? L($"按内容搜索：开启（立即开始下载 {MainViewModel.SceneModelSizeText}）") : L("按内容搜索：关闭"),
            c.OcrLanguages is { Count: > 0 } o ? L($"照片里的文字：{string.Join(L("、"), o.Select(t => _ocrNames.GetValueOrDefault(t, t)))}") : L("照片中的文字：不识别"),
            c.MapOnline == true ? L("地图：在线地图") : L("地图：简易地图"),
        };
        return string.Join("\n", lines);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_page > 0) ShowPage(_page - 1);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_page == 0 && SelectedLanguage() is { } lang && lang != Loc.Language)
        {
            AppSettings.UiLanguage = lang;
            AppSettings.SetupResumePage = 1;
            RestartRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (_page < Pages - 1) { ShowPage(_page + 1); return; }
        Completed?.Invoke(this, Choices());
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => Completed?.Invoke(this, SetupChoices.Defaults);
}
