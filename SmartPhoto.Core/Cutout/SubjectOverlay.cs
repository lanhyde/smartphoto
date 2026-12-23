namespace SmartPhoto.Core.Cutout;

/// <summary>
/// 大图主体模式盖在照片上的那层（docs/design/subject-cutout.md 第 2 节）：照片变暗，主体亮着，边上一圈白色的光。
/// 在一张不大的图上（长边 ≤ <c>maxSide</c>）先算好每个像素归哪个主体、透明度多少、离哪个主体的边多近；
/// 鼠标移动、选中变了只按每个主体的亮度重画一遍（<see cref="Render"/>），不用再算形状。
/// </summary>
public sealed class SubjectOverlay
{
    /// <summary>没亮的地方盖多黑（0..1）。</summary>
    public const float Dim = 0.6f;

    private readonly byte[] _alpha;     // 这个像素上透明度最高的主体的透明度
    private readonly short[] _owner;    // 那个主体（-1 = 没有）
    private readonly byte[] _ring;      // 外面一圈光的强度（贴着边最亮）
    private readonly short[] _ringOwner;
    private readonly float[] _along;    // 光那一圈上的像素在轮廓上走到哪儿了（0..1，一圈一个循环；-1 = 不在光里）
    private readonly int[] _ribbon;     // 有 _along 的像素（彩带只重画这些）

    public int Width { get; }
    public int Height { get; }
    public int Count { get; }

