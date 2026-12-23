using System;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SmartPhoto.Core.Editing;
using SmartPhoto.Imaging;
using Windows.UI;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 「调整」页的分色调节和「保护肤色」（docs/design/hsl.md 第 2 节）：
///   · 「自然饱和度」下面一个「保护肤色」勾选框，动了饱和度或自然饱和度才显示；新编辑第一次拖这两个滑块时默认勾上（走新算法）；
///     以前的配方（没有这个字段）照旧算，勾上以后才换新算法；
///   · 滑块下面一块可以展开的「分色调节」：8 个色点 + 色相 / 饱和度 / 明度三个滑块；调过的色点下面有个小点；
///   · 预览：拖的时候颜色表先用 33 格，停下来以后在后台算 65 格的，好了再画一遍。
/// </summary>
public sealed partial class PhotoEditor
{
    private static readonly (HslColor Color, string Name, Color Swatch)[] Bands =
    [
        (HslColor.Red, L("红色"), Color.FromArgb(255, 0xE5, 0x39, 0x35)),
        (HslColor.Orange, L("橙色"), Color.FromArgb(255, 0xF0, 0x72, 0x2C)),   // 中心 18°（ColorTable）
        (HslColor.Yellow, L("黄色"), Color.FromArgb(255, 0xF2, 0xD0, 0x2A)),
        (HslColor.Green, L("绿色"), Color.FromArgb(255, 0x43, 0xA0, 0x47)),
        (HslColor.Aqua, L("青色"), Color.FromArgb(255, 0x26, 0xC6, 0xDA)),
        (HslColor.Blue, L("蓝色"), Color.FromArgb(255, 0x1E, 0x6F, 0xE5)),
        (HslColor.Purple, L("紫色"), Color.FromArgb(255, 0x8E, 0x44, 0xD8)),
        (HslColor.Magenta, L("品红"), Color.FromArgb(255, 0xD8, 0x3C, 0xB5)),
    ];

    private CheckBox? _skinCheck;
    private Expander? _hslExpander;
    private TextBlock? _hslBandText;
    private readonly ToggleButton[] _bandButtons = new ToggleButton[HslSettings.Count];
    private readonly Ellipse[] _bandMarks = new Ellipse[HslSettings.Count];
    private readonly (Slider Slider, TextBlock Value)[] _hslSliders = new (Slider, TextBlock)[3];
    private HslColor _hslBand = HslColor.Orange;
    private int _fullTableGen;

