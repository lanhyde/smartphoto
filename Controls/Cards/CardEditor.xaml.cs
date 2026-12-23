using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core;
using SmartPhoto.Core.Cards;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Thumbnails;
using SmartPhoto.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;

namespace SmartPhoto.Controls.Cards;

/// <summary>
/// 贺卡编辑器（docs/design/greeting-cards.md 第 2 节）：左边模板（小图用选进来的照片渲染），中间预览（<see cref="CardRenderer"/>，
/// 和导出同一套），右边文字和「换照片」。预览里点照片框选中它，拖动平移、滚轮以鼠标为中心缩放、双击回到默认（铺满、对着人脸）。
/// 改动都记在 <see cref="CardDocument"/> 里，Ctrl+Z / Ctrl+Y 撤销重做；关掉时改过就问一下。
/// </summary>
public sealed partial class CardEditor : UserControl
{
    /// <summary>照片按这个大小解码（像素，长边）：明信片 300 dpi 最大的框 148 mm ≈ 1748 像素，留一点放大的余地。</summary>
    private const double DecodeBox = 2400;
    private const double PreviewMargin = 24, ThumbLong = 132, DragSlop = 3;
    private const int PickerMax = 240;

    private ThumbnailService? _thumbnails;
    private Func<long, EditRecipe?>? _recipeGetter;
    private Func<long, string?>? _liveResolver;
    private Func<long, IReadOnlyList<(double X, double Y, double Width, double Height)>>? _faces;
    private Func<IReadOnlyList<long>, Task<IReadOnlyList<DuplicateCandidate>>>? _lookup;
    private Func<IReadOnlyList<long>>? _pickerIds;

    private static IReadOnlyList<CardTemplate>? s_templates;
    private readonly Dictionary<string, CanvasBitmap?> _zodiac = [];

    private CardDocument? _doc;
    private CardLanguage _lang = CardLanguages.FromCulture(CultureInfo.CurrentUICulture.Name);
    private CancellationTokenSource? _cts;
    private readonly Dictionary<long, DuplicateCandidate> _info = [];
    private readonly Dictionary<long, CardPhotoImage> _images = [];
    private readonly HashSet<long> _failed = [];
    private readonly HashSet<long> _loading = [];
    private string? _selectedFrame;
    private string? _templateShown;
    private bool _syncing;
    private bool _asking;

    // 拖动
    private uint? _dragPointer;
    private Point _dragStart, _dragLast;
    private bool _dragMoved;
    private readonly DispatcherTimer _wheelIdle = new() { Interval = TimeSpan.FromMilliseconds(600) };

    // 换照片
    private CancellationTokenSource? _pickerCts;

    /// <summary>关掉了。</summary>
    public event EventHandler? Closed;

