namespace SmartPhoto.Core.Editing;

/// <summary>自动增强看出来的情况（对比图、日志用；界面只用 <see cref="NoChange"/>）。</summary>
[Flags]
public enum AutoEnhanceNotes
{
    None = 0,
    /// <summary>几乎全黑 / 全白，不调。</summary>
    Blank = 1,
    /// <summary>暗调（夜景、灯光、亮天空下的暗处）：暗是故意的，只稍微提。</summary>
    LowKey = 2,
    /// <summary>按人脸亮度定的明暗。</summary>
    Face = 4,
    /// <summary>逆光人像：提了阴影。</summary>
    Backlit = 8,
    /// <summary>黑白照片。</summary>
    Mono = 16,
    /// <summary>纠了偏蓝。</summary>
    Cool = 32,
    /// <summary>纠了偏绿 / 偏紫。</summary>
    GreenMagenta = 64,
    /// <summary>不需要调整。</summary>
    NoChange = 128,
}

/// <summary>一张照片的统计（在缩小的 BGRA 图上算，亮度是 sRGB 编码后的值，0..1）。</summary>
public sealed record AutoEnhanceStats
{
    public double P01 { get; init; }
    public double P05 { get; init; }
    public double P50 { get; init; }
    public double P95 { get; init; }
    public double P99 { get; init; }
    public double Mean { get; init; }
    /// <summary>过曝（&gt; 0.97）的占比。</summary>
    public double FracHi { get; init; }
    /// <summary>死黑（&lt; 0.03）的占比。</summary>
    public double FracLo { get; init; }
    /// <summary>亮光源（&gt; 0.85）的占比。</summary>
    public double FracBright { get; init; }
    /// <summary>平均色度（max − min）。</summary>
    public double Chroma { get; init; }
    /// <summary>接近灰色的像素（色度 &lt; 0.08、亮度 0.3–0.92）的平均颜色和占比。</summary>
    public double NeutralR { get; init; }
    public double NeutralG { get; init; }
    public double NeutralB { get; init; }
    public double NeutralFrac { get; init; }
    /// <summary>人脸框中间一半的亮度中位数；没有人脸 = null。</summary>
    public double? FaceY { get; init; }
    /// <summary>人脸框面积之和（占整张的比例）。</summary>
    public double FaceArea { get; init; }

    public bool IsMono => Chroma < 0.025;

    /// <summary>暗调：中间调暗但有亮光源、大片纯黑、或很浓的彩色灯光。</summary>
    public bool IsLowKey => (P50 < 0.22 && P99 > 0.85) || FracLo > 0.2 || (P50 < 0.3 && Chroma > 0.25);
}

/// <summary>
/// 一键自动增强（docs/design/auto-enhance.md 第 3、11 节）：量照片的明暗、颜色，算出曝光、亮度、高光、阴影、对比度、
/// 自然饱和度、色温、色调八个滑块。保守：亮度在正常区间里不动，暗调照片只稍微提，亮的照片不压暗，强偏色当作故意的。
/// </summary>
public static class AutoEnhance
{
    /// <summary>统计用的图的长边（应用按这个缩小解码）。</summary>
    public const int MeasureLongEdge = 384;

    /// <summary>色温滑块：「偏蓝」1 单位要多少滑块（中灰上量：色温 +0.25 → 偏蓝 −0.133）。</summary>
    private const double WarmthPerCool = 1.9;
    /// <summary>色调滑块：「偏绿」1 单位要多少滑块（色调 +0.25 → 偏绿 +0.031，正的色调往绿拉）。</summary>
    private const double TintPerGreen = -8.0;

    /// <summary>过曝的部分超过这么多：是白背景、白纸，不当成「过曝」处理。</summary>
    private const double WhiteBackdrop = 0.3;

    public static double Luma(double r, double g, double b) => 0.2126 * r + 0.7152 * g + 0.0722 * b;

