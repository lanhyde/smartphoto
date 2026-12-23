using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Views;

/// <summary>
/// 地图页（式样书 docs/design/map.md）。地图本身是 WebView2 里的 MapLibre（Assets/map/map.html），
/// 页面和应用之间只用 WebMessage 通信；页面只能读应用自带的文件（https://app.smartphoto/）和缩略图缓存
///（https://thumbs.smartphoto/），在线地图要用户同意后才打开。
/// </summary>
public sealed partial class MapPage : UserControl
{
    private const string AppHost = "app.smartphoto";
    private const string ThumbsHost = "thumbs.smartphoto";
    /// <summary>拍摄时间换成从 1900 年起的秒数，乘上它再加 id：聚合时取最大值就得到最新那张（map.js 里同样的约定）。</summary>
    private const long KeyIdFactor = 1_000_000;
    private static readonly long s_epoch1900 = new DateTime(1900, 1, 1).Ticks;

    private MainViewModel _vm = null!;
    /// <summary>上次发给页面的照片位置（id → 经度、纬度），大图里点地名时用。</summary>
    private Dictionary<long, (double Lng, double Lat)> _locations = [];
    /// <summary>要飞过去的照片（地图页还没准备好时先记着，发完照片再飞）。</summary>
    private long? _pendingFocus;
    private bool _webStarted, _ready, _loadedOnline, _visible;

    public MapPage()
    {
        InitializeComponent();
    }

    /// <summary>点了一个圆点：这些照片的 id（第 2 步：主窗口打开它们的网格）。</summary>
    public event EventHandler<IReadOnlyList<long>>? PhotosOpened;

    /// <summary>点了「N 张可以按时间补上位置 →」。</summary>
    public event EventHandler? SuggestionsRequested;

    private void SuggestLink_Click(object sender, RoutedEventArgs e) => SuggestionsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>数一下能按时间补上位置的照片，有就在标题下面显示入口。</summary>
    private async Task UpdateSuggestLinkAsync()
    {
        try
        {
            int n = await _vm.CountLocationSuggestionsAsync();
            SuggestLink.Content = L($"{n:N0} 张可按时间补充位置 →");
            SuggestLink.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            App.LogCrash("数补位置建议", ex);
        }
    }

