using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SmartPhoto.Core.Lookup;
using SmartPhoto.Core.Timeline;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 大图里的「查询」（docs/design/visual-lookup.md 第 2 节）：右上的面板说这是什么（名字、类别、把握），
/// 「找相同的」「在维基百科上看」「不是这个」，下面「也可能是」点了换成那个看；裁框认的时候照片上框出是哪一块。
/// 信息里「认出：××」是后台记下的标签，点了等于「找相同的」。
/// </summary>
public sealed partial class PhotoViewer
{
    /// <summary>名字用哪种语言：跟界面语言（名字表只有中、日、英，其它语言用英文）。</summary>
    private static string s_lookupLang => Core.Localization.Loc.Language switch
    {
        "zh-Hans" or "zh-Hant" or Core.Localization.Loc.PseudoLanguage => "zh",
        "ja" => "ja",
        _ => "en",
    };

    private Func<long, CancellationToken, Task<MainViewModel.ViewerLookup>>? _lookup;
    private Func<long, Task<IReadOnlyList<LabelEntry>>>? _lookupLabels;
    private Func<long, string, Task>? _lookupReject;
    private Func<long, string, Task>? _lookupUndo;
    private bool _lookupOpen;
    private LookupResult? _lookupResult;
    private int _lookupShown;          // 面板上显示的是第几个候选
    private long _lookupPhotoId = -1;  // 面板结果属于哪张
    private CancellationTokenSource? _lookupCts;
    private int _lookupRowSeq;

    /// <summary>点了「找相同的」或信息里的名字：主窗口关掉大图，搜这个名字。</summary>
    public event EventHandler<string>? LookupSearchRequested;

    public void InitializeLookup(Func<long, CancellationToken, Task<MainViewModel.ViewerLookup>> lookup,
        Func<long, Task<IReadOnlyList<LabelEntry>>> labels, Func<long, string, Task> reject, Func<long, string, Task> undo)
    {
        _lookup = lookup;
        _lookupLabels = labels;
        _lookupReject = reject;
        _lookupUndo = undo;
        ImageHost.SizeChanged += (_, _) => LayoutLookupBox();
    }

    private bool CanLookup => IsOpen && !_closing && _current >= 0 && _current < _index.Count && _lookup is not null && AppPurpose.IsFull
                              && !_index.Photos[_current].IsVideo && !IsLoose(_current) && !IsTrashMode;

    private void LookupButton_Click(object sender, RoutedEventArgs e)
    {
        SetLookupOpen(LookupButton.IsChecked == true);
        Focus(FocusState.Programmatic);
    }

    private void ToggleLookup() => SetLookupOpen(!_lookupOpen);

    private void SetLookupOpen(bool open)
    {
        _lookupOpen = open && CanLookup;
        LookupButton.IsChecked = _lookupOpen;
        LookupPanel.Visibility = _lookupOpen ? Visibility.Visible : Visibility.Collapsed;
        if (_lookupOpen)
        {
            SetTextOpen(false);
            if (_subjectOpen) ExitSubjectMode();
            _ = LoadLookupAsync();
        }
        else
        {
            _lookupCts?.Cancel();
            HideLookupBox();
        }
    }

    /// <summary>换了一张（ShowAtAsync 里调）：按钮、星标、「认出」一行跟着变，面板开着就认这一张。</summary>
    private void OnPhotoChangedForLookup(TimelinePhoto photo)
    {
        _lookupCts?.Cancel();
        _lookupResult = null;
        _lookupPhotoId = -1;
        HideLookupBox();
        bool can = _lookup is not null && AppPurpose.IsFull && !photo.IsVideo && !FolderView.IsLoose(photo) && !IsTrashMode;
        LookupButton.Visibility = can ? Visibility.Visible : Visibility.Collapsed;
        _ = UpdateLookupRowAsync(photo.Id, can);
        if (!can) { SetLookupOpen(false); return; }
        if (_lookupOpen) _ = LoadLookupAsync();
    }

    /// <summary>关闭查看器时调：面板关掉（下次打开默认不显示）。</summary>
    private void ResetLookup()
    {
        _lookupCts?.Cancel();
        _lookupOpen = false;
        LookupButton.IsChecked = false;
        LookupPanel.Visibility = Visibility.Collapsed;
        HideLookupBox();
    }

    // ---------------- 信息里「认出：××」和按钮上的星标 ----------------