    /// <summary>
    /// 量统计。bgra：w×h 的 BGRA8（每像素 4 字节，透明度不看）。
    /// faces：人脸框，相对这张图的 0..1 坐标（已经按旋转、裁剪换算好）。
    /// </summary>
    public static AutoEnhanceStats Measure(ReadOnlySpan<byte> bgra, int w, int h,
        IReadOnlyList<(double X, double Y, double W, double H)>? faces = null)
    {
        if (w <= 0 || h <= 0 || bgra.Length < w * h * 4) throw new ArgumentException("pixel buffer too small");
        var hist = new int[1024];
        double sum = 0, chroma = 0, nr = 0, ng = 0, nb = 0;
        int n = w * h, hi = 0, lo = 0, bright = 0, neutral = 0;
        for (int i = 0; i < n; i++)
        {
            double b = bgra[i * 4] / 255.0, g = bgra[i * 4 + 1] / 255.0, r = bgra[i * 4 + 2] / 255.0;
            double y = Luma(r, g, b);
            hist[Math.Min(1023, (int)(y * 1023 + 0.5))]++;
            sum += y;
            if (y > 0.97) hi++;
            if (y < 0.03) lo++;
            if (y > 0.85) bright++;
            double mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
            chroma += mx - mn;
            if (mx - mn < 0.08 && y > 0.3 && y < 0.92) { neutral++; nr += r; ng += g; nb += b; }
        }
        double P(double q)
        {
            long target = (long)(q * n), acc = 0;
            for (int k = 0; k < 1024; k++) { acc += hist[k]; if (acc > target) return k / 1023.0; }
            return 1;
        }

        double? faceY = null;
        double faceArea = 0;
        if (faces is { Count: > 0 })
        {
            var fy = new List<double>();
            foreach (var f in faces)
            {
                faceArea += Math.Max(0, f.W) * Math.Max(0, f.H);
                int x0 = (int)(f.X * w), y0 = (int)(f.Y * h), x1 = (int)((f.X + f.W) * w), y1 = (int)((f.Y + f.H) * h);
                // 只看人脸框中间那一半（去掉头发、背景）
                int cx0 = x0 + (x1 - x0) / 4, cx1 = x1 - (x1 - x0) / 4, cy0 = y0 + (y1 - y0) / 4, cy1 = y1 - (y1 - y0) / 4;
                for (int yy = Math.Max(0, cy0); yy < Math.Min(h, cy1); yy++)
                    for (int xx = Math.Max(0, cx0); xx < Math.Min(w, cx1); xx++)
                    {
                        int i = (yy * w + xx) * 4;
                        fy.Add(Luma(bgra[i + 2] / 255.0, bgra[i + 1] / 255.0, bgra[i] / 255.0));
                    }
            }
            if (fy.Count >= 20) { fy.Sort(); faceY = fy[fy.Count / 2]; }
        }

        return new AutoEnhanceStats
        {
            P01 = P(0.01), P05 = P(0.05), P50 = P(0.5), P95 = P(0.95), P99 = P(0.99), Mean = sum / n,
            FracHi = (double)hi / n, FracLo = (double)lo / n, FracBright = (double)bright / n, Chroma = chroma / n,
            NeutralR = neutral > 0 ? nr / neutral : 0, NeutralG = neutral > 0 ? ng / neutral : 0,
            NeutralB = neutral > 0 ? nb / neutral : 0, NeutralFrac = (double)neutral / n,
            FaceY = faceY, FaceArea = faceArea,
        };
    }

