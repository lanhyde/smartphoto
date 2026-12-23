using System;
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
using SmartPhoto.Imaging;
using Windows.Storage.Streams;

namespace SmartPhoto.Views;

/// <summary>
/// 圆形头像（docs/design/people-pets.md 第 2 节）：头像缓存里的人脸裁剪；还没裁好、裁不了时是一个人 / 猫狗的图标。
/// 宠物右下角一个小的猫 / 狗标记。
/// </summary>
public sealed partial class PersonAvatar : Grid
{
    private readonly long? _faceId;
    private readonly FaceAvatarService _avatars;
    private readonly Ellipse _circle;
    private bool _loading;

    public PersonAvatar(long? faceId, FaceKind kind, FaceAvatarService avatars, double size)
    {
        _faceId = faceId;
        _avatars = avatars;
        Width = Height = size;
        _circle = new Ellipse { Fill = (Brush)Application.Current.Resources["AppInputBackgroundBrush"] };
        Children.Add(_circle);
        Children.Add(kind == FaceKind.Person
            ? (UIElement)new FontIcon
            {
                Glyph = "",
                FontSize = size * 0.36,
                Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"],
                IsHitTestVisible = false,
            }
            : new TextBlock
            {
                Text = "🐾",
                FontSize = size * 0.32,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.6,
                IsHitTestVisible = false,
            });
        if (kind != FaceKind.Person)
        {
            double b = Math.Max(20, size * 0.26);
            Children.Add(new Border
            {
                Width = b,
                Height = b,
                CornerRadius = new CornerRadius(b / 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = (Brush)Application.Current.Resources["AppWindowBackgroundBrush"],
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = kind == FaceKind.Cat ? "🐱" : "🐶",
                    FontSize = b * 0.6,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
        }
        // 和回忆卡片一样只加载一次、不在 Unloaded 时取消（ItemsRepeater 会装上、卸下、再装上）
        Loaded += (_, _) => Load();
    }

    private void Load()
    {
        if (_loading || _faceId is not { } id) return;
        _loading = true;
        _ = LoadAsync(id);
    }

    private async Task LoadAsync(long faceId)
    {
        try
        {
            var path = await _avatars.GetAsync(faceId, CancellationToken.None);
            if (path is null) return;
            var bytes = await File.ReadAllBytesAsync(path);
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = (int)Math.Ceiling(Width) };
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
            _circle.Fill = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
            // 图标藏起来（第二个孩子）
            if (Children.Count > 1) Children[1].Visibility = Visibility.Collapsed;
        }
        catch (Exception) { }   // 文件刚被清掉：留图标
    }
}