    public SubjectOverlay(SubjectSet set, int maxSide = 1024)
    {
        double s = Math.Min(1.0, (double)maxSide / Math.Max(set.Width, set.Height));
        Width = Math.Max(1, (int)Math.Round(set.Width * s));
        Height = Math.Max(1, (int)Math.Round(set.Height * s));
        Count = set.Subjects.Count;
        int n = Width * Height;
        _alpha = new byte[n];
        _owner = new short[n];
        _ring = new byte[n];
        _ringOwner = new short[n];
        Array.Fill(_owner, (short)-1);
        Array.Fill(_ringOwner, (short)-1);
        double sx = (double)set.Width / Width, sy = (double)set.Height / Height;
        // 光的宽度：长边的 0.8%，至少 3 像素
        int glow = Math.Max(3, (int)Math.Round(Math.Max(Width, Height) * 0.008));
        for (int k = 0; k < Count; k++)
        {
            var sub = set.Subjects[k];
            var b = sub.Bounds;
            int x0 = Math.Max(0, (int)Math.Floor(b.X / sx) - glow - 1), y0 = Math.Max(0, (int)Math.Floor(b.Y / sy) - glow - 1);
            int x1 = Math.Min(Width, (int)Math.Ceiling(b.Right / sx) + glow + 1), y1 = Math.Min(Height, (int)Math.Ceiling(b.Bottom / sy) + glow + 1);
            int w = x1 - x0, h = y1 - y0;
            if (w <= 0 || h <= 0) continue;
            var a = new byte[w * h];
            var seed = new bool[w * h];
            for (int y = 0; y < h; y++)
            {
                int ay = Math.Min(set.Height - 1, (int)((y0 + y + 0.5) * sy));
                for (int x = 0; x < w; x++)
                {
                    int ax = Math.Min(set.Width - 1, (int)((x0 + x + 0.5) * sx));
                    byte v = sub.AlphaAt(ax, ay);
                    a[y * w + x] = v;
                    seed[y * w + x] = v >= 128;
                }
            }
            var d2 = DistanceTransform.ToNearest(seed, w, h);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x, o = (y0 + y) * Width + x0 + x;
                    if (a[i] > _alpha[o]) { _alpha[o] = a[i]; _owner[o] = (short)k; }
                    if (seed[i]) continue;
                    float d = MathF.Sqrt(d2[i]);
                    if (d > glow) continue;
                    float t = 1 - (d - 1) / glow;
                    byte r = (byte)Math.Clamp(t * t * 255, 0, 255);
                    if (r > _ring[o]) { _ring[o] = r; _ringOwner[o] = (short)k; }
                }
        }
        (_along, _ribbon) = Along(set, Width, Height, _ring);
    }

    /// <summary>
    /// 沿着每个主体的外轮廓（<see cref="SubjectPolygon.FromAlpha"/>）量长度，轮廓上的像素记「走到一圈的几分之几」，
    /// 再一层一层往外传到光那一圈的像素上（离哪段轮廓近就跟哪段）。
    /// </summary>
    private static (float[] Along, int[] Ribbon) Along(SubjectSet set, int w, int h, byte[] ring)
    {
        var along = new float[w * h];
        Array.Fill(along, -1f);
        var queue = new Queue<int>();
        double minLen = Math.Max(w, h) * 0.05;   // 太小的一块不画彩带
        foreach (var sub in set.Subjects)
        {
            foreach (var poly in SubjectPolygon.FromAlpha(sub.Alpha, sub.Bounds, set.Width, set.Height, maxPoints: 800))
            {
                int n = poly.Length / 2;
                if (n < 3) continue;
                double len = 0;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    len += Math.Sqrt(Sq((poly[2 * j] - poly[2 * i]) * w) + Sq((poly[2 * j + 1] - poly[2 * i + 1]) * h));
                }
                if (len < minLen) continue;
                double done = 0;
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    double x0 = poly[2 * i] * w, y0 = poly[2 * i + 1] * h, x1 = poly[2 * j] * w, y1 = poly[2 * j + 1] * h;
                    double seg = Math.Sqrt(Sq(x1 - x0) + Sq(y1 - y0));
                    int steps = Math.Max(1, (int)Math.Ceiling(seg / 0.7));
                    for (int s = 0; s < steps; s++)
                    {
                        double f = (double)s / steps;
                        int px = Math.Clamp((int)(x0 + (x1 - x0) * f), 0, w - 1), py = Math.Clamp((int)(y0 + (y1 - y0) * f), 0, h - 1);
                        int idx = py * w + px;
                        if (along[idx] >= 0) continue;
                        along[idx] = (float)((done + seg * f) / len);
                        queue.Enqueue(idx);
                    }
                    done += seg;
                }
            }
        }
        // 往外传（只传到光那一圈里）
        while (queue.Count > 0)
        {
            int i = queue.Dequeue(), x = i % w, y = i / w;
            float v = along[i];
            if (x > 0) Spread(i - 1);
            if (x < w - 1) Spread(i + 1);
            if (y > 0) Spread(i - w);
            if (y < h - 1) Spread(i + w);

            void Spread(int j)
            {
                if (along[j] >= 0 || ring[j] == 0) return;
                along[j] = v;
                queue.Enqueue(j);
            }
        }
        var list = new List<int>();
        for (int i = 0; i < along.Length; i++)
            if (along[i] >= 0 && ring[i] > 0) list.Add(i);
        return (along, list.ToArray());
    }

    private static double Sq(double v) => v * v;

    /// <summary>
    /// 彩带（单独一层，预乘透明度的 BGRA）：沿着轮廓走的两段亮光，后面拖着渐淡的尾巴，颜色沿着轮廓慢慢变（淡彩虹色）。
    /// <paramref name="seconds"/> 是动画走了多久；<paramref name="strength"/>[k] = 第 k 个主体的彩带多亮（0 = 不画）。
    /// 只写光那一圈的像素，别的像素一直是 0（<paramref name="dest"/> 第一次给全 0 的就行）。
    /// </summary>
    public void RenderRibbon(double seconds, IReadOnlyList<float> strength, byte[] dest)
    {
        if (dest.Length < Width * Height * 4) throw new ArgumentException(L("目标太小"), nameof(dest));
        float head = (float)(seconds * 0.3 % 1.0);    // 约 3.3 秒走完一圈（两段，各走半圈的距离）
        float hueShift = (float)(seconds * 0.08 % 1.0);
        foreach (int i in _ribbon)
        {
            int k = _ringOwner[i], o = i * 4;
            float s = k >= 0 ? strength[k] : 0;
            int own = _owner[i];
            if (own >= 0 && own != k) s *= 1 - _alpha[i] / 255f;   // 不画到别的主体身上
            if (s <= 0) { dest[o] = dest[o + 1] = dest[o + 2] = dest[o + 3] = 0; continue; }
            float p = _along[i];
            float phase = Frac(head - p * 2);                         // 0 = 正在头上，越大越在后面
            float tail = phase < 0.45f ? 1 - phase / 0.45f : 0;
            float b = 0.3f + 0.7f * tail * tail;
            float a = Math.Clamp(s * b * MathF.Sqrt(_ring[i] / 255f) * 1.25f, 0, 1);
            var (r, g, bl) = Rainbow(Frac(p + hueShift));
            dest[o] = (byte)(bl * a * 255 + 0.5f);
            dest[o + 1] = (byte)(g * a * 255 + 0.5f);
            dest[o + 2] = (byte)(r * a * 255 + 0.5f);
            dest[o + 3] = (byte)(a * 255 + 0.5f);
        }
    }

    private static float Frac(float v) => v - MathF.Floor(v);

    /// <summary>亮的彩虹色（色相 0..1）：最浅的分量 0.25，在白光和暗下来的照片上都看得出颜色。</summary>
    private static (float R, float G, float B) Rainbow(float hue)
    {
        float h = hue * 6, c = 0.75f, x = c * (1 - MathF.Abs(h % 2 - 1)), m = 1 - c;
        var (r, g, b) = h switch
        {
            < 1 => (c, x, 0f),
            < 2 => (x, c, 0f),
            < 3 => (0f, c, x),
            < 4 => (0f, x, c),
            < 5 => (x, 0f, c),
            _ => (c, 0f, x),
        };
        return (r + m, g + m, b + m);
    }

    /// <summary>每个主体的彩带多亮：没选时都有、鼠标下的更亮；选了以后只有选中的（鼠标下的淡一点）。</summary>
    public static float[] RibbonLevels(int count, IReadOnlyCollection<int> selected, int hover)
    {
        var s = new float[count];
        for (int k = 0; k < count; k++)
            s[k] = selected.Count == 0 ? (k == hover ? 1f : 0.7f) : selected.Contains(k) ? 1f : k == hover ? 0.45f : 0f;
        return s;
    }

    /// <summary>
    /// 画成预乘透明度的 BGRA（黑色盖住暗的地方，白色的光）。<paramref name="light"/>[k] = 第 k 个主体亮多少（1 = 完全不盖），
    /// <paramref name="glow"/>[k] = 它的光多亮；<paramref name="glowScale"/> 整体乘一下光（进场时的动画）。
    /// </summary>
    public void Render(IReadOnlyList<float> light, IReadOnlyList<float> glow, byte[] dest, float glowScale = 1)
    {
        if (dest.Length < Width * Height * 4) throw new ArgumentException(L("目标太小"), nameof(dest));
        Parallel.For(0, Height, y =>
        {
            for (int x = 0, i = y * Width; x < Width; x++, i++)
            {
                int k = _owner[i];
                float l = k >= 0 ? light[k] * _alpha[i] / 255f : 0;
                float dim = Dim * (1 - l);
                int r = _ringOwner[i];
                // 一个主体的光不画到别的主体身上（人抱着猫：人的光不盖在猫上）
                float g = r >= 0 ? glow[r] * glowScale * _ring[i] / 255f * (1 - l) * (k >= 0 && k != r ? 1 - _alpha[i] / 255f : 1) : 0;
                float a = g + dim * (1 - g);
                byte white = (byte)(g * 255 + 0.5f);
                int o = i * 4;
                dest[o] = dest[o + 1] = dest[o + 2] = white;
                dest[o + 3] = (byte)(a * 255 + 0.5f);
            }
        });
    }

    /// <summary>每个主体的亮度和光：没选东西时都亮、鼠标下的更亮；选了以后选中的亮、别的更暗。</summary>
    public static (float[] Light, float[] Glow) Levels(int count, IReadOnlyCollection<int> selected, int hover)
    {
        var light = new float[count];
        var glow = new float[count];
        for (int k = 0; k < count; k++)
        {
            bool sel = selected.Contains(k), hov = k == hover;
            (light[k], glow[k]) = selected.Count == 0
                ? (hov ? (1f, 1f) : (0.85f, 0.55f))
                : sel ? (1f, 1f) : hov ? (0.7f, 0.6f) : (0.35f, 0.2f);
        }
        return (light, glow);
    }
}