    /// <summary>在滑块后面加上「保护肤色」和「分色调节」（BuildAdjustRows 最后调）。</summary>
    private void BuildHslSection(StackPanel vibrancePanel)
    {
        _skinCheck = new CheckBox { Content = L("保护肤色"), FontSize = 13, Margin = new Thickness(0, -4, 0, 2), Visibility = Visibility.Collapsed };
        ToolTipService.SetToolTip(_skinCheck, L("调整饱和度、自然饱和度时，肤色仅轻微变化，人脸不会偏红或偏橙"));
        _skinCheck.Click += (_, _) =>
        {
            if (_syncing) return;
            Apply(null, _recipe with { Adjust = _recipe.Adjust with { Skin = _skinCheck.IsChecked == true } });
            Changed();
        };
        AdjustPanel.Children.Insert(AdjustPanel.Children.IndexOf(vibrancePanel) + 1, _skinCheck);

        var content = new StackPanel { Spacing = 4 };
        // 8 个色点
        var dots = new Grid { ColumnSpacing = 2 };
        for (int i = 0; i < HslSettings.Count; i++)
        {
            dots.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var (color, name, swatch) = Bands[i];
            var button = new ToggleButton
            {
                Padding = new Thickness(0), MinWidth = 0, Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
                HorizontalAlignment = HorizontalAlignment.Center,
                Content = new Ellipse { Width = 18, Height = 18, Fill = new SolidColorBrush(swatch) },
            };
            ToolTipService.SetToolTip(button, name);
            var c = color;
            button.Click += (_, _) => { _hslBand = c; SyncHsl(); };
            var mark = new Ellipse { Width = 4, Height = 4, Fill = new SolidColorBrush(Color.FromArgb(255, 0xD0, 0xD0, 0xD0)), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center };
            var cell = new StackPanel { Spacing = 2 };
            cell.Children.Add(button);
            cell.Children.Add(mark);
            Grid.SetColumn(cell, i);
            dots.Children.Add(cell);
            _bandButtons[i] = button;
            _bandMarks[i] = mark;
        }
        content.Children.Add(dots);
        _hslBandText = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB0, 0xB0, 0xB0)), Margin = new Thickness(0, 2, 0, 0) };
        content.Children.Add(_hslBandText);

        string[] names = [L("色相"), L("饱和度"), L("明度")];
        for (int k = 0; k < 3; k++)
        {
            var slider = new Slider { Minimum = -100, Maximum = 100, StepFrequency = 1, IsThumbToolTipEnabled = false };
            var value = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB0, 0xB0, 0xB0)), Text = "0" };
            int which = k;
            slider.ValueChanged += (_, e) =>
            {
                value.Text = FormatValue(e.NewValue);
                if (_syncing) return;
                var hsl = _recipe.Adjust.Hsl ?? HslSettings.None;
                var band = hsl.Get(_hslBand);
                double v = e.NewValue / 100;
                band = which switch { 0 => band with { H = v }, 1 => band with { S = v }, _ => band with { L = v } };
                Apply($"hsl:{_hslBand}:{which}", _recipe with { Adjust = _recipe.Adjust with { Hsl = hsl.With(_hslBand, band) } });
                Changed();
                UpdateBandMarks();
            };
            var label = new TextBlock { Text = names[k], FontSize = 13 };
            ToolTipService.SetToolTip(label, L("双击重置"));
            label.DoubleTapped += (_, _) => slider.Value = 0;
            var head = new Grid();
            head.Children.Add(label);
            head.Children.Add(value);
            var panel = new StackPanel();
            panel.Children.Add(head);
            panel.Children.Add(slider);
            content.Children.Add(panel);
            _hslSliders[k] = (slider, value);
        }

        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        var resetBand = new HyperlinkButton { Content = L("重置此颜色"), Padding = new Thickness(0), FontSize = 13 };
        resetBand.Click += (_, _) =>
        {
            if (_recipe.Adjust.Hsl is not { } hsl || hsl.Get(_hslBand).IsIdentity) return;
            Apply(null, _recipe with { Adjust = _recipe.Adjust with { Hsl = hsl.With(_hslBand, new HslBand()) } });
            Changed();
            SyncHsl();
        };
        var resetAll = new HyperlinkButton { Content = L("重置全部分色"), Padding = new Thickness(0), FontSize = 13 };
        resetAll.Click += (_, _) =>
        {
            if (_recipe.Adjust.Hsl is null) return;
            Apply(null, _recipe with { Adjust = _recipe.Adjust with { Hsl = null } });
            Changed();
            SyncHsl();
        };
        links.Children.Add(resetBand);
        links.Children.Add(resetAll);
        content.Children.Add(links);

        _hslExpander = new Expander
        {
            Header = L("分色调节"),
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 10, 0, 0),
        };
        ToolTipService.SetToolTip(_hslExpander, L("按颜色分别调整：例如仅让天空更蓝、草地更绿，或让肤色（橙色）更淡"));
        AdjustPanel.Children.Add(_hslExpander);
    }

    /// <summary>拖饱和度 / 自然饱和度：新编辑（原来两个都是 0、没有记过算法）第一次拖时用新算法、保护肤色。</summary>
    private static Adjustments WithSkinDefault(Adjustments before, Adjustments after)
    {
        bool touched = after.Saturation != before.Saturation || after.Vibrance != before.Vibrance;
        if (touched && before.Skin is null && before.Saturation == 0 && before.Vibrance == 0)
            return after with { Skin = true };
        return after;
    }

    /// <summary>打开照片时：用过分色调节的展开，没用过的收起；从橙色开始。</summary>
    private void ResetHsl()
    {
        _hslBand = _recipe.Adjust.Hsl is { } hsl && hsl.Get(HslColor.Orange).IsIdentity
            ? FirstAdjusted(hsl) : HslColor.Orange;
        if (_hslExpander is not null) _hslExpander.IsExpanded = _recipe.Adjust.Hsl is not null;
    }

    private static HslColor FirstAdjusted(HslSettings hsl)
    {
        for (int i = 0; i < HslSettings.Count; i++)
            if (!hsl.Get((HslColor)i).IsIdentity) return (HslColor)i;
        return HslColor.Orange;
    }

    /// <summary>控件跟着配方走（SyncControls 里调）。</summary>
    private void SyncHsl()
    {
        if (_skinCheck is null) return;
        var a = _recipe.Adjust;
        bool wasSyncing = _syncing;
        _syncing = true;
        try
        {
            _skinCheck.Visibility = a.Saturation != 0 || a.Vibrance != 0 ? Visibility.Visible : Visibility.Collapsed;
            _skinCheck.IsChecked = a.Skin == true;
            var band = (a.Hsl ?? HslSettings.None).Get(_hslBand);
            _hslSliders[0].Slider.Value = Math.Round(band.H * 100);
            _hslSliders[1].Slider.Value = Math.Round(band.S * 100);
            _hslSliders[2].Slider.Value = Math.Round(band.L * 100);
            for (int k = 0; k < 3; k++) _hslSliders[k].Value.Text = FormatValue(_hslSliders[k].Slider.Value);
            for (int i = 0; i < HslSettings.Count; i++) _bandButtons[i].IsChecked = (HslColor)i == _hslBand;
            _hslBandText!.Text = Bands[(int)_hslBand].Name;
        }
        finally { _syncing = wasSyncing; }
        UpdateBandMarks();
    }

    private void UpdateBandMarks()
    {
        var hsl = _recipe.Adjust.Hsl ?? HslSettings.None;
        for (int i = 0; i < HslSettings.Count; i++)
            _bandMarks[i].Visibility = hsl.Get((HslColor)i).IsIdentity ? Visibility.Collapsed : Visibility.Visible;
        if (_skinCheck is not null)
        {
            _skinCheck.Visibility = _recipe.Adjust.Saturation != 0 || _recipe.Adjust.Vibrance != 0 ? Visibility.Visible : Visibility.Collapsed;
            _skinCheck.IsChecked = _recipe.Adjust.Skin == true;   // 第一次拖饱和度时自动勾上（WithSkinDefault）
        }
    }

    /// <summary>预览要不要先用小表：这组调节的大表还没算好就先用小的（拖的时候每动一下都是新的一组）。</summary>
    private static bool FastTableFor(CanvasDevice device, Adjustments a) =>
        a.NeedsColorTable && !ColorTableCache.HasFull(device, a);

    /// <summary>配方变了：停下来 0.25 秒以后在后台算大表，算好了再画一遍预览。</summary>
    private async void ScheduleFullColorTable()
    {
        try
        {
            var a = _recipe.Adjust;
            if (!a.NeedsColorTable || Preview.Device is not { } device) return;
            int gen = ++_fullTableGen;
            await Task.Delay(250);
            if (gen != _fullTableGen || !IsOpen || ColorTableCache.HasFull(device, a)) return;
            await Task.Run(() => ColorTableCache.Get(device, a, fast: false));
            if (gen == _fullTableGen && IsOpen) Preview.Invalidate();
        }
        catch (Exception ex) { App.LogCrash("颜色表", ex); }
    }
}