    public void Initialize(MainViewModel vm)
    {
        _vm = vm;
        // 图库变了（扫描完、删除、合并）：正开着地图就重新发一遍照片
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Timeline) && _visible && _ready) _ = PushPhotosAsync();
        };
    }

    /// <summary>切到地图页时调用。</summary>
    public async Task ShowAsync()
    {
        _visible = true;
        if (AppSettings.MapOnline is not { } online)
        {
            ShowOnly(ConsentPanel);
            return;
        }
        // 设置里改过在线 / 简易：重新打开页面。WebView2 还在启动时不用管，启动完会按当时的设置打开
        if (_webStarted && Web.CoreWebView2 is not null && online != _loadedOnline) { _ready = false; Navigate(online); }
        await EnsureWebAsync(online);
        if (_ready)
        {
            await PushPhotosAsync();
            // 上次是没联网退回的简易地图：切回来时马上试一次在线地图
            if (online && Web.CoreWebView2 is { } core) await core.ExecuteScriptAsync("window.smartphoto.retryOnline()");
        }
    }

    public void Hide() => _visible = false;

    /// <summary>
    /// 在地图上看这张照片：飞到它的位置。主窗口随后切到地图页，<see cref="ShowAsync"/> 发完照片就会飞过去。
    /// </summary>
    public void FocusPhoto(long photoId) => _pendingFocus = photoId;

    private void ShowOnly(UIElement element)
    {
        ConsentPanel.Visibility = element == ConsentPanel ? Visibility.Visible : Visibility.Collapsed;
        MessagePanel.Visibility = element == MessagePanel ? Visibility.Visible : Visibility.Collapsed;
        Web.Visibility = element == Web ? Visibility.Visible : Visibility.Collapsed;
        HeaderCard.Visibility = element == Web ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowMessage(string title, string text)
    {
        MessageTitle.Text = title;
        MessageText.Text = text;
        ShowOnly(MessagePanel);
    }

    private async void UseOnline_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.MapOnline = true;
        await ShowAsync();
    }

    private async void UseOffline_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.MapOnline = false;
        await ShowAsync();
    }

    private async void ShowAll_Click(object sender, RoutedEventArgs e)
    {
        if (_ready) await Web.CoreWebView2.ExecuteScriptAsync("window.smartphoto.showAll()");
    }

    // ---------------- WebView2 ----------------

    private async Task EnsureWebAsync(bool online)
    {
        if (_webStarted)
        {
            ShowOnly(Web);
            return;
        }
        _webStarted = true;
        try
        {
            await Web.EnsureCoreWebView2Async();
        }
        catch (Exception ex)
        {
            _webStarted = false;
            ShowMessage(L("地图需要 Microsoft Edge WebView2 运行时"),
                L($"此电脑上未找到 WebView2 运行时（{ex.Message}）。请在微软网站搜索「WebView2 Runtime」，下载安装后重新启动 SmartPhoto。"));
            return;
        }

        var core = Web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;      // Ctrl+滚轮留给地图
        core.Settings.IsSwipeNavigationEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.SetVirtualHostNameToFolderMapping(AppHost, Path.Combine(AppContext.BaseDirectory, "Assets", "map"),
            CoreWebView2HostResourceAccessKind.Allow);
        core.SetVirtualHostNameToFolderMapping(ThumbsHost, _vm.Thumbnails.CacheDirectory, CoreWebView2HostResourceAccessKind.Allow);

        // 只允许在自己的页面里；地图署名里的链接（OpenStreetMap 等）用系统浏览器打开
        core.NavigationStarting += (_, args) =>
        {
            if (!args.Uri.StartsWith($"https://{AppHost}/", StringComparison.OrdinalIgnoreCase)) args.Cancel = true;
        };
        core.NewWindowRequested += async (_, args) =>
        {
            args.Handled = true;
            if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                await Windows.System.Launcher.LaunchUriAsync(uri);
        };
        core.WebMessageReceived += Core_WebMessageReceived;

        ShowOnly(Web);
        Navigate(AppSettings.MapOnline == true);   // 启动 WebView2 期间设置可能改过
    }

    private void Navigate(bool online)
    {
        _loadedOnline = online;
        FallbackBar.IsOpen = false;
        Web.CoreWebView2.Navigate($"https://{AppHost}/map.html?online={(online ? 1 : 0)}");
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
                    await PushPhotosAsync();
                    break;
                case "open":
                    var ids = new List<long>();
                    foreach (var v in root.GetProperty("ids").EnumerateArray()) ids.Add(v.GetInt64());
                    PhotosOpened?.Invoke(this, ids);
                    break;
                case "view":
                    var c = root.GetProperty("center");
                    AppSettings.MapView = (c[0].GetDouble(), c[1].GetDouble(), root.GetProperty("zoom").GetDouble());
                    break;
                case "fallback":
                    FallbackBar.IsOpen = true;
                    LogMap($"fallback {root.GetProperty("reason").GetString()}");
                    break;
                case "restored":
                    FallbackBar.IsOpen = false;
                    LogMap("restored online");
                    break;
                case "perf":
                    LogMap($"perf fps={root.GetProperty("fps").GetInt32()} ms={root.GetProperty("ms").GetInt32()}");
                    break;
            }
        }
        catch (Exception ex)
        {
            // 回调里抛异常会让 WinUI 直接结束进程（0xC000027B），兜住
            App.LogCrash("地图页消息", ex);
        }
    }

    /// <summary>
    /// 把带位置的照片发给页面：位置 + 拍摄时间做成的 key + 缩略图在缓存里的相对路径，
    /// 以及上次看的位置（页面每次停下都会报回来，所以重新发照片时地图不会跳走）。
    /// </summary>
    private async Task PushPhotosAsync()
    {
        var timeline = _vm.Timeline;
        var locations = await Task.Run(() => _vm.GetPhotoLocations());
        var thumbs = _vm.Thumbnails;
        string json = await Task.Run(() =>
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartArray("points");
                int n = 0;
                var paths = new Dictionary<long, string>();
                foreach (var (id, lat, lng, taken) in locations)
                {
                    int i = timeline.IndexOf(id);
                    if (i < 0) continue;   // 时间线快照里没有（刚删掉之类）
                    long seconds = Math.Max(0, (taken - s_epoch1900) / TimeSpan.TicksPerSecond);
                    w.WriteStartArray();
                    w.WriteNumberValue(Math.Round(lng, 6));
                    w.WriteNumberValue(Math.Round(lat, 6));
                    w.WriteNumberValue(seconds * KeyIdFactor + id);
                    w.WriteEndArray();
                    var full = thumbs.GetCachePath(timeline.GetThumbnailKey(i));
                    paths[id] = Path.GetRelativePath(thumbs.CacheDirectory, full).Replace('\\', '/');
                    n++;
                }
                w.WriteEndArray();
                w.WriteStartObject("thumbs");
                foreach (var (id, rel) in paths) w.WriteString(id.ToString(), rel);
                w.WriteEndObject();
                if (AppSettings.MapView is { } v)
                {
                    w.WriteStartObject("view");
                    w.WriteStartArray("center");
                    w.WriteNumberValue(v.Lng);
                    w.WriteNumberValue(v.Lat);
                    w.WriteEndArray();
                    w.WriteNumber("zoom", v.Zoom);
                    w.WriteEndObject();
                }
                w.WriteNumber("count", n);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        });

        int count;
        using (var doc = JsonDocument.Parse(json)) count = doc.RootElement.GetProperty("count").GetInt32();
        int total = timeline.Count;
        if (count == 0)
        {
            ShowMessage(L("图库中的照片均无位置信息"),
                L("拍照时未记录位置。iPhone 需在「设置 › 隐私与安全性 › 定位服务 › 相机」中选择「使用 App 期间」。"));
            return;
        }
        ShowOnly(Web);
        CountText.Text = L($"{total:N0} 项里有 {count:N0} 项带位置");
        _ = UpdateSuggestLinkAsync();
        _locations = locations.ToDictionary(l => l.Id, l => (l.Longitude, l.Latitude));
        await Web.CoreWebView2.ExecuteScriptAsync($"window.smartphoto.setPhotos({json})");
        if (_pendingFocus is { } id)
        {
            _pendingFocus = null;
            if (_locations.TryGetValue(id, out var at))
                await Web.CoreWebView2.ExecuteScriptAsync(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"window.smartphoto.focus({at.Lng},{at.Lat},{id})"));
        }
    }

    /// <summary>地图的诊断记录（LocalState\map.log）：退回简易地图的原因、拖动缩放的帧率。</summary>
    private void LogMap(string line)
    {
        try
        {
            File.AppendAllText(Path.Combine(_vm.DataDirectory, "map.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch { }
    }
}
