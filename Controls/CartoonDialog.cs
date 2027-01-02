using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Cartoon;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Imaging;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Controls;

/// <summary>
/// 「卡通化」对话框（docs/design/cartoon-generative.md 第 3 节）。没有模型时是下载的画面，先说显卡行不行；
/// 有模型时选风格，点「生成」才画，结果排在下面（最多 6 张），选一张保存。关掉对话框 = 取消生成；下载不受影响。
/// </summary>
internal static class CartoonDialog
{
    private const double PreviewWidth = 600, ThumbSize = 64;
    private const int MaxPictures = 6;

    /// <returns>存好的新照片；取消时 null。读图、保存失败时抛异常。</returns>
    public static async Task<(string Path, EditExporter.Result Result)?> ShowAsync(XamlRoot root, string path, EditRecipe? recipe,
        Func<string?> liveVideo, ExifOverrides? overrides)
    {
        var models = CartoonModelInstaller.Instance;
        models.Refresh();
        if (!models.Installed && !await ShowDownloadAsync(root, models)) return null;
        return await new Session(root, path, recipe, liveVideo, overrides).ShowAsync();
    }

    private static ContentDialog NewDialog(XamlRoot root, UIElement content, string primary)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = MainWindow.CurrentTheme(root),
            Title = L("卡通化"),
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = primary,
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;
        return dialog;
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };

    // ---------------- 下载模型 ----------------

    /// <returns>模型下载好了，可以接着生成。</returns>
    private static async Task<bool> ShowDownloadAsync(XamlRoot root, CartoonModelInstaller models)
    {
        var gpuText = new TextBlock { Text = L("正在检查显卡…"), TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var bar = new ProgressBar { Maximum = 100, Visibility = Visibility.Collapsed };
        var content = new StackPanel { Spacing = 12, Width = 440 };
        content.Children.Add(new TextBlock { Text = L("使用 AI 将照片重新绘制为动漫、3D 或素描形象。计算在本机进行，照片不会上传。"), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(gpuText);
        content.Children.Add(status);
        content.Children.Add(bar);
        var dialog = NewDialog(root, content, L($"下载（{CartoonModelInstaller.SizeText}）"));
        bool usable = false, ready = false;
        string? error = null;

        void Update()
        {
            dialog.IsPrimaryButtonEnabled = usable && !models.Busy;
            dialog.CloseButtonText = models.Busy || !usable ? L("关闭") : L("取消");
            bar.Visibility = models.Busy ? Visibility.Visible : Visibility.Collapsed;
            bar.Value = models.Progress;
            status.Visibility = usable ? Visibility.Visible : Visibility.Collapsed;
            status.Text = models.Busy ? models.Text + "\n" + L("关闭此窗口后仍会继续下载。可在「设置 › 搜索」中取消。")
                : error is not null ? error
                : L($"需要先下载模型（{CartoonModelInstaller.SizeText}，只需下载一次）。")
                    + (CartoonModelInstaller.FreeBytes() is { } free ? L($"磁盘剩余 {CartoonModelInstaller.Gigabytes(free)}。") : "");
        }

        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (models.Installed) { ready = true; dialog.Hide(); }
            else Update();
        }

        dialog.Opened += async (_, _) =>
        {
            var gpu = await CartoonService.CheckGpuAsync();
            usable = gpu.Support == CartoonSupport.Ok;
            gpuText.Text = CartoonModelInstaller.Describe(gpu);
            if (!usable) dialog.PrimaryButtonText = "";   // 用不了就不让人下载
            Update();
        };
        dialog.PrimaryButtonClick += async (_, e) =>
        {
            e.Cancel = true;   // 对话框开着显示进度，下完自己进到下一步
            error = null;
            error = await models.DownloadAsync(announceFailure: true);
            if (!models.Installed) Update();
        };
        models.PropertyChanged += Changed;
        try { await dialog.ShowAsync(); }
        finally { models.PropertyChanged -= Changed; }
        return ready;
    }

    // ---------------- 生成 ----------------

    private sealed class Session
    {
        private readonly string _path;
        private readonly EditRecipe? _recipe;
        private readonly Func<string?> _liveVideo;
        private readonly ExifOverrides? _overrides;

        private readonly ContentDialog _dialog;
        private readonly RadioButtons _styles = new() { MaxColumns = 3 };
        private readonly Image _original = new() { Stretch = Stretch.Uniform };
        private readonly Grid _pictures = new();   // 每张结果一个 Image，只切换显示：把用过的 SoftwareBitmapSource 换下来再换回去，应用会崩
        private readonly ProgressRing _ring = new() { IsActive = true, Width = 36, Height = 36 };
        private readonly StackPanel _thumbs = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        private readonly Button _generate = new() { Content = L("生成"), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _size = Note("");
        private readonly ProgressBar _bar = new() { Maximum = 1, Visibility = Visibility.Collapsed };
        private readonly TextBlock _status = Note("");

        private readonly CancellationTokenSource _cts = new();
        private readonly List<(CartoonPicture Picture, Image View, ToggleButton Thumb)> _results = [];
        private CartoonSource? _source;
        private CancellationTokenSource? _generateCts;
        private Task? _generating;
        private Task<(string, EditExporter.Result)>? _saving;
        private Exception? _loadError;

        public Session(XamlRoot root, string path, EditRecipe? recipe, Func<string?> liveVideo, ExifOverrides? overrides)
        {
            (_path, _recipe, _liveVideo, _overrides) = (path, recipe, liveVideo, overrides);
            AutomationProperties.SetName(_styles, L("风格"));
            foreach (var s in CartoonPlanner.Styles) _styles.Items.Add(NameOf(s));
            _styles.SelectedIndex = 0;
            AutomationProperties.SetName(_original, L("原图"));
            _ring.HorizontalAlignment = HorizontalAlignment.Center;
            _ring.VerticalAlignment = VerticalAlignment.Center;
            _status.Visibility = Visibility.Collapsed;

            var stage = new Grid
            {
                // 窗口不高时预览矮一些，下面的说明不用滚动就能看到（470 是其他东西的高度）
                Width = PreviewWidth, Height = Math.Clamp(root.Size.Height - 470, 200, 400), CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 128, 128, 128)),
            };
            stage.Children.Add(_original);
            stage.Children.Add(_pictures);
            stage.Children.Add(_ring);
            // 按住看原图
            stage.PointerPressed += (_, e) => { if (stage.CapturePointer(e.Pointer)) _pictures.Opacity = 0; };
            stage.PointerReleased += (_, e) => stage.ReleasePointerCapture(e.Pointer);
            stage.PointerCaptureLost += (_, _) => _pictures.Opacity = 1;

            var row = new Grid { ColumnSpacing = 12, MinHeight = ThumbSize + 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_generate, 1);
            row.Children.Add(_thumbs);
            row.Children.Add(_generate);

            var content = new StackPanel { Spacing = 12, Width = PreviewWidth };
            content.Children.Add(_styles);
            content.Children.Add(stage);
            content.Children.Add(row);
            content.Children.Add(_bar);
            content.Children.Add(_status);
            content.Children.Add(_size);
            content.Children.Add(Note(L("AI 会重新绘制整个画面，人物的长相、年龄、颜色和细节可能与原图不同，每次生成的结果也不同。结果将保存为新照片，原图不会被修改。")));

            _dialog = NewDialog(root, content, L("保存"));
            _dialog.Opened += (_, _) => _ = LoadAsync();
            _dialog.PrimaryButtonClick += (sender, e) =>
            {
                e.Cancel = true;   // 对话框开着显示进度，做完自己关
                _ = SaveAsync();
            };
            _generate.Click += (_, _) =>
            {
                if (_generateCts is { } running) running.Cancel();
                else _ = _generating = GenerateAsync();
            };
            Update();
        }

        public async Task<(string Path, EditExporter.Result Result)?> ShowAsync()
        {
            await _dialog.ShowAsync();
            _cts.Cancel();
            if (_generating is { } g) await g;   // 等程序真的结束、临时文件删掉
            if (_loadError is { } error) throw new InvalidOperationException(error.Message, error);
            if (_saving is null) return null;
            // 已经在存文件、刚好存完的照样算存好了
            try { return await _saving; }
            catch (OperationCanceledException) { return null; }
        }

        private static string NameOf(CartoonStyle style) => style switch { CartoonStyle.Anime => L("动漫"), CartoonStyle.ThreeD => "3D", _ => L("素描") };

        private CartoonPicture? Selected => _results.FirstOrDefault(r => r.Thumb.IsChecked == true).Picture;

        private void Say(string text)
        {
            _status.Text = text;
            _status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Update()
        {
            bool generating = _generateCts is not null, saving = _saving is not null;
            _styles.IsEnabled = _source is not null && !generating && !saving;
            _generate.IsEnabled = _source is not null && !saving;
            _generate.Content = generating ? L("停止") : _results.Count > 0 ? L("重新生成") : L("生成");
            _dialog.IsPrimaryButtonEnabled = Selected is not null && !generating && !saving;
            _bar.Visibility = generating || saving ? Visibility.Visible : Visibility.Collapsed;
            _size.Visibility = generating || saving ? Visibility.Collapsed : Visibility.Visible;   // 让出位置，画面不跳
            foreach (var (_, view, thumb) in _results)
            {
                view.Visibility = thumb.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
                thumb.IsEnabled = !saving;
            }
        }

        private async Task LoadAsync()
        {
            try
            {
                var source = await CartoonService.LoadAsync(_path, _recipe, _liveVideo, _cts.Token);
                _ring.IsActive = false;
                if (source is null) { Say(L("此照片过于狭长，无法卡通化。请先裁剪，长边不超过短边的 2.5 倍。")); return; }
                _original.Source = await ViewAsync(source.Preview);
                if (_cts.IsCancellationRequested) return;
                _source = source;
                _size.Text = L($"结果：{source.ResultWidth} × {source.ResultHeight} 像素。按住预览可查看原图。");
                Update();
                _generate.Focus(FocusState.Programmatic);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _loadError = ex;
                _dialog.Hide();
            }
        }

        /// <summary>不抛异常。</summary>
        private async Task GenerateAsync()
        {
            if (_source is not { } source || _styles.SelectedIndex < 0) return;
            var style = CartoonPlanner.Styles[_styles.SelectedIndex];
            using var cts = _generateCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _bar.Value = 0;
            Say(L("正在准备…"));
            Update();
            // 停止以后还可能收到一两次
            var progress = new Progress<(double Fraction, double SecondsLeft)>(p =>
            {
                if (!ReferenceEquals(_generateCts, cts) || cts.IsCancellationRequested) return;
                _bar.Value = p.Fraction;
                Say(L($"正在生成，大约还需 {Math.Max(1, (int)Math.Ceiling(p.SecondsLeft))} 秒…"));
            });
            string message = "";
            try
            {
                var picture = await CartoonService.GenerateAsync(source, style, progress, cts.Token);
                if (!_cts.IsCancellationRequested) await AddAsync(picture);
            }
            catch (OperationCanceledException) { }
            catch (CartoonFailedException ex) { message = ex.Message; }
            catch (Exception ex)
            {
                App.LogCrash("卡通化：生成", ex);
                message = L($"卡通化失败：{ex.Message}");
            }
            _generateCts = null;
            Say(message);
            Update();
        }

        private async Task AddAsync(CartoonPicture picture)
        {
            var view = new Image { Stretch = Stretch.Uniform, Source = await ViewAsync(picture.Preview) };
            AutomationProperties.SetName(view, L("卡通化"));
            // 选中的有强调色的边
            var thumb = new ToggleButton
            {
                MinWidth = 0, MinHeight = 0, Padding = new Thickness(3),
                Content = new Image { Width = ThumbSize, Height = ThumbSize, Stretch = Stretch.Uniform, Source = await ViewAsync(picture.Preview) },
            };
            if (_results.Count == MaxPictures)
            {
                _pictures.Children.Remove(_results[0].View);
                _thumbs.Children.Remove(_results[0].Thumb);
                _results.RemoveAt(0);
            }
            AutomationProperties.SetName(thumb, NameOf(picture.Style));
            _results.Add((picture, view, thumb));
            _pictures.Children.Add(view);
            _thumbs.Children.Add(thumb);
            thumb.Click += (_, _) => Select(thumb);
            Select(thumb);
        }

        private void Select(ToggleButton thumb)
        {
            foreach (var r in _results) r.Thumb.IsChecked = ReferenceEquals(r.Thumb, thumb);
            Update();
        }

        private async Task SaveAsync()
        {
            if (_source is not { } source || Selected is not { } picture || _saving is not null || _generateCts is not null) return;
            _bar.Value = 0;
            var progress = new Progress<double>(p =>
            {
                if (_cts.IsCancellationRequested) return;
                _bar.Value = p;
                Say(p < 1 ? L($"正在放大… {(int)(p * 100)}%") : L("正在保存…"));
            });
            _saving = CartoonService.SaveAsync(source, picture, _path, _overrides, progress, _cts.Token);
            Update();
            try { await _saving; }
            catch (Exception) { }   // ShowAsync 里等它的时候再处理
            _dialog.Hide();
        }

        private static async Task<SoftwareBitmapSource> ViewAsync(BgraImage img)
        {
            using var bmp = RetouchService.ToBitmap(img);
            var s = new SoftwareBitmapSource();
            await s.SetBitmapAsync(bmp);
            return s;
        }
    }
}