    private static double ToLinear(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    private static double ToSrgb(double v) => v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;

    /// <summary>
    /// 建议的八个滑块值（别的都是 0；自然饱和度不为 0 时 Skin = true，走新算法、保护肤色）。
    /// 都很小（&lt; 5）时返回全 0，notes 带 <see cref="AutoEnhanceNotes.NoChange"/>。
    /// </summary>
    public static Adjustments Suggest(AutoEnhanceStats s, out AutoEnhanceNotes notes)
    {
        notes = AutoEnhanceNotes.None;
        if (s.P99 < 0.06 || s.P01 > 0.94)
        {
            notes = AutoEnhanceNotes.Blank | AutoEnhanceNotes.NoChange;
            return new Adjustments();
        }
        double exposure = 0, brightness = 0, highlights = 0, shadows = 0, contrast = 0, vibrance = 0, warmth = 0, tint = 0;

        bool face = s.FaceY is not null && s.FaceArea > 0.004;
        bool lowKey = s.IsLowKey;
        double key = face ? s.FaceY!.Value : s.P50;
        double lowEdge = face ? 0.40 : 0.30;
        if (lowKey) { notes |= AutoEnhanceNotes.LowKey; lowEdge = Math.Min(lowEdge, key + 0.04); }
        if (face) notes |= AutoEnhanceNotes.Face;
        if (s.IsMono) notes |= AutoEnhanceNotes.Mono;

        double p99 = s.P99, p95 = s.P95, p05 = s.P05;
        // 1. 太暗：亮部没到顶时先用曝光（≤ 0.5 EV，亮部最多到 0.92），剩下的用亮度（伽马，黑白两端不动）
        if (key < lowEdge)
        {
            double goal = lowEdge + 0.04;
            if (p99 < 0.8 && !lowKey)
            {
                double room = Math.Log2(ToLinear(0.92) / Math.Max(1e-4, ToLinear(p99)));
                double want = Math.Log2(ToLinear(goal) / Math.Max(1e-4, ToLinear(key)));
                double ev = Math.Clamp(Math.Min(room, want), 0, 0.5);
                if (ev > 0.1)
                {
                    exposure = ev / 1.5;   // 滑块 1 = 1.5 EV（EditPipeline）
                    double k = Math.Pow(2, ev);
                    double Up(double v) => Math.Min(1, ToSrgb(ToLinear(v) * k));
                    key = Up(key); p95 = Up(p95); p05 = Up(p05);
                }
            }
            if (key < goal - 0.02)
            {
                // 亮度滑块 b：伽马 pow(2, −0.8·b)，要 key^e = goal
                double e = Math.Log(goal) / Math.Log(Math.Clamp(key, 0.02, 0.98));
                brightness = Math.Clamp(-Math.Log2(e) / 0.8, 0, lowKey ? 0.12 : 0.35);
            }
        }
        // 2. 太亮：只在关键亮度（有人脸看人脸）很亮、有一片过曝、又有颜色的时候稍微压
        //    （文件、白墙、天空本来就亮；白背景的人像看脸，脸不亮就不压）
        else if (key > 0.8 && s.FracHi > 0.08 && s.FracHi < WhiteBackdrop && s.Chroma > 0.06)
            brightness = -0.15;

        // 3. 高光：亮部顶住了时往回压。白纸、大片白背景（过曝超过 30%）不压：本来就该是白的，压了只会发灰
        if (s.FracHi > 0.01 && s.FracHi < WhiteBackdrop && s.Chroma > 0.05 && !lowKey)
            highlights = -Math.Min(0.4, 0.1 + 2 * s.FracHi);
        // 逆光人像：脸明显比整张暗、本身也偏暗 → 提阴影
        if (face && s.FaceY < s.P50 - 0.1 && s.FaceY < 0.42)
        {
            shadows += Math.Min(0.3, (s.P50 - s.FaceY!.Value) * 1.2);
            notes |= AutoEnhanceNotes.Backlit;
        }
        // 4. 阴影：暗部挤成一片（暗调除外）
        if (s.FracLo > 0.06 && !lowKey)
            shadows += Math.Min(0.25, 0.05 + s.FracLo);
        shadows = Math.Min(shadows, 0.35);

        // 5. 对比度：直方图太窄（灰蒙蒙）时加，不减；文件（几乎没颜色）不加
        double spread = p95 - p05;
        if (spread < 0.5 && !lowKey && s.Chroma > 0.05)
            contrast = Math.Min(0.25, (0.55 - spread) * 0.8);

        // 6. 自然饱和度：颜色淡（但不是黑白、不是文件）时加一点
        if (s.Chroma > 0.05 && s.Chroma < 0.12 && !lowKey)
            vibrance = Math.Min(0.15, (0.13 - s.Chroma) * 2);

        // 7. 偏色：灰色的东西轻微偏蓝 / 偏绿 / 偏紫时纠一半；偏暖和很强的偏色（故意的灯光）不纠
        if (!s.IsMono && !lowKey && s.NeutralFrac > 0.08 && s.Chroma > 0.04)
        {
            double r = s.NeutralR, g = s.NeutralG, b = s.NeutralB;
            double coolness = (b - r) / Math.Max(0.05, g);
            double greenness = (g - (r + b) / 2) / Math.Max(0.05, g);
            if (coolness > 0.04 && coolness < 0.2)
            {
                warmth = Math.Min(0.2, coolness * WarmthPerCool * 0.5);
                notes |= AutoEnhanceNotes.Cool;
            }
            if (Math.Abs(greenness) > 0.03 && Math.Abs(greenness) < 0.08)
            {
                tint = Math.Clamp(greenness * TintPerGreen * 0.5, -0.15, 0.15);
                notes |= AutoEnhanceNotes.GreenMagenta;
            }
        }

        var a = new Adjustments
        {
            Exposure = exposure, Brightness = brightness, Highlights = highlights, Shadows = shadows,
            Contrast = contrast, Vibrance = vibrance, Warmth = warmth, Tint = tint,
            Skin = vibrance != 0 ? true : null,
        }.Normalized();
        if (Math.Max(Math.Max(Math.Max(Math.Abs(a.Exposure), Math.Abs(a.Brightness)), Math.Max(Math.Abs(a.Highlights), Math.Abs(a.Shadows))),
                     Math.Max(Math.Max(Math.Abs(a.Contrast), Math.Abs(a.Vibrance)), Math.Max(Math.Abs(a.Warmth), Math.Abs(a.Tint)))) < 0.05)
        {
            notes |= AutoEnhanceNotes.NoChange;
            return new Adjustments();
        }
        return a;
    }

    /// <summary>
    /// 把建议放进现有的调节（第 10 节第 6 条）：八个滑块覆盖，别的（饱和度、锐度、晕影、分色调节）不动。
    /// 饱和度已经用旧算法调过时保持旧算法（不然那张照片的饱和度样子会变）。
    /// </summary>
    public static Adjustments Apply(Adjustments current, Adjustments suggestion)
    {
        bool? skin = current.Saturation != 0 && current.Skin is null
            ? null
            : current.Skin ?? (suggestion.Vibrance != 0 ? true : null);
        return (current with
        {
            Exposure = suggestion.Exposure, Brightness = suggestion.Brightness,
            Highlights = suggestion.Highlights, Shadows = suggestion.Shadows,
            Contrast = suggestion.Contrast, Vibrance = suggestion.Vibrance,
            Warmth = suggestion.Warmth, Tint = suggestion.Tint,
            Skin = skin,
        }).Normalized();
    }
}
