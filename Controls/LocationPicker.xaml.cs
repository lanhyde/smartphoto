using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using SmartPhoto.Core.Geo;
using SmartPhoto.ViewModels;
using Windows.System;

namespace SmartPhoto.Controls;

/// <summary>搜索框里的一个候选：地名或坐标。</summary>
public sealed class LocationSuggestion
{
    public required string Title { get; init; }
    public required string Detail { get; init; }
    public required double Latitude { get; init; }
    public required double Longitude { get; init; }
    /// <summary>移过去时地图放大到几级（城市 11，坐标 15）。</summary>
    public required double Zoom { get; init; }
    /// <summary>选了以后显示、记进「最近用过」的名字。</summary>
    public required string Label { get; init; }
}

public enum LocationPickKind { Set, Remove, Revert }

public readonly record struct LocationPickResult(LocationPickKind Kind, double Latitude = 0, double Longitude = 0, string? Label = null);

/// <summary>
/// 「调整位置」面板（式样书 docs/design/date-location.md 3.4）。四种方式选位置，结果都显示在地图的十字下：
/// 搜地名（离线索引 <see cref="PlaceSearch"/>）、粘贴坐标（<see cref="CoordinateParser"/>）、最近用过的 8 个、
/// 直接拖地图（map.html 的选点模式）。另外可以「删除位置」「复原为文件里的位置」。
/// 用 <see cref="PickAsync"/> 打开，选完（或取消）返回。
/// </summary>
public sealed partial class LocationPicker : UserControl
{
    private const string AppHost = "app.smartphoto";

    private Func<string, int, IReadOnlyList<PlaceSearch.Match>>? _search;
    private Func<double, double, string?>? _placeNameAt;
    private TaskCompletionSource<LocationPickResult?>? _tcs;
    private (double Lat, double Lon)? _selected;
    private string? _selectedLabel;
    private bool _webStarted, _webFailed, _ready, _loadedOnline;
    private (double Lng, double Lat, double Zoom)? _pendingCenter;
    private int _searchVersion;

    public LocationPicker()
    {
        InitializeComponent();
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    /// <param name="search">搜地名（查询, 最多几个）；后台线程调用。</param>
    /// <param name="placeNameAt">坐标附近的地名（反向地理编码）；没有时返回 null。</param>
    public void Initialize(Func<string, int, IReadOnlyList<PlaceSearch.Match>> search, Func<double, double, string?> placeNameAt)
    {
        _search = search;
        _placeNameAt = placeNameAt;
    }

    /// <param name="title">「调整位置」「调整 12 项的位置」</param>
    /// <param name="current">现在的位置（一张照片、或者几张都在同一处时）；地图先移到这里。</param>
    /// <param name="canRemove">有照片带位置：显示「删除位置」。</param>
    /// <param name="canRevert">有照片改过位置：显示「复原为文件里的位置」。</param>
    /// <returns>选好的结果；取消时 null。</returns>
    public Task<LocationPickResult?> PickAsync(string title, (double Lat, double Lon)? current, bool canRemove, bool canRevert)
    {
        _tcs?.TrySetResult(null);
        _tcs = new TaskCompletionSource<LocationPickResult?>();

        TitleText.Text = title;
        RemoveButton.Visibility = canRemove ? Visibility.Visible : Visibility.Collapsed;
        RevertButton.Visibility = canRevert ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.Text = "";
        SearchBox.ItemsSource = null;
        _selected = current;
        _selectedLabel = current is { } c ? NameAt(c.Lat, c.Lon) : null;
        BuildRecent();
        UpdateSelection();
        Visibility = Visibility.Visible;

        // 地图先移到：现在的位置 > 最近用过的第一个 > 地图页上次看的地方
        var recent = AppSettings.RecentLocations;
        if (current is { } cur) MoveMap(cur.Lon, cur.Lat, 14);
        else if (recent.Count > 0) MoveMap(recent[0].Lon, recent[0].Lat, 10);
        else if (AppSettings.MapView is { } v) MoveMap(v.Lng, v.Lat, Math.Min(v.Zoom, 10));
        else MoveMap(139.8, 35.7, 4);

        _ = EnsureWebAsync();
        // 地名索引第一次用时要读 2 MB：先在后台读好
        if (_search is { } s) _ = Task.Run(() => s("", 0));
        SearchBox.Focus(FocusState.Programmatic);
        return _tcs.Task;
    }

    private void Finish(LocationPickResult? result)
    {
        Visibility = Visibility.Collapsed;
        var tcs = _tcs;
        _tcs = null;
        tcs?.TrySetResult(result);
    }

    // ---------------- 选中的位置 ----------------

    private void Select(double lat, double lon, string? label, double? zoom)
    {
        _selected = (lat, lon);
        _selectedLabel = label ?? NameAt(lat, lon);
        UpdateSelection();
        if (zoom is { } z) MoveMap(lon, lat, z);
    }

    private void UpdateSelection()
    {
        OkButton.IsEnabled = _selected is not null;
        if (_selected is not { } s)
        {
            SelectionText.Text = L("搜索地名、粘贴坐标，或拖动地图使十字准星对准拍摄地点。");
            return;
        }
        var coords = FormatCoords(s.Lat, s.Lon);
        SelectionText.Text = _selectedLabel is { Length: > 0 } name ? L($"位置：{name}　{coords}") : L($"位置：{coords}");
    }

    private string? NameAt(double lat, double lon)
    {
        try { return _placeNameAt?.Invoke(lat, lon); }
        catch (Exception) { return null; }
    }

    private static string FormatCoords(double lat, double lon) =>
        string.Create(CultureInfo.InvariantCulture, $"{lat:F5}, {lon:F5}");

    // ---------------- 搜索框 ----------------

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        int version = ++_searchVersion;
        var text = sender.Text;
        try
        {
            var items = await Task.Run(() => Suggest(text));
            if (version != _searchVersion) return;   // 已经又输入了
            sender.ItemsSource = items;
        }
        catch (Exception ex)
        {
            App.LogCrash("搜索地名", ex);
        }
    }

