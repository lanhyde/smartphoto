using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Metadata;
using SmartPhoto.Core.Upscaling;
using SmartPhoto.Imaging;

namespace SmartPhoto.Controls;

/// <summary>
/// 「放大照片」对话框（docs/design/upscale.md 第 2 节）：选倍数，同一小块的普通放大和 AI 放大并排看，
/// 点缩略图换位置；「放大并保存」以后显示进度，做完自己关掉。关掉对话框 = 取消。
/// </summary>
internal static class UpscaleDialog
{
    private const double PreviewSize = 288, ThumbW = 240, ThumbH = 170;

    /// <param name="center">预览一开始看哪里（0–1）；null = 画面中央。</param>
    /// <returns>存好的新照片；取消时 null。放大、保存失败时抛异常。</returns>
    public static async Task<(string Path, EditExporter.Result Result)?> ShowAsync(XamlRoot root, string path, EditRecipe? recipe,
        Func<string?> liveVideo, ExifOverrides? overrides, (double X, double Y)? center)
    {
        // 上面一行：缩略图（点一下换位置）+ 倍数
        var thumb = new Image { Stretch = Stretch.Fill };
        var marker = new Border
        {
            BorderBrush = new SolidColorBrush(Colors.White), BorderThickness = new Thickness(2), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed,
            Child = new Border { BorderBrush = new SolidColorBrush(Colors.Black), BorderThickness = new Thickness(1) },
        };
        var thumbHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(Colors.Transparent) };
        thumbHost.Children.Add(thumb);
        thumbHost.Children.Add(marker);
        var thumbStage = new Grid { Width = ThumbW, Height = ThumbH };
        thumbStage.Children.Add(thumbHost);

