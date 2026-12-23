using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using SmartPhoto.ViewModels;
using Windows.Storage.Streams;

namespace SmartPhoto.Views;

/// <summary>
/// 「可能也是 ××」（docs/design/people-pets.md 第 2、5 节）：一张一张看没分组的、差一点就够归进来的脸。
/// 左边大一点的人脸裁剪，右边整张缩略图（框出这张脸），下面「是」/「不是」/「跳过」。点了马上写进数据库。
/// </summary>
public static class FaceReviewDialog
{
    private const double FaceSize = 200, PhotoW = 360, PhotoH = 260;

    public sealed record Result(int Yes, int No);

    public static async Task<Result> ShowAsync(XamlRoot root, MainViewModel vm, PersonSummary person, IReadOnlyList<FaceCropSource> faces)
    {
        int index = 0, yes = 0, no = 0;
        var who = PeopleShelf.DisplayName(person);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = L($"这也是{who}吗？"),
            PrimaryButtonText = L("是"),
            SecondaryButtonText = L("不是"),
            CloseButtonText = L("完成"),
            DefaultButton = ContentDialogButton.Primary,
        };
        // 对话框默认宽度放不下两张图
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;

        var faceHost = new Grid { Width = FaceSize, Height = FaceSize, VerticalAlignment = VerticalAlignment.Center };
        var photoHost = new Grid { Width = PhotoW, Height = PhotoH, VerticalAlignment = VerticalAlignment.Center };
        var progress = new TextBlock { FontSize = 12, Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"], VerticalAlignment = VerticalAlignment.Center };
        var skip = new HyperlinkButton { Content = L("跳过此张"), Padding = new Thickness(0) };
        var compare = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        compare.Children.Add(new PersonAvatar(person.CoverFaceId, person.Kind, vm.FaceAvatars, 36));
        compare.Children.Add(new TextBlock
        {
            Text = person.Name is null ? L($"与此组对比（{person.Photos:N0} 张）") : L($"与「{person.Name}」对比（{person.Photos:N0} 张）"),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"],
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        row.Children.Add(faceHost);
        row.Children.Add(photoHost);
        var bottom = new Grid();
        bottom.Children.Add(progress);
        skip.HorizontalAlignment = HorizontalAlignment.Right;
        bottom.Children.Add(skip);
        dialog.Content = new StackPanel { Spacing = 12, Children = { compare, row, bottom } };

        void Show()
        {
            var f = faces[index];
            progress.Text = L($"第 {index + 1:N0} / {faces.Count:N0} 张");
            faceHost.Children.Clear();
            faceHost.Children.Add(new PersonAvatar(f.FaceId, person.Kind, vm.FaceAvatars, FaceSize));
            photoHost.Children.Clear();
            photoHost.Tag = f.FaceId;
            _ = LoadPhotoAsync(vm, f, photoHost);
        }

        bool Next()
        {
            index++;
            if (index >= faces.Count) { dialog.Hide(); return false; }
            Show();
            return true;
        }

        async Task Answer(ContentDialogButtonClickEventArgs args, bool isYes)
        {
            args.Cancel = true;   // 不关，换下一张
            var deferral = args.GetDeferral();
            try
            {
                if (await vm.AnswerFaceSuggestionAsync(faces[index].FaceId, person.Id, isYes)) { if (isYes) yes++; else no++; }
            }
            catch (Exception ex) { App.LogCrash("可能也是", ex); }
            finally { deferral.Complete(); }
            Next();
        }

        dialog.PrimaryButtonClick += async (_, args) => await Answer(args, true);
        dialog.SecondaryButtonClick += async (_, args) => await Answer(args, false);
        skip.Click += (_, _) => Next();
        Show();
        await dialog.ShowAsync();
        return new Result(yes, no);
    }

    /// <summary>整张缩略图，按比例放进框里；没编辑过的照片框出这张脸（编辑过的裁剪过，框对不上）。</summary>
    private static async Task LoadPhotoAsync(MainViewModel vm, FaceCropSource f, Grid host)
    {
        try
        {
            var timeline = vm.Timeline;
            int i = timeline.IndexOf(f.PhotoId);
            if (i < 0) return;
            var photo = timeline.Photos[i];
            var path = await vm.Thumbnails.RequestAsync(timeline.GetThumbnailKey(i), CancellationToken.None);
            if (path is null) return;
            var bytes = await File.ReadAllBytesAsync(path);
            var bitmap = new BitmapImage();
            using (var stream = new InMemoryRandomAccessStream())
            {
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                await bitmap.SetSourceAsync(stream);
            }
            if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return;
            double scale = Math.Min(PhotoW / bitmap.PixelWidth, PhotoH / bitmap.PixelHeight);
            double w = bitmap.PixelWidth * scale, h = bitmap.PixelHeight * scale;
            var canvas = new Canvas { Width = w, Height = h, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            canvas.Children.Add(new Image { Source = bitmap, Width = w, Height = h, Stretch = Stretch.Fill });
            if (!photo.IsEdited)
            {
                var box = new Rectangle
                {
                    Width = Math.Max(4, f.W * w + 8),
                    Height = Math.Max(4, f.H * h + 8),
                    Stroke = new SolidColorBrush(Microsoft.UI.Colors.White),
                    StrokeThickness = 2,
                    RadiusX = 4,
                    RadiusY = 4,
                };
                Canvas.SetLeft(box, f.X * w - 4);
                Canvas.SetTop(box, f.Y * h - 4);
                canvas.Children.Add(box);
            }
            if (host.Tag is not long shown || shown != f.FaceId) return;   // 已经换到下一张了
            host.Children.Clear();
            host.Children.Add(canvas);
        }
        catch (Exception) { }   // 缩略图读不了：只看人脸
    }
}