    private List<LocationSuggestion> Suggest(string text)
    {
        var list = new List<LocationSuggestion>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        if (CoordinateParser.TryParse(text, out var lat, out var lon))
        {
            var near = NameAt(lat, lon);
            list.Add(new LocationSuggestion
            {
                Title = L($"坐标 {FormatCoords(lat, lon)}"),
                Detail = near is null ? L("移至此坐标") : L($"在{near}附近"),
                Latitude = lat, Longitude = lon, Zoom = 15, Label = near ?? FormatCoords(lat, lon),
            });
            return list;
        }
        if (_search is null) return list;
        foreach (var m in _search(text, 8))
        {
            var p = m.Place;
            var country = CountryName(p.CountryCode);
            bool showMatched = PlaceSearch.Fold(m.MatchedName) != PlaceSearch.Fold(p.Name) && !p.Name.Contains(m.MatchedName);
            list.Add(new LocationSuggestion
            {
                Title = showMatched ? L($"{p.Name}（{m.MatchedName}）") : p.Name,
                Detail = country,
                Latitude = p.Latitude, Longitude = p.Longitude, Zoom = 11, Label = p.Name,
            });
        }
        return list;
    }

    /// <summary>国家名按系统的界面语言（「日本」「Japan」）；不认识的代码原样显示。</summary>
    private static string CountryName(string code)
    {
        try { return new RegionInfo(code).DisplayName; }
        catch (ArgumentException) { return code; }
    }

