using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;
using Windows.System;
using Windows.UI.Core;

namespace SmartPhoto.Controls.Cards;

/// <summary>
/// 贺卡「加贴纸」的第二步（docs/design/subject-cutout.md 第 9 节）：挑好的照片上选一个（或几个）主体，做成贴纸。
/// 和大图的主体模式一样：照片变暗、主体亮着；点选、Shift 点加选，没选就是全部。
/// </summary>
internal static class StickerSubjectDialog
{
    private const double StageW = 640, StageH = 440;

    /// <summary>返回贴纸图（白边 + 阴影）；取消、没找到主体返回 null。</summary>
    public static async Task<CutoutBitmap?> ShowAsync(XamlRoot root, string path, EditRecipe? recipe, Func<string?> live)
    {
        if (!CutoutService.ModelInstalled)
        {
            await new ContentDialog
            {
                XamlRoot = root,
                RequestedTheme = ElementTheme.Dark,
                Title = L("需要先下载主体提取模型"),
                Content = L($"贴纸从照片中提取，需要使用主体提取模型（约 {CutoutModelPackage.TotalBytes / 1_000_000} MB）。请在 设置 › 搜索 › 主体提取模型 中下载。"),
                CloseButtonText = L("确定"),
            }.ShowAsync();
            return null;
        }

        var photo = new Image { Stretch = Stretch.Fill };
        var overlay = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        var host = new Grid { Background = new SolidColorBrush(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        host.Children.Add(photo);
        host.Children.Add(overlay);
        var ring = new ProgressRing { IsActive = true, Width = 32, Height = 32 };
        var stage = new Grid { Width = StageW, Height = StageH, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 16, 16)), CornerRadius = new CornerRadius(6) };
        stage.Children.Add(host);
        stage.Children.Add(ring);
        var status = new TextBlock { Text = L("正在查找主体…"), TextWrapping = TextWrapping.Wrap, FontSize = 13, Opacity = 0.8 };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(stage);
        content.Children.Add(status);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ElementTheme.Dark,
            Title = L("选择一个主体制作贴纸"),
            Content = content,
            PrimaryButtonText = L("添加"),
            CloseButtonText = L("取消"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 760.0;

        using var cts = new CancellationTokenSource();
        var ct = cts.Token;
        var pick = new SubjectPickState(overlay);
        CutoutSession? session = null;
        CutoutBitmap? result = null;

        void UpdateStatus()
        {
            if (session is null) return;
            var set = session.Subjects;
            status.Text = pick.Selected.Count == 0
                ? L($"已找到 {SubjectPickState.Names(set, Enumerable.Range(0, set.Subjects.Count))}。点击选择主体，按住 Shift 点击可多选；未选择时使用全部。")
                : L($"已选择 {SubjectPickState.Names(set, pick.Selected.Order())}。");
        }

        int HitAt(Windows.Foundation.Point p) =>
            session is null || host.ActualWidth <= 0 ? -1 : SubjectPickState.HitTest(session.Subjects, p.X / host.ActualWidth, p.Y / host.ActualHeight);

        async Task RefineAsync(int k)
        {
            if (session is not { } s || k >= s.Subjects.Subjects.Count || s.Subjects.Subjects[k] is { Refined: true } or { Class: < 0 }) return;
            ring.IsActive = true;
            status.Text = L($"正在细化{CocoClasses.ChineseName(s.Subjects.Subjects[k].Class)}的边缘…");
            try
            {
                if (await Task.Run(() => s.Refine(k, ct), ct))
                    pick.SetOverlay(await Task.Run(() => new SubjectOverlay(s.Subjects), ct));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { App.LogCrash("贴纸：抠细", ex); }
            ring.IsActive = false;
            UpdateStatus();
        }

        host.PointerMoved += (_, e) => pick.MoveTo(HitAt(e.GetCurrentPoint(host).Position));
        host.PointerExited += (_, _) => pick.MoveTo(-1);
        host.Tapped += (_, e) =>
        {
            if (session is null) return;
            int k = HitAt(e.GetPosition(host));
            pick.Tap(k, InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down));
            UpdateStatus();
            if (k >= 0 && pick.Selected.Contains(k)) _ = RefineAsync(k);
        };

        dialog.PrimaryButtonClick += async (_, e) =>
        {
            if (session is not { } s) { e.Cancel = true; return; }
            var deferral = e.GetDeferral();
            ring.IsActive = true;
            status.Text = L("正在制作贴纸…");
            try
            {
                var idx = pick.Effective();
                result = await Task.Run(() => s.Cut(idx, sticker: true), ct);
                if (result is null) { e.Cancel = true; status.Text = L("贴纸制作失败。"); }
            }
            catch (Exception ex)
            {
                App.LogCrash("贴纸：出图", ex);
                e.Cancel = true;
                status.Text = L($"贴纸制作失败：{ex.Message}");
            }
            finally
            {
                ring.IsActive = false;
                deferral.Complete();
            }
        };

        dialog.Opened += async (_, _) =>
        {
            try
            {
                var decode = PhotoDecode.ToFitAsync(path, recipe, live, StageW * 1.5, StageH * 1.5, PhotoDecode.ScreenMaxPixels, ct);
                var open = CutoutService.OpenAsync(path, recipe, live, ct);
                var (bmp, _, _) = await decode;
                using (bmp)
                {
                    double f = Math.Min(StageW / bmp.PixelWidth, StageH / bmp.PixelHeight);
                    host.Width = bmp.PixelWidth * f;
                    host.Height = bmp.PixelHeight * f;
                    var source = new SoftwareBitmapSource();
                    await source.SetBitmapAsync(bmp);
                    photo.Source = source;
                }
                session = await open;
                if (ct.IsCancellationRequested) return;
                if (session.Subjects.Subjects.Count == 0)
                {
                    status.Text = L("此照片中未找到主体，请更换一张再试。");
                    session = null;
                    return;
                }
                var s = session;
                pick.SetOverlay(await Task.Run(() => new SubjectOverlay(s.Subjects), ct));
                dialog.IsPrimaryButtonEnabled = true;
                UpdateStatus();
            }
            catch (OperationCanceledException) { }
            catch (CutoutModelUnavailableException ex) { status.Text = L($"无法提取：{ex.Message}"); }
            catch (Exception ex)
            {
                App.LogCrash("贴纸：找主体", ex);
                status.Text = L($"无法提取：{ex.Message}");
            }
            finally { ring.IsActive = false; }
        };

        await dialog.ShowAsync();
        cts.Cancel();
        return result;
    }
}