    public CardEditor()
    {
        InitializeComponent();
        _wheelIdle.Tick += (_, _) => { _wheelIdle.Stop(); _doc?.EndCoalescing(); };
        // 预览、模板列表不拿焦点：点了预览把焦点要回来，Esc、Ctrl+Z 才有用（输入框里打字时焦点在输入框，快捷键照样先到这里）
        Preview.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => { if (IsOpen) Focus(FocusState.Programmatic); }), handledEventsToo: true);
        InitializeAddressSide();
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    /// <param name="recipeGetter">读编辑配方（后台线程调用）。</param>
    /// <param name="liveResolver">实况视频路径（配方选了视频帧时用，后台线程调用）。</param>
    /// <param name="faces">一张照片上的人脸（和猫狗）框，0–1，转正后的原图坐标（后台线程调用）。</param>
    /// <param name="lookup">按 id 查照片（视频、删掉的不返回）。</param>
    /// <param name="pickerIds">「换照片」里列出来的照片（当前页面里最近的，新的在前）。</param>
    public void Initialize(ThumbnailService thumbnails, Func<long, EditRecipe?> recipeGetter, Func<long, string?> liveResolver,
        Func<long, IReadOnlyList<(double X, double Y, double Width, double Height)>> faces,
        Func<IReadOnlyList<long>, Task<IReadOnlyList<DuplicateCandidate>>> lookup, Func<IReadOnlyList<long>> pickerIds)
    {
        _thumbnails = thumbnails;
        _recipeGetter = recipeGetter;
        _liveResolver = liveResolver;
        _faces = faces;
        _lookup = lookup;
        _pickerIds = pickerIds;
    }

    // ---------------- 打开 / 关闭 ----------------

    /// <summary>用这几张照片（1–3 张，按给的顺序放进框）做贺卡。模板按季节和张数先挑一个。</summary>
    public void Open(IReadOnlyList<DuplicateCandidate> photos)
    {
        var templates = LoadTemplates();
        if (templates.Count == 0) return;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _info.Clear();
        _images.Clear();
        _failed.Clear();
        _loading.Clear();
        _selectedFrame = null;
        _templateShown = null;
        ResetStickers();
        foreach (var p in photos) _info[p.Id] = p;

        var ids = photos.Select(p => p.Id).ToList();
        _doc = new CardDocument(CardTemplates.PickFor(templates, Math.Max(1, ids.Count), DateTime.Today), ids);   // 空着打开（左侧栏）按一张挑
        _doc.Changed += Doc_Changed;

        Visibility = Visibility.Visible;
        ShowFront();
        BuildTemplateList(templates);
        SyncFromDocument();
        Focus(FocusState.Programmatic);

        var ct = _cts.Token;
        _ = LoadZodiacAsync(ct);
        foreach (var id in ids) _ = LoadPhotoAsync(id, ct);
    }

    /// <summary>关掉（改过的话先问一下）。</summary>
    public void RequestClose() => _ = ConfirmCloseAsync();

    /// <summary>改过还没存为图片 / 分享 / 打印（关窗口时也要问）。</summary>
    public bool IsDirty => IsOpen && _doc is { IsDirty: true };

    /// <summary>关掉（改过的话先问一下）；返回 true = 关掉了。</summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (!IsOpen) return true;
        if (_asking) return false;
        if (_doc is { IsDirty: true })
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ElementTheme.Dark,
                Title = L("尚未保存，是否关闭？"),
                Content = L("贺卡不会被保存，关闭后所做的修改将丢失。"),
                PrimaryButtonText = L("关闭"),
                CloseButtonText = L("继续编辑"),
                DefaultButton = ContentDialogButton.Close,
            };
            _asking = true;
            ContentDialogResult result;
            try { result = await dialog.ShowAsync(); }
            finally { _asking = false; }
            if (result != ContentDialogResult.Primary) return false;
        }
        Close();
        return true;
    }

    private void Close()
    {
        _cts?.Cancel();
        _cts = null;
        _pickerCts?.Cancel();
        PickerFlyout.Hide();
        if (_doc is not null) _doc.Changed -= Doc_Changed;
        _doc = null;
        _info.Clear();
        _images.Clear();   // 位图交给 GC：预览可能还在画最后一帧
        _failed.Clear();
        ResetStickers();
        TemplateList.Items.Clear();
        TextFields.Children.Clear();
        PickerGrid.Items.Clear();
        HideToast();
        Visibility = Visibility.Collapsed;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => RequestClose();

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e) => HandleKey(e);

    /// <summary>
    /// Esc、Ctrl+Z、Ctrl+Y。主窗口的根也转过来（「换照片」的面板关掉以后焦点可能不在编辑器里，见 MainWindow.Cards）；
    /// 问「要关掉吗」的对话框开着时不管。
    /// </summary>
    public void HandleKey(KeyRoutedEventArgs e)
    {
        if (!IsOpen || _doc is null || _asking || e.Handled || Addresses.IsBusy) return;
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case VirtualKey.Escape:
                e.Handled = true;
                RequestClose();
                break;
            // 宛名面：Esc、Ctrl+P（地址簿改了马上存，没有撤销）
            case VirtualKey.P when ctrl && _addressMode:
                e.Handled = true;
                _ = PrintAsync();
                break;
            case not VirtualKey.Escape when _addressMode:
                break;
            // 输入框里的 Ctrl+Z 也走贺卡的撤销（打字已经合成一步一步了），不然输入框自己的撤销和贺卡的对不上
            case VirtualKey.Z when ctrl && !shift:
                e.Handled = true;
                _doc.Undo();
                break;
            case VirtualKey.S when ctrl:
                e.Handled = true;
                _ = SaveAsync();
                break;
            // 删掉选中的贴纸（在输入框里打字时不算）
            case VirtualKey.Delete or VirtualKey.Back when _selectedSticker is not null
                && FocusManager.GetFocusedElement(XamlRoot) is not TextBox:
                e.Handled = DeleteSelectedSticker();
                break;
            case VirtualKey.P when ctrl:
                e.Handled = true;
                _ = PrintAsync();
                break;
            case VirtualKey.Y when ctrl:
            case VirtualKey.Z when ctrl && shift:
                e.Handled = true;
                _doc.Redo();
                break;
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => _doc?.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => _doc?.Redo();

    // ---------------- 模板 ----------------

    private static IReadOnlyList<CardTemplate> LoadTemplates()
    {
        if (s_templates is not null) return s_templates;
        var list = new List<CardTemplate>();
        var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "cards");
        try
        {
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try { list.Add(CardTemplates.Parse(File.ReadAllText(file), Path.GetFileName(file))); }
                catch (Exception ex) { App.LogCrash($"贺卡模板读不出来：{Path.GetFileName(file)}", ex); }
            }
        }
        catch (Exception ex) { App.LogCrash("贺卡模板的文件夹读不出来", ex); }
        // 年賀状在前，其余按 id
        string[] order = ["newyear-wa", "newyear-simple", "birthday", "thanks"];
        int Rank(CardTemplate t) { int i = Array.IndexOf(order, t.Id); return i < 0 ? order.Length : i; }
        return s_templates = list.OrderBy(Rank).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
    }

    private void BuildTemplateList(IReadOnlyList<CardTemplate> templates)
    {
        TemplateList.Items.Clear();
        foreach (var t in templates)
        {
            var image = new Image { Stretch = Stretch.Uniform, Height = ThumbLong, HorizontalAlignment = HorizontalAlignment.Center };
            var panel = new StackPanel { Spacing = 6, Padding = new Thickness(4, 8, 4, 8) };
            panel.Children.Add(image);
            panel.Children.Add(new TextBlock
            {
                Text = t.Name.Pick(_lang), FontSize = 12, TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            });
            TemplateList.Items.Add(new ListViewItem { Content = panel, Tag = t, IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        }
        RenderTemplateThumbnails();
    }

    /// <summary>每个模板用现在的照片和文字渲染一张小图（照片解码好了以后再画一次）。</summary>
    private void RenderTemplateThumbnails()
    {
        if (_doc is null) return;
        var device = CanvasDevice.GetSharedDevice();
        float dpi = (float)(96 * (XamlRoot?.RasterizationScale ?? 1.0));
        foreach (var item in TemplateList.Items.OfType<ListViewItem>())
        {
            if (item.Tag is not CardTemplate t || item.Content is not StackPanel { Children: [Image image, ..] }) continue;
            double s = ThumbLong / Math.Max(t.WidthMm, t.HeightMm);
            float w = (float)(t.WidthMm * s), h = (float)(t.HeightMm * s);
            var doc = new CardDocument(t, _doc.State.Photos, _doc.Year);
            foreach (var box in t.Texts)
                if (_doc.State.Texts.TryGetValue(box.Id, out var text)) doc.SetText(box.Id, text, _lang, coalesce: false);
            try
            {
                var source = new CanvasImageSource(device, w, h, dpi);
                using (var ds = source.CreateDrawingSession(Colors.Transparent))
                    CardRenderer.Draw(ds, doc, _lang, PhotoFor, Zodiac, CardRenderer.Fit(t, new Rect(0, 0, w, h)),
                        new CardDrawOptions(FailedPhotos: _failed));
                image.Source = source;
                image.Width = w;
            }
            catch (Exception ex) when (CanvasDevice.GetSharedDevice().IsDeviceLost(ex.HResult)) { }
        }
    }

    private void TemplateList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _doc is null || TemplateList.SelectedItem is not ListViewItem { Tag: CardTemplate t }) return;
        _doc.SetTemplate(t);
    }

    // ---------------- 文档变了 ----------------

    private void Doc_Changed(object? sender, EventArgs e) => SyncFromDocument();

    /// <summary>按文档刷新界面：模板列表的选中项、文字框（换了模板就重建）、按钮、预览。</summary>
    private void SyncFromDocument()
    {
        if (_doc is null) return;
        UpdateStickerUi();
        _syncing = true;
        try
        {
            var t = _doc.Template;
            var item = TemplateList.Items.OfType<ListViewItem>().FirstOrDefault(i => (i.Tag as CardTemplate)?.Id == t.Id);
            if (!ReferenceEquals(TemplateList.SelectedItem, item)) TemplateList.SelectedItem = item;
            if (_templateShown != t.Id)
            {
                _templateShown = t.Id;
                BuildTextFields(t);
                if (_selectedFrame is not null && t.Photos.All(f => f.Id != _selectedFrame)) _selectedFrame = null;
            }
            foreach (var row in TextFields.Children.OfType<StackPanel>())
            {
                if (row.Tag is not CardTextBox box || row.Children is not [_, TextBox input, TextBlock warning]) continue;
                var text = _doc.TextFor(box.Id, _lang);
                // 输入框里换行是 CR，文档里是 LF：比较时统一一下，不然每打一个字都被改写、光标跳到开头
                if (Lines(input.Text) != text)
                {
                    input.Text = text;
                    input.SelectionStart = input.Text.Length;   // 撤销以后光标放到最后
                }
                warning.Visibility = Fits(box, text) ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        finally { _syncing = false; }
        UndoButton.IsEnabled = _doc.CanUndo;
        RedoButton.IsEnabled = _doc.CanRedo;
        UpdateFrameActions();
        Preview.Invalidate();
    }

    private void BuildTextFields(CardTemplate t)
    {
        TextFields.Children.Clear();
        foreach (var box in t.Texts)
        {
            var input = new TextBox
            {
                Header = box.Label.Pick(_lang), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                PlaceholderText = box.Id == "signature" ? (_lang == CardLanguage.Zh ? L("您的名字") : L("您的名字")) : "",
            };
            var warning = new TextBlock
            {
                Text = L("文字过长，缩至最小字号仍无法容纳"), FontSize = 12, Visibility = Visibility.Collapsed,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 153, 153)), Margin = new Thickness(0, 4, 0, 0),
            };
            var id = box.Id;
            input.TextChanged += (_, _) => { if (!_syncing) _doc?.SetText(id, Lines(input.Text), _lang); };
            input.LostFocus += (_, _) => _doc?.EndCoalescing();
            var row = new StackPanel { Tag = box };
            row.Children.Add(new Border());   // 占位：行的结构固定成 [_, 输入框, 提示]
            row.Children.Add(input);
            row.Children.Add(warning);
            TextFields.Children.Add(row);
        }
    }

    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private bool Fits(CardTextBox box, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        try
        {
            using var layout = CardRenderer.LayoutText(CanvasDevice.GetSharedDevice(), box, text, out bool fits);
            return fits;
        }
        catch (Exception) { return true; }
    }

    // ---------------- 照片和生肖图 ----------------

    private CardPhotoImage? PhotoFor(long id) => _images.GetValueOrDefault(id);

    private CanvasBitmap? Zodiac(string style, string name) => _zodiac.GetValueOrDefault(style + "/" + name);

    private async Task LoadZodiacAsync(CancellationToken ct)
    {
        if (_doc is null) return;
        var name = CardZodiac.NameOf(_doc.Year);
        var device = CanvasDevice.GetSharedDevice();
        foreach (var style in new[] { "ink", "papercut" })
        {
            var key = style + "/" + name;
            if (_zodiac.ContainsKey(key)) continue;
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "cards", "zodiac", style, name + ".png");
            try { _zodiac[key] = File.Exists(path) ? await CanvasBitmap.LoadAsync(device, path) : null; }
            catch (Exception ex) { App.LogCrash($"生肖图读不出来：{key}", ex); _zodiac[key] = null; }
        }
        if (ct.IsCancellationRequested) return;
        Preview.Invalidate();
        RenderTemplateThumbnails();
    }

    /// <summary>按编辑配方解码一张照片（和大图一样），转成 Win2D 位图；人脸的中心是默认位置的焦点（配方改过裁剪 / 旋转时不用，坐标对不上）。</summary>
    private async Task LoadPhotoAsync(long id, CancellationToken ct)
    {
        if (_images.ContainsKey(id) || !_loading.Add(id) || !_info.TryGetValue(id, out var info)) return;
        try
        {
            var recipeGetter = _recipeGetter;
            var facesGetter = _faces;
            var recipe = await Task.Run(() => recipeGetter?.Invoke(id), ct);
            var (bmp, _, _) = await PhotoDecode.ToFitAsync(info.FullPath, recipe, () => _liveResolver?.Invoke(id),
                DecodeBox, DecodeBox, PhotoDecode.ScreenMaxPixels, ct);
            (double X, double Y)? focus = null;
            if (recipe is null || (recipe.Geometry.IsIdentity && !recipe.UsesLiveVideo))
            {
                var faces = await Task.Run(() => facesGetter?.Invoke(id) ?? [], ct);
                focus = CardLayout.FaceFocus(faces);
            }
            using (bmp)
            {
                if (ct.IsCancellationRequested) return;
                var canvas = CanvasBitmap.CreateFromSoftwareBitmap(CanvasDevice.GetSharedDevice(), bmp);
                _images[id] = new CardPhotoImage(canvas, focus);
            }
            _failed.Remove(id);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            App.LogCrash("贺卡：照片读不出来", ex);
            _failed.Add(id);
        }
        finally { _loading.Remove(id); }
        if (ct.IsCancellationRequested) return;
        UpdateFrameActions();
        Preview.Invalidate();
        RenderTemplateThumbnails();
    }

    // ---------------- 预览 ----------------

    private Matrix3x2 PreviewTransform()
    {
        var t = _doc!.Template;
        double w = Math.Max(1, Preview.ActualWidth - 2 * PreviewMargin), h = Math.Max(1, Preview.ActualHeight - 2 * PreviewMargin);
        return CardRenderer.Fit(t, new Rect(PreviewMargin, PreviewMargin, w, h));
    }

    private void Preview_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_doc is null) return;
        if (_addressMode) { DrawAddressPreview(args.DrawingSession); return; }
        var m = PreviewTransform();
        var t = _doc.Template;
        // 纸下面一圈淡淡的影子
        var tl = Vector2.Transform(Vector2.Zero, m);
        var br = Vector2.Transform(new Vector2((float)t.WidthMm, (float)t.HeightMm), m);
        for (int i = 1; i <= 4; i++)
            args.DrawingSession.FillRoundedRectangle(tl.X - i * 1.5f, tl.Y - i * 1.5f + 3, br.X - tl.X + i * 3, br.Y - tl.Y + i * 3, i * 2, i * 2,
                Windows.UI.Color.FromArgb(18, 0, 0, 0));
        CardRenderer.Draw(args.DrawingSession, _doc, _lang, PhotoFor, Zodiac, m, new CardDrawOptions(
            EmptyFrameText: L("点击此处选择照片"), FailedFrameText: L("无法读取，请更换一张"), FailedPhotos: _failed,
            SelectedFrameId: _selectedFrame, SelectionColor: Windows.UI.Color.FromArgb(255, 76, 194, 255),
            SelectedStickerId: _selectedSticker), StickerImage);
    }

    /// <summary>预览上的一点（DIP）→ 纸上的毫米。</summary>
    private Vector2 ToMm(Point p)
    {
        Matrix3x2.Invert(PreviewTransform(), out var inv);
        return Vector2.Transform(new Vector2((float)p.X, (float)p.Y), inv);
    }

    private float PreviewScale() => PreviewTransform().M11;

    /// <summary>这一点上的照片框（后画的在上面，所以倒着找）。</summary>
    private CardPhotoFrame? FrameAt(Vector2 mm)
    {
        if (_doc is null) return null;
        for (int i = _doc.Template.Photos.Count - 1; i >= 0; i--)
        {
            var f = _doc.Template.Photos[i];
            if (mm.X >= f.Rect.X && mm.X <= f.Rect.Right && mm.Y >= f.Rect.Y && mm.Y <= f.Rect.Bottom) return f;
        }
        return null;
    }

    /// <summary>框里放照片的那块（去掉白边），毫米。</summary>
    private static Rect Inner(CardPhotoFrame f) =>
        new(f.Rect.X + f.BorderMm, f.Rect.Y + f.BorderMm, Math.Max(0.1, f.Rect.Width - 2 * f.BorderMm), Math.Max(0.1, f.Rect.Height - 2 * f.BorderMm));

    /// <summary>框里现在的照片、位图和实际位置（没调过就是默认位置）；空框、还没解码好、读不出来的返回 null。</summary>
    private (CardFramePhoto Photo, CardPhotoImage Image, CardPlacement Placement, Rect Inner)? FrameState(CardPhotoFrame f)
    {
        if (_doc?.PhotoIn(f.Id) is not { } fp || _failed.Contains(fp.PhotoId) || PhotoFor(fp.PhotoId) is not { } image) return null;
        var inner = Inner(f);
        var size = image.Bitmap.Size;
        var placement = CardLayout.Clamp(fp.Placement ?? CardLayout.Default(size.Width, size.Height, inner.Width, inner.Height, image.Focus),
            size.Width, size.Height, inner.Width, inner.Height);
        return (fp, image, placement, inner);
    }

    private void Select(string? frameId)
    {
        if (frameId is not null && _selectedSticker is not null) SelectSticker(null);
        if (_selectedFrame == frameId) return;
        _selectedFrame = frameId;
        UpdateFrameActions();
        Preview.Invalidate();
    }

    private void UpdateFrameActions()
    {
        var f = _selectedFrame is null ? null : _doc?.Template.Photos.FirstOrDefault(x => x.Id == _selectedFrame);
        FrameActions.Visibility = f is null ? Visibility.Collapsed : Visibility.Visible;
        ResetButton.IsEnabled = f is not null && _doc?.PhotoIn(f.Id)?.Placement is not null;
    }

    private void Preview_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_doc is null || _addressMode) return;
        var pt = e.GetCurrentPoint(Preview);
        if (!pt.Properties.IsLeftButtonPressed) return;
        if (StickerPointerPressed(e, pt.Position)) return;
        var frame = FrameAt(ToMm(pt.Position));
        Select(frame?.Id);
        if (frame is null) return;
        e.Handled = true;
        if (FrameState(frame) is null)
        {
            // 空框 / 读不出来：直接选照片
            // 「换照片」按钮刚显示出来还没排版：弹在鼠标这里
            if (_doc.PhotoIn(frame.Id) is null || _failed.Contains(_doc.PhotoIn(frame.Id)!.PhotoId))
                PickerFlyout.ShowAt(Preview, new FlyoutShowOptions { Position = pt.Position, Placement = FlyoutPlacementMode.Auto });
            return;
        }
        if (Preview.CapturePointer(e.Pointer))
        {
            _dragPointer = e.Pointer.PointerId;
            _dragStart = _dragLast = pt.Position;
            _dragMoved = false;
        }
    }

    private void Preview_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer != e.Pointer.PointerId || _doc is null) return;
        var p = e.GetCurrentPoint(Preview).Position;
        if (StickerPointerMoved(p)) { e.Handled = true; return; }
        if (_selectedFrame is null) return;
        if (!_dragMoved && Math.Abs(p.X - _dragStart.X) < DragSlop && Math.Abs(p.Y - _dragStart.Y) < DragSlop) return;
        _dragMoved = true;
        var frame = _doc.Template.Photos.FirstOrDefault(f => f.Id == _selectedFrame);
        if (frame is null || FrameState(frame) is not { } s) return;
        float scale = PreviewScale();
        double dx = (p.X - _dragLast.X) / scale, dy = (p.Y - _dragLast.Y) / scale;
        _dragLast = p;
        var size = s.Image.Bitmap.Size;
        var next = CardLayout.Pan(s.Placement, dx, dy, size.Width, size.Height, s.Inner.Width, s.Inner.Height);
        if (next != s.Placement) _doc.SetPlacement(frame.Id, next);
        e.Handled = true;
    }

    private void Preview_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer != e.Pointer.PointerId) return;
        _dragPointer = null;
        Preview.ReleasePointerCaptures();
        StickerPointerReleased();
        _doc?.EndCoalescing();
    }

    private void Preview_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_doc is null || _addressMode) return;
        var pt = e.GetCurrentPoint(Preview);
        var mm = ToMm(pt.Position);
        if (StickerWheel(e, mm, pt.Properties.MouseWheelDelta)) return;
        var frame = FrameAt(mm);
        if (frame is null || FrameState(frame) is not { } s) return;
        e.Handled = true;
        Select(frame.Id);
        double factor = Math.Pow(1.0015, pt.Properties.MouseWheelDelta);
        double ax = Math.Clamp((mm.X - s.Inner.X) / s.Inner.Width, 0, 1), ay = Math.Clamp((mm.Y - s.Inner.Y) / s.Inner.Height, 0, 1);
        var size = s.Image.Bitmap.Size;
        var next = CardLayout.ZoomAt(s.Placement, factor, ax, ay, size.Width, size.Height, s.Inner.Width, s.Inner.Height);
        if (next != s.Placement) _doc.SetPlacement(frame.Id, next);
        // 滚一阵算一步撤销
        _wheelIdle.Stop();
        _wheelIdle.Start();
    }

    private void Preview_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_doc is null || _addressMode) return;
        var mm = ToMm(e.GetPosition(Preview));
        if (StickerAt(mm) is not null) { e.Handled = true; return; }
        var frame = FrameAt(mm);
        if (frame is null) return;
        e.Handled = true;
        _doc.ResetPlacement(frame.Id);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedFrame is not null) _doc?.ResetPlacement(_selectedFrame);
    }

    // ---------------- 换照片 ----------------

    private async void PickerFlyout_Opening(object sender, object e)
    {
        _pickerCts?.Cancel();
        _pickerCts = new CancellationTokenSource();
        var ct = _pickerCts.Token;
        PickerGrid.Items.Clear();
        PickerTitle.Text = _pickerForSticker ? L("选择一张照片，从中提取贴纸") : L("选择一张照片放入此框");
        if (_doc is null || _lookup is null) return;
        // 已经选进来的在前，然后是当前页面里最近的照片
        var ids = _doc.State.Photos.Concat(_pickerIds?.Invoke() ?? []).Distinct().Take(PickerMax).ToList();
        IReadOnlyList<DuplicateCandidate> photos;
        try { photos = await _lookup(ids); }
        catch (Exception ex) { App.LogCrash("贺卡：换照片的列表读不出来", ex); return; }
        if (ct.IsCancellationRequested) return;
        var current = _pickerForSticker || _selectedFrame is null ? null : _doc.PhotoIn(_selectedFrame)?.PhotoId;
        var chosen = _doc.State.Photos.ToHashSet();
        var tiles = new List<(Image Image, DuplicateCandidate Photo)>();
        foreach (var p in photos)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            var tile = new Grid { Width = 96, Height = 96, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 40, 40, 40)) };
            tile.Children.Add(image);
            if (chosen.Contains(p.Id))
            {
                // 已经在贺卡里的：角上一个小勾（这一格的是蓝框）
                tile.Children.Add(new Border
                {
                    Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Margin = new Thickness(4),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 76, 194, 255)),
                    Child = new FontIcon { Glyph = "", FontSize = 11, Foreground = new SolidColorBrush(Colors.Black) },
                });
            }
            if (p.Id == current)
                tile.Children.Add(new Border { BorderThickness = new Thickness(3), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 76, 194, 255)) });
            PickerGrid.Items.Add(new GridViewItem { Content = tile, Tag = p, IsTabStop = false });
            tiles.Add((image, p));
        }
        // 缩略图一张一张读（缩略图服务自己排队；关掉就停）
        foreach (var (image, p) in tiles)
        {
            if (ct.IsCancellationRequested) return;
            var bmp = await LoadThumbnailAsync(p.ThumbnailKey, ct);
            if (bmp is not null && !ct.IsCancellationRequested) image.Source = bmp;
        }
    }

    private void PickerFlyout_Closed(object sender, object e)
    {
        _pickerCts?.Cancel();
        _pickerCts = null;
        _pickerForSticker = false;
    }

    private void PickerGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        var p = (e.ClickedItem as GridViewItem)?.Tag as DuplicateCandidate
            ?? PickerGrid.Items.OfType<GridViewItem>().FirstOrDefault(i => ReferenceEquals(i.Content, e.ClickedItem))?.Tag as DuplicateCandidate;
        bool forSticker = _pickerForSticker;
        PickerFlyout.Hide();
        if (forSticker)
        {
            if (p is not null) _ = PickStickerFromAsync(p);
            return;
        }
        if (p is null || _doc is null || _selectedFrame is null) return;
        _info[p.Id] = p;
        _doc.ReplacePhoto(_selectedFrame, p.Id);
        if (_cts is { } cts) _ = LoadPhotoAsync(p.Id, cts.Token);
        Focus(FocusState.Programmatic);
    }

    private async Task<BitmapImage?> LoadThumbnailAsync(ThumbnailKey key, CancellationToken ct)
    {
        if (_thumbnails is null) return null;
        try
        {
            var path = await _thumbnails.RequestAsync(key, ct);
            if (path is null || ct.IsCancellationRequested) return null;
            var bytes = await File.ReadAllBytesAsync(path, ct);
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bmp = new BitmapImage { DecodePixelWidth = 192 };
            await bmp.SetSourceAsync(stream);
            return bmp;
        }
        catch (Exception) { return null; }
    }

    // ---------------- 窗口很小 ----------------

    /// <summary>窄的时候文字栏收到预览下面（式样书第 7 节），模板列表变窄。</summary>
    private void Body_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _bodySize = e.NewSize;
        ApplyBodyLayout();
    }

    private Size _bodySize;

    private void ApplyBodyLayout()
    {
        bool narrow = _bodySize.Width < 940;
        PanelColumn.Width = new GridLength(narrow ? 0 : _addressMode ? 360 : 320);
        foreach (var p in new FrameworkElement[] { Panel, Addresses })
        {
            Grid.SetColumn(p, narrow ? 1 : 2);
            Grid.SetRow(p, narrow ? 1 : 0);
            Grid.SetRowSpan(p, narrow ? 1 : 2);
            p.MaxHeight = narrow ? Math.Max(_addressMode ? 280 : 160, _bodySize.Height * (_addressMode ? 0.5 : 0.4)) : double.PositiveInfinity;
        }
        TemplateColumn.Width = new GridLength(_addressMode ? 0 : _bodySize.Width < 700 ? 120 : 176);
    }
}