    private void SearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is LocationSuggestion s) Select(s.Latitude, s.Longitude, s.Label, s.Zoom);
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var s = args.ChosenSuggestion as LocationSuggestion
                ?? (sender.ItemsSource as IReadOnlyList<LocationSuggestion>)?.FirstOrDefault()
                ?? Suggest(sender.Text).FirstOrDefault();
        if (s is null) return;
        Select(s.Latitude, s.Longitude, s.Label, s.Zoom);
        sender.Text = s.Label;
        sender.ItemsSource = null;
    }

    // ---------------- 最近用过 ----------------

    private void BuildRecent()
    {
        RecentItems.Children.Clear();
        var recent = AppSettings.RecentLocations;
        RecentRow.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var r in recent)
        {
            var b = new HyperlinkButton { Content = r.Label, Padding = new Thickness(6, 2, 6, 2), FontSize = 13 };
            ToolTipService.SetToolTip(b, FormatCoords(r.Lat, r.Lon));
            b.Click += (_, _) => Select(r.Lat, r.Lon, r.Label, 13);
            RecentItems.Children.Add(b);
        }
    }

    /// <summary>确定后记进「最近用过」：同一处（100 米以内）只留最新的，最多 8 个。</summary>
    public static void Remember(double lat, double lon, string label)
    {
        var list = AppSettings.RecentLocations
            .Where(r => Math.Abs(r.Lat - lat) > 0.001 || Math.Abs(r.Lon - lon) > 0.001)
            .Prepend((lat, lon, label))
            .Take(8)
            .ToList();
        AppSettings.RecentLocations = list;
    }

    // ---------------- 按钮 ----------------

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } s) return;
        Finish(new LocationPickResult(LocationPickKind.Set, s.Lat, s.Lon, _selectedLabel ?? FormatCoords(s.Lat, s.Lon)));
    }

    private void Remove_Click(object sender, RoutedEventArgs e) => Finish(new LocationPickResult(LocationPickKind.Remove));
    private void Revert_Click(object sender, RoutedEventArgs e) => Finish(new LocationPickResult(LocationPickKind.Revert));
    private void Cancel_Click(object sender, RoutedEventArgs e) => Finish(null);

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            // 搜索框的候选列表开着时 Esc 先关列表
            if (SearchBox.IsSuggestionListOpen) return;
            Finish(null);
            e.Handled = true;
        }
    }

    // ---------------- 地图（map.html 的选点模式） ----------------

    private void MoveMap(double lng, double lat, double zoom)
    {
        _pendingCenter = (lng, lat, zoom);
        if (_ready) _ = ApplyPendingCenterAsync();
    }

    private async Task ApplyPendingCenterAsync()
    {
        if (_pendingCenter is not { } c || Web.CoreWebView2 is null) return;
        _pendingCenter = null;
        try
        {
            await Web.CoreWebView2.ExecuteScriptAsync(string.Create(CultureInfo.InvariantCulture,
                $"window.smartphoto.setCenter({c.Lng},{c.Lat},{c.Zoom})"));
        }
        catch (Exception ex)
        {
            App.LogCrash("选点地图", ex);
        }
    }

    private async Task EnsureWebAsync()
    {
        bool online = AppSettings.MapOnline == true;
        if (_webFailed) return;
        if (_webStarted)
        {
            // WebView2 还在启动时不用管，启动完会按当时的设置打开
            if (Web.CoreWebView2 is not null && online != _loadedOnline) Navigate(online);
            return;
        }
        _webStarted = true;
        try
        {
            await Web.EnsureCoreWebView2Async();
        }
        catch (Exception ex)
        {
            _webFailed = true;
            Web.Visibility = Visibility.Collapsed;
            MapMessage.Text = L($"地图需要 Microsoft Edge WebView2 运行时（{ex.Message}）。仍可搜索地名或粘贴坐标。");
            MapMessage.Visibility = Visibility.Visible;
            return;
        }
        var core = Web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsSwipeNavigationEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.SetVirtualHostNameToFolderMapping(AppHost, Path.Combine(AppContext.BaseDirectory, "Assets", "map"),
            CoreWebView2HostResourceAccessKind.Allow);
        core.NavigationStarting += (_, args) =>
        {
            if (!args.Uri.StartsWith($"https://{AppHost}/", StringComparison.OrdinalIgnoreCase)) args.Cancel = true;
        };
        core.NewWindowRequested += async (_, args) =>
        {
            args.Handled = true;
            if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                await Launcher.LaunchUriAsync(uri);
        };
        core.WebMessageReceived += Core_WebMessageReceived;
        Navigate(AppSettings.MapOnline == true);   // 启动 WebView2 期间设置可能改过
    }

    private void Navigate(bool online)
    {
        _ready = false;
        _loadedOnline = online;
        Web.CoreWebView2.Navigate($"https://{AppHost}/map.html?online={(online ? 1 : 0)}&pick=1");
    }

    private async void Core_WebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            var root = doc.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "ready":
                    _ready = true;
                    await ApplyPendingCenterAsync();
                    break;
                case "pick":
                    // 只有用户拖的才算选了位置（应用移过去的已经选好了）
                    if (!IsOpen || !root.GetProperty("user").GetBoolean()) break;
                    var c = root.GetProperty("center");
                    Select(c[1].GetDouble(), c[0].GetDouble(), null, null);
                    SearchBox.Text = "";
                    break;
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("选点地图消息", ex);
        }
    }
}
