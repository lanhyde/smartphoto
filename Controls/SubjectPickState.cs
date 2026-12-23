using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SmartPhoto.Core.Cutout;

namespace SmartPhoto.Controls;

/// <summary>
/// 选主体（大图的主体模式、贺卡的「加贴纸」共用）：盖在照片上的那层（<see cref="SubjectOverlay"/> 画到一个 <see cref="Image"/> 上）、
/// 选了哪些、鼠标在哪个上面。点一个选一个，Shift 点加选 / 去掉，点空的地方全不选。
/// </summary>
internal sealed class SubjectPickState
{
    private readonly Image _target;
    private SubjectOverlay? _overlay;
    private WriteableBitmap? _bitmap;
    private byte[]? _pixels;
    private readonly Image? _ribbonTarget;
    private WriteableBitmap? _ribbonBitmap;
    private byte[]? _ribbonPixels;
    private double _ribbonSeconds;

    /// <param name="ribbon">彩带那层（沿轮廓走的彩色光，<see cref="RenderRibbon"/> 一帧一帧画）；null = 不要彩带。</param>
    public SubjectPickState(Image target, Image? ribbon = null)
    {
        _target = target;
        _ribbonTarget = ribbon;
    }

    public HashSet<int> Selected { get; } = [];
    public int Hover { get; private set; } = -1;
    public int Count => _overlay?.Count ?? 0;

    public void SetOverlay(SubjectOverlay overlay)
    {
        _overlay = overlay;
        Selected.RemoveWhere(i => i >= overlay.Count);
        if (Hover >= overlay.Count) Hover = -1;
        if (_bitmap is null || _bitmap.PixelWidth != overlay.Width || _bitmap.PixelHeight != overlay.Height)
        {
            _bitmap = new WriteableBitmap(overlay.Width, overlay.Height);
            _pixels = new byte[overlay.Width * overlay.Height * 4];
            _target.Source = _bitmap;
        }
        _target.Visibility = Visibility.Visible;
        if (_ribbonTarget is not null)
        {
            if (_ribbonBitmap is null || _ribbonBitmap.PixelWidth != overlay.Width || _ribbonBitmap.PixelHeight != overlay.Height)
            {
                _ribbonBitmap = new WriteableBitmap(overlay.Width, overlay.Height);
                _ribbonPixels = new byte[overlay.Width * overlay.Height * 4];
                _ribbonTarget.Source = _ribbonBitmap;
            }
            else Array.Clear(_ribbonPixels!);
            _ribbonTarget.Visibility = Visibility.Visible;
        }
        Render();
    }

    /// <summary>彩带的一帧（<paramref name="seconds"/> = 动画走了多久）。</summary>
    public void RenderRibbon(double seconds)
    {
        if (_overlay is not { } o || _ribbonBitmap is not { } wb || _ribbonPixels is not { } px) return;
        _ribbonSeconds = seconds;
        o.RenderRibbon(seconds, SubjectOverlay.RibbonLevels(o.Count, Selected, Hover), px);
        using (var s = wb.PixelBuffer.AsStream()) s.Write(px, 0, px.Length);
        wb.Invalidate();
    }

    public void Clear()
    {
        _overlay = null;
        _bitmap = null;
        _pixels = null;
        Selected.Clear();
        Hover = -1;
        _target.Source = null;
        _target.Visibility = Visibility.Collapsed;
        _ribbonBitmap = null;
        _ribbonPixels = null;
        if (_ribbonTarget is not null)
        {
            _ribbonTarget.Source = null;
            _ribbonTarget.Visibility = Visibility.Collapsed;
        }
    }

    public void Render(float glowScale = 1)
    {
        if (_overlay is not { } o || _bitmap is not { } wb || _pixels is not { } px) return;
        var (light, glow) = SubjectOverlay.Levels(o.Count, Selected, Hover);
        o.Render(light, glow, px, glowScale);
        using (var s = wb.PixelBuffer.AsStream()) s.Write(px, 0, px.Length);
        wb.Invalidate();
        RenderRibbon(_ribbonSeconds);   // 选的变了，彩带跟着（不动的时候也对）
    }

    /// <summary>鼠标移到第 <paramref name="k"/> 个上面（-1 = 不在主体上）。</summary>
    public void MoveTo(int k)
    {
        if (k == Hover) return;
        Hover = k;
        Render();
    }

    public void Tap(int k, bool shift)
    {
        if (k < 0)
        {
            if (!shift) Selected.Clear();
        }
        else if (shift)
        {
            if (!Selected.Remove(k)) Selected.Add(k);
        }
        else if (Selected.Count == 1 && Selected.Contains(k)) Selected.Clear();
        else
        {
            Selected.Clear();
            Selected.Add(k);
        }
        Render();
    }

    public void SelectAll()
    {
        for (int i = 0; i < Count; i++) Selected.Add(i);
        Render();
    }

    /// <summary>要用的主体：选了的；没选就是全部。</summary>
    public List<int> Effective() => Selected.Count > 0 ? Selected.Order().ToList() : Enumerable.Range(0, Count).ToList();

    /// <summary>点 (<paramref name="nx"/>, <paramref name="ny"/>)（0..1，相对照片）上的主体（-1 = 没有）。</summary>
    public static int HitTest(SubjectSet set, double nx, double ny)
    {
        int x = (int)(nx * set.Width), y = (int)(ny * set.Height);
        return x < 0 || y < 0 || x >= set.Width || y >= set.Height ? -1 : set.HitTest(x, y);
    }

    /// <summary>「人、2 个猫」这样的说法。</summary>
    public static string Names(SubjectSet set, IEnumerable<int> indices) =>
        string.Join(L("、"), indices.Select(i => CocoClasses.ChineseName(set.Subjects[i].Class)).GroupBy(n => n)
            .Select(g => g.Count() > 1 ? L($"{g.Count()} 个{g.Key}") : g.Key));
}
