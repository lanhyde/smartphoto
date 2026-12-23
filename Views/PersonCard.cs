using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using SmartPhoto.Imaging;
using Windows.System;

namespace SmartPhoto.Views;

/// <summary>
/// 人物页上的一个人 / 一只宠物：圆形头像，下面名字和张数（没起名字的只有张数）。
/// 点一下（或回车、空格）= <see cref="Invoked"/>；右键菜单由页面设（<c>ContextFlyout</c>）。
/// </summary>
public sealed partial class PersonCard : UserControl
{
    public const double AvatarSize = 112;
    private readonly Border _hover;

    public PersonCard(PersonSummary person, FaceAvatarService avatars)
    {
        Person = person;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        var (name, count) = PeopleShelf.Caption(person);
        var avatarHost = new Grid { Width = AvatarSize, Height = AvatarSize, HorizontalAlignment = HorizontalAlignment.Center };
        avatarHost.Children.Add(new PersonAvatar(person.CoverFaceId, person.Kind, avatars, AvatarSize));
        _hover = new Border
        {
            CornerRadius = new CornerRadius(AvatarSize / 2),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        avatarHost.Children.Add(_hover);
        var panel = new StackPanel { Spacing = 2, Padding = new Thickness(4, 6, 4, 6), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        panel.Children.Add(avatarHost);
        panel.Children.Add(new TextBlock
        {
            Text = name ?? count,
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 14,
            FontWeight = name is null ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = (Brush)Application.Current.Resources[name is null ? "AppTextSecondaryBrush" : "AppTextPrimaryBrush"],
        });
        if (name is not null)
            panel.Children.Add(new TextBlock
            {
                Text = count,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"],
            });
        Content = panel;
        AutomationProperties.SetName(this, name is null ? count : L($"{name}，{count}"));
        panel.PointerEntered += (_, _) => _hover.Opacity = 1;
        panel.PointerExited += (_, _) => _hover.Opacity = 0;
        panel.Tapped += (_, _) => Invoked?.Invoke(this, EventArgs.Empty);
        KeyDown += (_, e) =>
        {
            if (e.Key is VirtualKey.Enter or VirtualKey.Space) { e.Handled = true; Invoked?.Invoke(this, EventArgs.Empty); }
        };
    }

    public PersonSummary Person { get; }

    public event EventHandler? Invoked;
}
