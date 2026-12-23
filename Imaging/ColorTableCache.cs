using System;
using System.Collections.Generic;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using SmartPhoto.Core.Editing;
using Windows.UI;

namespace SmartPhoto.Imaging;

/// <summary>
/// 分色调节 / 新饱和度的 3D 颜色表（docs/design/hsl.md 第 3.1 节）在 GPU 上的版本：按设备和参数缓存最近几张。
/// 缩略图的几个线程可以同时要：算表在锁外面做（65 格约 30 毫秒），同一组参数偶尔算两遍没关系。
/// </summary>
internal static class ColorTableCache
{
    private const int MaxEntries = 12;

    private readonly record struct Key(CanvasDevice Device, double Sat, double Vib, bool? Skin, HslSettings? Hsl, int Size);

    private static readonly object Gate = new();
    private static readonly LinkedList<(Key Key, EffectTransferTable3D Table)> Entries = new();

    /// <summary>这组调节的表；<paramref name="fast"/> = 拖滑块的时候，先用小一点的表（33 格）。</summary>
    public static EffectTransferTable3D Get(CanvasDevice device, Adjustments a, bool fast)
    {
        int n = fast ? ColorTable.FastSize : ColorTable.FullSize;
        // 不走新饱和度时，饱和度不进表，也不进键（拖饱和度不用重算分色的表）
        var key = a.NewSaturation
            ? new Key(device, a.Saturation, a.Vibrance, a.Skin, a.Hsl, n)
            : new Key(device, 0, 0, null, a.Hsl, n);
        lock (Gate)
        {
            for (var node = Entries.First; node is not null; node = node.Next)
                if (node.Value.Key.Equals(key))
                {
                    Entries.Remove(node);
                    Entries.AddFirst(node);
                    return node.Value.Table;
                }
        }
        var table = Create(device, ColorTable.Build(a, n), n);
        lock (Gate)
        {
            Entries.AddFirst((key, table));
            while (Entries.Count > MaxEntries) Entries.RemoveLast();
        }
        return table;
    }

    /// <summary>有没有这组调节的完整表（编辑器拖完以后看要不要再画一遍）。</summary>
    public static bool HasFull(CanvasDevice device, Adjustments a)
    {
        var key = a.NewSaturation
            ? new Key(device, a.Saturation, a.Vibrance, a.Skin, a.Hsl, ColorTable.FullSize)
            : new Key(device, 0, 0, null, a.Hsl, ColorTable.FullSize);
        lock (Gate)
        {
            foreach (var e in Entries)
                if (e.Key.Equals(key)) return true;
        }
        return false;
    }

    /// <summary>ColorTable 和 D2D 的表顺序一样（R 最慢、B 最快）；每格 8 位（和导入的 LUT 一样，插值后看不出台阶）。</summary>
    private static EffectTransferTable3D Create(CanvasDevice device, float[] t, int n)
    {
        var colors = new Color[n * n * n];
        for (int i = 0; i < colors.Length; i++)
            colors[i] = Color.FromArgb(255, To8(t[i * 3]), To8(t[i * 3 + 1]), To8(t[i * 3 + 2]));
        return EffectTransferTable3D.CreateFromColors(device, colors, n, n, n);
    }

    private static byte To8(float v) => (byte)Math.Clamp((int)Math.Round(v * 255f), 0, 255);
}
