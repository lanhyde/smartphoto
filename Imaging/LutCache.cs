using System;
using System.Collections.Generic;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using SmartPhoto.Core.Editing;
using Windows.UI;

namespace SmartPhoto.Imaging;

/// <summary>
/// 导入的 LUT 在 GPU 上的表（docs/design/lut-histogram.md 2.1）：按设备和 id 缓存 <see cref="EffectTransferTable3D"/>。
/// 渲染（预览、缩略图、导出）在不同线程上，所以加锁。LUT 文件不在时记成 null，不反复读盘。
/// </summary>
internal static class LutCache
{
    private static readonly object s_gate = new();
    private static readonly Dictionary<(CanvasDevice Device, string Id), EffectTransferTable3D?> s_tables = new();

    /// <summary>LUT 库（启动时设）；没设时 LUT 滤镜都当作没有。</summary>
    public static LutLibrary? Library { get; set; }

    /// <summary>导入或删除了 LUT：丢掉缓存。</summary>
    public static void Invalidate()
    {
        lock (s_gate) s_tables.Clear();
    }

    /// <summary>这个 LUT 的 GPU 表；库里没有（换了电脑还没导入）时 null。</summary>
    public static EffectTransferTable3D? Get(CanvasDevice device, string lutId)
    {
        lock (s_gate)
        {
            if (s_tables.TryGetValue((device, lutId), out var table)) return table;
            table = Library?.Load(lutId) is { } lut ? Create(device, lut) : null;
            s_tables[(device, lutId)] = table;
            return table;
        }
    }

    /// <summary>
    /// 顺序和 .cube 相反：.cube 是 R 变化最快，Win2D / D2D 的表是 B 变化最快（R 最慢），要转置。
    /// （2026-11-29 实测：直接用 .cube 的顺序时，「红蓝互换」的 LUT 看起来什么都没变——转置后的互换正好是原样。）
    /// 每个格点只有 8 位：33 格的 LUT 加上 GPU 的三线性插值，看不出台阶。
    /// </summary>
    private static EffectTransferTable3D Create(CanvasDevice device, CubeLut lut)
    {
        int n = lut.Size;
        var colors = new Color[n * n * n];
        var d = lut.Data;
        for (int r = 0; r < n; r++)
            for (int g = 0; g < n; g++)
                for (int b = 0; b < n; b++)
                {
                    int src = (r + g * n + b * n * n) * 3;   // .cube：R 最快
                    colors[(r * n + g) * n + b] = Color.FromArgb(255, To8(d[src]), To8(d[src + 1]), To8(d[src + 2]));   // D2D：B 最快
                }
        return EffectTransferTable3D.CreateFromColors(device, colors, n, n, n);
    }

    private static byte To8(float v) => (byte)Math.Clamp((int)Math.Round(v * 255f), 0, 255);
}