        var scales = new RadioButtons { MaxColumns = 1 };
        var scaleItems = UpscalePlanner.Scales.Select(_ => new RadioButton { IsEnabled = false }).ToArray();
        foreach (var item in scaleItems) scales.Items.Add(item);
        var hint = Note("");
        var right = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(scales);
        right.Children.Add(hint);
        var top = new Grid { ColumnSpacing = 20 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(right, 1);
        top.Children.Add(thumbStage);
        top.Children.Add(right);

        // 中间：两张对比
        var (plainPanel, plain) = Preview(L("普通放大"));
        var (aiPanel, ai) = Preview(L("AI 放大"));
        var ring = new ProgressRing { IsActive = true, Width = 28, Height = 28, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        Grid.SetRow(ring, 1);
        aiPanel.Children.Add(ring);
        var compare = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        compare.Children.Add(plainPanel);
        compare.Children.Add(aiPanel);

        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed };
        var status = Note("");
        var content = new StackPanel { Spacing = 12, Width = PreviewSize * 2 + 12 };
        content.Children.Add(top);
        content.Children.Add(compare);
        var note = Note(L("点击缩略图可更换预览位置。AI 会推测细节，细小的文字和纹理可能与原图不同。结果将保存为新照片，原图不会被修改。"));
        content.Children.Add(note);
        content.Children.Add(bar);
        content.Children.Add(status);
        status.Visibility = Visibility.Collapsed;

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = L("放大照片"),
            Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = L("放大并保存"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;

        using var cts = new CancellationTokenSource();
        var ct = cts.Token;
        BgraImage? source = null;
        var at = center ?? (0.5, 0.5);
        int scale = 0;
        CancellationTokenSource? previewCts = null;
        Task<(string, EditExporter.Result)>? work = null;
        Exception? loadError = null;

        void Say(string text)
        {
            status.Text = text;
            status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        async Task UpdatePreviewAsync()
        {
            if (source is not { } img || scale == 0 || work is not null) return;
            previewCts?.Cancel();
            using var mine = CancellationTokenSource.CreateLinkedTokenSource(ct);
            previewCts = mine;
            var r = UpscaleService.PreviewRegion(img, at.Item1, at.Item2);
            double k = thumbHost.Width / img.Width;
            marker.Width = Math.Max(8, r.Width * k);
            marker.Height = Math.Max(8, r.Height * k);
            marker.Margin = new Thickness(Math.Min(r.X * k, thumbHost.Width - marker.Width), Math.Min(r.Y * k, thumbHost.Height - marker.Height), 0, 0);
            marker.Visibility = Visibility.Visible;
            int s = scale;
            ring.IsActive = true;
            ai.Opacity = 0.35;
            try
            {
                var token = mine.Token;
                var simple = await Task.Run(() => new BgraImage(Resample.Region(img, r.X, r.Y, r.Width, r.Height, r.Width * s, r.Height * s), r.Width * s, r.Height * s), token);
                await SetAsync(plain, simple);
                var better = await UpscaleService.PreviewAsync(img, r, s, token);
                if (token.IsCancellationRequested) return;
                await SetAsync(ai, better);
                ai.Opacity = 1;
                ring.IsActive = false;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.LogCrash("放大照片：预览", ex);
                ring.IsActive = false;
                Say(L($"放大失败：{ex.Message}"));
            }
            finally
            {
                if (ReferenceEquals(previewCts, mine)) previewCts = null;
            }
        }

        scales.SelectionChanged += (_, _) =>
        {
            if (scales.SelectedIndex < 0) return;
            scale = UpscalePlanner.Scales[scales.SelectedIndex];
            _ = UpdatePreviewAsync();
        };
        thumbHost.Tapped += (_, e) =>
        {
            if (source is null || work is not null || thumbHost.ActualWidth <= 0) return;
            var p = e.GetPosition(thumbHost);
            at = (p.X / thumbHost.ActualWidth, p.Y / thumbHost.ActualHeight);
            _ = UpdatePreviewAsync();
        };

        dialog.Opened += async (_, _) =>
        {
            try
            {
                var img = await UpscaleService.LoadAsync(path, recipe, liveVideo, ct);
                double f = Math.Min(ThumbW / img.Width, ThumbH / img.Height);
                thumbHost.Width = Math.Max(1, img.Width * f);
                thumbHost.Height = Math.Max(1, img.Height * f);
                // 缩略图按 2 倍算，高分屏上也清楚；不比原图大
                double q = Math.Min(1, f * 2);
                int tw = Math.Max(1, (int)(img.Width * q)), th = Math.Max(1, (int)(img.Height * q));
                await SetAsync(thumb, await Task.Run(() => new BgraImage(Resample.Region(img, 0, 0, img.Width, img.Height, tw, th), tw, th), ct));
                if (ct.IsCancellationRequested) return;
                source = img;

                int first = -1;
                for (int i = 0; i < scaleItems.Length; i++)
                {
                    int s = UpscalePlanner.Scales[i];
                    bool ok = UpscalePlanner.CanUpscale(img.Width, img.Height, s);
                    var (w, h) = UpscalePlanner.OutputSize(img.Width, img.Height, s);
                    scaleItems[i].Content = ok ? L($"{s} 倍 · {w} × {h} 像素") : L($"{s} 倍 · 超过尺寸上限");
                    scaleItems[i].IsEnabled = ok;
                    if (ok && first < 0) first = i;
                }
                if (first < 0)
                {
                    hint.Text = L("此照片的尺寸已经很大，无法继续放大。");
                    compare.Visibility = Visibility.Collapsed;
                    note.Visibility = Visibility.Collapsed;
                    return;
                }
                if (UpscalePlanner.IsAlreadySharp(img.Width, img.Height)) hint.Text = L("此照片已足够清晰，放大后的改善可能不明显。");
                dialog.IsPrimaryButtonEnabled = true;
                scales.SelectedIndex = first;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                loadError = ex;
                dialog.Hide();
            }
        };

        dialog.PrimaryButtonClick += async (_, e) =>
        {
            e.Cancel = true;   // 对话框开着显示进度，做完自己关
            if (source is not { } img || scale == 0 || work is not null) return;
            previewCts?.Cancel();
            ring.IsActive = false;
            dialog.IsPrimaryButtonEnabled = false;
            scales.IsEnabled = false;
            bar.Visibility = Visibility.Visible;
            Say(L($"正在放大… {0}%"));
            var progress = new Progress<double>(p =>
            {
                if (ct.IsCancellationRequested) return;
                bar.Value = p;
                Say(p < 1 ? L($"正在放大… {(int)(p * 100)}%") : L("正在保存…"));
            });
            work = UpscaleService.UpscaleAsync(img, path, scale, overrides, progress, ct);
            try { await work; }
            catch (Exception) { }   // 下面等 work 时再处理
            dialog.Hide();
        };

        await dialog.ShowAsync();
        cts.Cancel();
        if (loadError is not null) throw new InvalidOperationException(loadError.Message, loadError);
        if (work is null) return null;
        // 取消的话等这一块算完再回去；已经在存文件、刚好存完的照样算存好了
        try { return await work; }
        catch (OperationCanceledException) { return null; }
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.75 };

    private static (Grid Panel, Image Image) Preview(string title)
    {
        var image = new Image { Stretch = Stretch.Uniform };
        AutomationProperties.SetName(image, title);
        var box = new Border
        {
            Width = PreviewSize, Height = PreviewSize, CornerRadius = new CornerRadius(6), Child = image,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 128, 128, 128)),
        };
        var panel = new Grid { RowSpacing = 4 };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.Children.Add(new TextBlock { Text = title, FontSize = 13 });
        Grid.SetRow(box, 1);
        panel.Children.Add(box);
        return (panel, image);
    }

    private static async Task SetAsync(Image target, BgraImage img)
    {
        using var bmp = RetouchService.ToBitmap(img);
        var s = new SoftwareBitmapSource();
        await s.SetBitmapAsync(bmp);
        target.Source = s;
    }
}