    private async Task UpdateLookupRowAsync(long photoId, bool can)
    {
        int seq = ++_lookupRowSeq;
        LookupRow.Visibility = Visibility.Collapsed;
        LookupStar.Visibility = Visibility.Collapsed;
        LookupLinks.Children.Clear();
        if (!can || _lookupLabels is null) return;
        try
        {
            var labels = await _lookupLabels(photoId);
            if (seq != _lookupRowSeq || labels.Count == 0) return;
            for (int k = 0; k < labels.Count; k++)
            {
                var name = DisplayName(labels[k]);
                var link = new HyperlinkButton
                {
                    Content = new TextBlock { Text = k < labels.Count - 1 ? name + L("、") : name, FontSize = 12 },
                    Padding = new Thickness(0),
                    Foreground = new SolidColorBrush(Colors.White),
                };
                ToolTipService.SetToolTip(link, L("查找同类照片"));
                link.Click += (_, _) => LookupSearchRequested?.Invoke(this, name);
                LookupLinks.Children.Add(link);
            }
            LookupRow.Visibility = Visibility.Visible;
            LookupStar.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { App.LogCrash("大图：认出", ex); }
    }

    // ---------------- 面板 ----------------

    private async Task LoadLookupAsync()
    {
        _lookupCts?.Cancel();
        var cts = new CancellationTokenSource();
        _lookupCts = cts;
        var ct = cts.Token;
        if (!CanLookup) return;
        var photo = _index.Photos[_current];
        HideLookupBox();
        LookupMain.Visibility = Visibility.Collapsed;
        LookupOthers.Visibility = Visibility.Collapsed;
        LookupStatus.Visibility = Visibility.Collapsed;
        LookupBusy.Visibility = Visibility.Visible;
        MainViewModel.ViewerLookup answer;
        try { answer = await _lookup!(photo.Id, ct); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            App.LogCrash("大图：查询", ex);
            answer = new(null, L("识别时出错：") + ex.Message);
        }
        if (ct.IsCancellationRequested || !_lookupOpen) return;
        LookupBusy.Visibility = Visibility.Collapsed;
        _lookupPhotoId = photo.Id;
        _lookupResult = answer.Result;
        _lookupShown = 0;
        if (answer.Result is not { Best: not null } r)
        {
            SetLookupStatus(answer.Message ?? MissText(answer.Result?.Miss ?? LookupMiss.TooWeak));
            return;
        }
        ShowLookupCandidate(0);
        if (r.CropRegion is { } region && !photo.IsEdited) ShowLookupBox(region);
    }

    private static string MissText(LookupMiss miss) => miss switch
    {
        LookupMiss.Document => L("此照片可能是文档或屏幕截图，不进行识别。"),
        LookupMiss.NoNearbyLandmark => L("未能识别。附近 3 公里内没有可识别的地标。"),
        LookupMiss.NoCategory => L("未能识别。可识别的类别为植物、动物、地标和美食。"),
        _ => L("未能识别。"),
    };

    private void SetLookupStatus(string? text)
    {
        LookupStatus.Text = text ?? "";
        LookupStatus.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>面板上显示第 <paramref name="index"/> 个候选；别的候选列在「也可能是」里。</summary>
    private void ShowLookupCandidate(int index)
    {
        if (_lookupResult is not { } r || index < 0 || index >= r.Candidates.Count) return;
        _lookupShown = index;
        var label = r.Candidates[index].Label;
        SetLookupStatus(null);
        LookupName.Text = DisplayName(label);
        var tier = index > 0 ? L("也可能是") : r.Tier == LookupTier.Strong ? L("很可能是") : L("可能是");
        LookupKind.Text = $"{CategoryText(label.Category)} · {tier}";
        var detail = LookupDetailFor(label);
        LookupDetail.Text = detail;
        LookupDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        LookupWikiButton.Visibility = AppSettings.LookupWikipediaButton && WikipediaUri(label) is not null
            ? Visibility.Visible : Visibility.Collapsed;
        LookupMain.Visibility = Visibility.Visible;

        LookupOtherLinks.Children.Clear();
        for (int k = 0; k < r.Candidates.Count; k++)
        {
            if (k == index) continue;
            int target = k;
            var c = r.Candidates[k].Label;
            var link = new HyperlinkButton
            {
                Content = new TextBlock { Text = L($"{DisplayName(c)}（{CategoryText(c.Category)}）"), FontSize = 13 },
                Padding = new Thickness(0, 2, 0, 2),
            };
            ToolTipService.SetToolTip(link, L("查看此结果"));
            link.Click += (_, _) => { ShowLookupCandidate(target); Focus(FocusState.Programmatic); };
            LookupOtherLinks.Children.Add(link);
        }
        LookupOthers.Visibility = LookupOtherLinks.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private LabelEntry? ShownLookupLabel =>
        _lookupResult is { } r && _lookupShown < r.Candidates.Count ? r.Candidates[_lookupShown].Label : null;

    private void LookupSame_Click(object sender, RoutedEventArgs e)
    {
        if (ShownLookupLabel is { } label) LookupSearchRequested?.Invoke(this, DisplayName(label));
    }

    private async void LookupWiki_Click(object sender, RoutedEventArgs e)
    {
        Focus(FocusState.Programmatic);
        if (ShownLookupLabel is not { } label || WikipediaUri(label) is not { } uri) return;
        try { await Windows.System.Launcher.LaunchUriAsync(uri); }
        catch (Exception ex) { ShowToast(L($"无法打开浏览器：{ex.Message}")); }
    }

    private async void LookupReject_Click(object sender, RoutedEventArgs e)
    {
        Focus(FocusState.Programmatic);
        if (ShownLookupLabel is not { } label || _lookupReject is null || _lookupPhotoId < 0) return;
        long photoId = _lookupPhotoId;
        var name = DisplayName(label);
        try { await _lookupReject(photoId, label.Id); }
        catch (Exception ex) { ShowToast(L($"记录失败：{ex.Message}")); return; }
        ShowActionToast(L($"已记录：此照片不是「{name}」"), L("撤销"), async () =>
        {
            if (_lookupUndo is null) return;
            await _lookupUndo(photoId, label.Id);
            RefreshLookupFor(photoId);
        });
        RefreshLookupFor(photoId);
    }

    /// <summary>还在看这一张时，重新认、重读「认出」一行。</summary>
    private void RefreshLookupFor(long photoId)
    {
        if (!CanLookup || _index.Photos[_current].Id != photoId) return;
        _ = UpdateLookupRowAsync(photoId, true);
        if (_lookupOpen) _ = LoadLookupAsync();
    }

    // ---------------- 名字、说明 ----------------

    private static string DisplayName(LabelEntry label) =>
        label.Name.For(s_lookupLang) ?? label.Scientific ?? label.Id;

    private static string CategoryText(LookupCategory c) => c switch
    {
        LookupCategory.Dog => L("狗"),
        LookupCategory.Cat => L("猫"),
        LookupCategory.Bird => L("鸟"),
        LookupCategory.Animal => L("动物"),
        LookupCategory.Plant => L("植物"),
        LookupCategory.Landmark => L("地标"),
        LookupCategory.Food => L("美食"),
        _ => "",
    };

    /// <summary>学名（动植物）或所在城市（地标），再加别的语言的名字。</summary>
    private static string LookupDetailFor(LabelEntry label)
    {
        var parts = new List<string>();
        if (label.Category == LookupCategory.Landmark)
        {
            if (label.City.For(s_lookupLang) is { Length: > 0 } city) parts.Add(city);
        }
        else if (label.Scientific is { Length: > 0 } sci) parts.Add(sci);
        var shown = DisplayName(label);
        foreach (var n in new[] { label.Name.Zh, label.Name.Ja, label.Name.En })
            if (n is { Length: > 0 } && n != shown && !parts.Contains(n)) parts.Add(n);
        return string.Join(" · ", parts);
    }

    /// <summary>维基百科的页面：先找界面语言的，没有就按 中→日→英 找。</summary>
    private static Uri? WikipediaUri(LabelEntry label)
    {
        var w = label.Wikipedia;
        var order = s_lookupLang == "ja"
            ? new[] { ("ja", w.Ja), ("zh", w.Zh), ("en", w.En) }
            : new[] { ("zh", w.Zh), ("ja", w.Ja), ("en", w.En) };
        foreach (var (lang, title) in order)
            if (title is { Length: > 0 })
                return new Uri($"https://{lang}.wikipedia.org/wiki/{Uri.EscapeDataString(title.Replace(' ', '_'))}");
        return null;
    }

    // ---------------- 照片上的框 ----------------

    private LookupRegion? _lookupRegion;

    private void ShowLookupBox(LookupRegion region)
    {
        _lookupRegion = region;
        LookupOverlay.Children.Clear();
        // 白框外面一圈半透明的黑：亮的、暗的照片上都看得清
        LookupOverlay.Children.Add(new Border
        {
            BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(0x80, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Child = new Border
            {
                BorderBrush = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(8),
            },
        });
        LookupOverlay.Visibility = Visibility.Visible;
        LayoutLookupBox();
    }

    private void HideLookupBox()
    {
        _lookupRegion = null;
        LookupOverlay.Children.Clear();
        LookupOverlay.Visibility = Visibility.Collapsed;
    }

    private void LayoutLookupBox()
    {
        if (_lookupRegion is not { } r || LookupOverlay.Children.Count == 0) return;
        double w = ImageHost.Width, h = ImageHost.Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return;
        LookupOverlay.Width = w;
        LookupOverlay.Height = h;
        var box = (FrameworkElement)LookupOverlay.Children[0];
        const double pad = 4;
        double x = Math.Max(0, r.X * w - pad), y = Math.Max(0, r.Y * h - pad);
        Canvas.SetLeft(box, x);
        Canvas.SetTop(box, y);
        box.Width = Math.Max(8, Math.Min(w - x, r.Width * w + pad * 2));
        box.Height = Math.Max(8, Math.Min(h - y, r.Height * h + pad * 2));
    }
}
