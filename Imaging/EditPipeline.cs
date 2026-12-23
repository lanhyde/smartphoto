using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using SmartPhoto.Core.Editing;
using Windows.Foundation;

namespace SmartPhoto.Imaging;

/// <summary>
/// 把配方变成 Win2D 效果链。顺序固定：
///   （方向：解码时已按 EXIF 转正，这里拿到的就是正的）
///   → 裁剪/旋转：一个 Transform2DEffect（90° 旋转、翻转、拉直+自动放大、平移到裁剪框、缩放）+ CropEffect
///   → 调节：曝光、亮度、高光/阴影、对比度、饱和度、自然饱和度、分色调节、色温/色调、锐度、晕影
///     （饱和度：旧配方用颜色矩阵；新配方和分色调节合成一张 3D 颜色表，docs/design/hsl.md）
///   → 滤镜：颜色矩阵，按强度和"原样"插值
/// 同一套代码给编辑器的实时预览（GPU 直接画到 CanvasControl）、缩略图、大图和导出用，保证看到的就是导出的。
/// 所有几何参数都按源图像素算；源图可以是缩小解码的，结果只差一个比例。
/// </summary>
internal static class EditPipeline
{
    /// <summary>
    /// 把解码出来的位图交给 Win2D。必须把 DPI 设成 96：WIC 解码时会把文件里写的 DPI（照片常见 72）带到 SoftwareBitmap 上，
    /// Win2D 按它换算尺寸，72 DPI 的图会被当成 4/3 倍大，按像素算的裁剪就只剩左上 3/4（2026-11-27 实测）。
    /// 设成 96 后，效果链里 1 个单位 = 1 个像素。
    /// </summary>
    public static CanvasBitmap ToCanvasBitmap(ICanvasResourceCreator device, Windows.Graphics.Imaging.SoftwareBitmap bitmap)
    {
        bitmap.DpiX = 96;
        bitmap.DpiY = 96;
        return CanvasBitmap.CreateFromSoftwareBitmap(device, bitmap);
    }

    // ---------------- 几何 ----------------

    /// <summary>拉直时的自动放大倍数：转了 deg 度的 w×h 画面要放大多少才能盖满原来的 w×h 框（不露空角）。</summary>
    public static double StraightenZoom(double w, double h, double deg)
    {
        if (deg == 0 || w <= 0 || h <= 0) return 1;
        double t = Math.Abs(deg) * Math.PI / 180, c = Math.Cos(t), s = Math.Sin(t);
        return Math.Max(c + h / w * s, c + w / h * s);
    }

    /// <summary>"框"的尺寸：源图转 90° 的整数倍之后的宽高。</summary>
    public static Size FrameSize(double srcW, double srcH, GeometrySettings g) =>
        g.QuarterTurns % 2 == 0 ? new Size(srcW, srcH) : new Size(srcH, srcW);

    /// <summary>几何处理后的输出尺寸（比例 1，源图像素）。</summary>
    public static Size OutputSize(double srcW, double srcH, GeometrySettings g, bool applyCrop)
    {
        var f = FrameSize(srcW, srcH, g);
        var c = applyCrop ? g.Crop : CropRect.Full;
        return new Size(f.Width * c.Width, f.Height * c.Height);
    }

    /// <summary>源图像素 → 输出像素的变换矩阵。</summary>
    public static Matrix3x2 GeometryMatrix(double srcW, double srcH, GeometrySettings g, bool applyCrop, double scale)
    {
        var frame = FrameSize(srcW, srcH, g);
        double fw = frame.Width, fh = frame.Height;
        var crop = applyCrop ? g.Crop : CropRect.Full;
        float k = (float)StraightenZoom(fw, fh, g.Straighten);

        // 屏幕坐标 y 向下，CreateRotation 的正角度看起来是顺时针
        var m = Matrix3x2.CreateTranslation((float)(-srcW / 2), (float)(-srcH / 2));
        m *= Matrix3x2.CreateRotation((float)(g.QuarterTurns * Math.PI / 2));
        if (g.FlipHorizontal) m *= Matrix3x2.CreateScale(-1, 1);
        if (g.Straighten != 0)
        {
            m *= Matrix3x2.CreateRotation((float)(g.Straighten * Math.PI / 180));
            m *= Matrix3x2.CreateScale(k);
        }
        m *= Matrix3x2.CreateTranslation((float)(fw / 2 - crop.X * fw), (float)(fh / 2 - crop.Y * fh));
        m *= Matrix3x2.CreateScale((float)scale);
        return m;
    }

    /// <summary>
    /// 完整效果链。applyCrop = false 时输出整个"框"（编辑器的裁剪模式：裁剪框画在上面）。
    /// outSize 是输出的像素尺寸（= OutputSize × scale）。
    /// </summary>
    /// <param name="device">要在哪个设备上画（导入的 LUT、颜色表建在上面）；null 时取 source 自己的（source 是位图时）。</param>
    /// <param name="fastColorTable">编辑器拖滑块的时候：颜色表先用小的（docs/design/hsl.md 第 11 节第 0 步）。</param>
    public static ICanvasImage Build(ICanvasImage source, double srcW, double srcH, EditRecipe r, bool applyCrop,
        double scale, out Size outSize, CanvasDevice? device = null, bool fastColorTable = false)
    {
        var size = OutputSize(srcW, srcH, r.Geometry, applyCrop);
        outSize = new Size(Math.Max(1, Math.Round(size.Width * scale)), Math.Max(1, Math.Round(size.Height * scale)));

        ICanvasImage img = source;
        if (!r.Geometry.IsIdentity || Math.Abs(scale - 1) > 1e-6)
        {
            // 边缘像素向外延伸：旋转/插值时边上不会混进透明色
            var clamped = new BorderEffect { Source = source, ExtendX = CanvasEdgeBehavior.Clamp, ExtendY = CanvasEdgeBehavior.Clamp };
            img = new Transform2DEffect
            {
                Source = clamped,
                TransformMatrix = GeometryMatrix(srcW, srcH, r.Geometry, applyCrop, scale),
                InterpolationMode = scale < 1 ? CanvasImageInterpolation.HighQualityCubic : CanvasImageInterpolation.Cubic,
                BorderMode = EffectBorderMode.Hard,
            };
        }
        img = new CropEffect { Source = img, SourceRectangle = new Rect(0, 0, outSize.Width, outSize.Height), BorderMode = EffectBorderMode.Hard };
        return ApplyColor(img, r, device ?? (source as CanvasBitmap)?.Device, fastColorTable);
    }

    // ---------------- 调节 + 滤镜 ----------------

    /// <param name="device">导入的 LUT、颜色表要在这个设备上建；null 时 LUT 滤镜跳过、颜色表用共享设备（只在测试工具里会这样）。</param>
    public static ICanvasImage ApplyColor(ICanvasImage img, EditRecipe r, CanvasDevice? device = null, bool fastColorTable = false)
    {
        var a = r.Adjust;
        if (a.Exposure != 0)
            img = new ExposureEffect { Source = img, Exposure = (float)(a.Exposure * 1.5) };
        if (a.Brightness != 0)
        {
            // 伽马：提亮/压暗中间调，黑白两端不动
            float e = (float)Math.Pow(2, -0.8 * a.Brightness);
            img = new GammaTransferEffect { Source = img, RedExponent = e, GreenExponent = e, BlueExponent = e, AlphaDisable = true };
        }
        if (a.Highlights != 0 || a.Shadows != 0)
            img = new HighlightsAndShadowsEffect { Source = img, Highlights = (float)a.Highlights, Shadows = (float)a.Shadows };
        if (a.Contrast != 0)
            img = new ContrastEffect { Source = img, Contrast = (float)(a.Contrast * 0.8) };
        if ((a.Saturation != 0 || a.Vibrance != 0) && !a.NewSaturation)
        {
            // Win2D 没有自然饱和度效果：先按较弱的饱和度近似（以后可以换成按像素饱和度加权的自定义效果，届时升配方版本）
            double sat = (1 + a.Saturation) * (1 + 0.5 * a.Vibrance);
            img = new ColorMatrixEffect { Source = img, ColorMatrix = ColorAffine.Saturation(sat).ToMatrix(), ClampOutput = true };
        }
        if (a.NeedsColorTable)
        {
            // 新的饱和度 + 自然饱和度 + 肤色保护 + 分色调节：一张 3D 表（docs/design/hsl.md 第 4 节）
            var table = ColorTableCache.Get(device ?? CanvasDevice.GetSharedDevice(), a, fastColorTable);
            img = new TableTransfer3DEffect { Source = img, Table = table };
        }
        if (a.Warmth != 0 || a.Tint != 0)
            img = new TemperatureAndTintEffect { Source = img, Temperature = (float)(a.Warmth * 0.6), Tint = (float)(a.Tint * 0.6) };
        if (a.Sharpness > 0)
            img = new SharpenEffect { Source = img, Amount = (float)(a.Sharpness * 4), Threshold = 0 };
        if (a.Vignette != 0)
            img = new VignetteEffect
            {
                Source = img,
                Amount = (float)Math.Abs(a.Vignette) * 0.8f,
                Curve = 0.6f,
                Color = a.Vignette > 0 ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White,
            };

        if (r.Filter.IsIdentity) return img;
        if (r.Filter.IsLut)
            return ApplyLut(img, r.Filter, device);
        if (FilterMatrix(r.Filter.Name!, r.Filter.Intensity) is { } fm)
            img = new ColorMatrixEffect { Source = img, ColorMatrix = fm, ClampOutput = true };
        return img;
    }

    /// <summary>
    /// 导入的 LUT（docs/design/lut-histogram.md 2.1）：TableTransfer3DEffect；强度 &lt; 1 时和原样按比例混合。
    /// 库里没有这个 LUT（换了电脑还没导入）：跳过，等于没滤镜。
    /// </summary>
    private static ICanvasImage ApplyLut(ICanvasImage img, FilterSettings filter, CanvasDevice? device)
    {
        if (device is null || Filters.LutId(filter.Name) is not { } id || LutCache.Get(device, id) is not { } table)
            return img;
        var lut = new TableTransfer3DEffect { Source = img, Table = table };
        float t = (float)Math.Clamp(filter.Intensity, 0, 1);
        if (t >= 0.999f) return lut;
        // 结果 = t × LUT + (1 − t) × 原样
        return new ArithmeticCompositeEffect
        {
            Source1 = lut, Source2 = img,
            MultiplyAmount = 0, Source1Amount = t, Source2Amount = 1 - t, Offset = 0, ClampOutput = true,
        };
    }

    /// <summary>滤镜的颜色矩阵（按强度和单位矩阵插值）。未知 id 返回 null。</summary>
    public static Matrix5x4? FilterMatrix(string id, double intensity)
    {
        var vivid = ColorAffine.Saturation(1.35) * ColorAffine.Contrast(1.08);
        var dramatic = ColorAffine.Saturation(0.8) * ColorAffine.Contrast(1.3) * ColorAffine.Offset(-0.02);
        ColorAffine? f = id switch
        {
            "vivid" => vivid,
            "vivid_warm" => vivid * ColorAffine.Warm(1),
            "vivid_cool" => vivid * ColorAffine.Warm(-1),
            "dramatic" => dramatic,
            "dramatic_warm" => dramatic * ColorAffine.Warm(1),
            "dramatic_cool" => dramatic * ColorAffine.Warm(-1),
            "mono" => ColorAffine.Saturation(0),
            "silvertone" => ColorAffine.Saturation(0) * ColorAffine.Contrast(1.12) * ColorAffine.Offset(0.03) * ColorAffine.Warm(-0.25),
            "noir" => ColorAffine.Saturation(0) * ColorAffine.Contrast(1.5) * ColorAffine.Offset(-0.03),
            _ => null,
        };
        return f is null ? null : ColorAffine.Lerp(ColorAffine.Identity, f, Math.Clamp(intensity, 0, 1)).ToMatrix();
    }
}

/// <summary>RGB 的仿射颜色变换：out = in × M + offset（行向量，和 D2D 的颜色矩阵约定一致）。alpha 不变。</summary>
internal sealed class ColorAffine
{
    private const double Lr = 0.2126, Lg = 0.7152, Lb = 0.0722;   // Rec.709 亮度权重

    public readonly double[,] M = new double[3, 3];
    public readonly double[] O = new double[3];

    public static ColorAffine Identity => Diag(1, 1, 1);

    public static ColorAffine Diag(double r, double g, double b)
    {
        var c = new ColorAffine();
        c.M[0, 0] = r; c.M[1, 1] = g; c.M[2, 2] = b;
        return c;
    }

    /// <summary>s = 0 灰度，1 不变，&gt;1 更艳。</summary>
    public static ColorAffine Saturation(double s)
    {
        var c = new ColorAffine();
        double[] l = [Lr, Lg, Lb];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                c.M[i, j] = (1 - s) * l[i] + (i == j ? s : 0);
        return c;
    }

    /// <summary>以 0.5 为中心拉伸。</summary>
    public static ColorAffine Contrast(double k)
    {
        var c = Diag(k, k, k);
        for (int i = 0; i < 3; i++) c.O[i] = 0.5 * (1 - k);
        return c;
    }

    public static ColorAffine Offset(double d)
    {
        var c = Identity;
        for (int i = 0; i < 3; i++) c.O[i] = d;
        return c;
    }

    /// <summary>t = 1 偏暖（红多蓝少），-1 偏冷。</summary>
    public static ColorAffine Warm(double t) => Diag(1 + 0.07 * t, 1 + 0.01 * t, 1 - 0.08 * t);

    /// <summary>先做 a 再做 b。</summary>
    public static ColorAffine operator *(ColorAffine a, ColorAffine b)
    {
        var c = new ColorAffine();
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                for (int k = 0; k < 3; k++)
                    c.M[i, j] += a.M[i, k] * b.M[k, j];
        for (int j = 0; j < 3; j++)
        {
            double o = b.O[j];
            for (int k = 0; k < 3; k++) o += a.O[k] * b.M[k, j];
            c.O[j] = o;
        }
        return c;
    }

    public static ColorAffine Lerp(ColorAffine a, ColorAffine b, double t)
    {
        var c = new ColorAffine();
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++) c.M[i, j] = a.M[i, j] + (b.M[i, j] - a.M[i, j]) * t;
            c.O[i] = a.O[i] + (b.O[i] - a.O[i]) * t;
        }
        return c;
    }

    public Matrix5x4 ToMatrix() => new()
    {
        M11 = (float)M[0, 0], M12 = (float)M[0, 1], M13 = (float)M[0, 2], M14 = 0,
        M21 = (float)M[1, 0], M22 = (float)M[1, 1], M23 = (float)M[1, 2], M24 = 0,
        M31 = (float)M[2, 0], M32 = (float)M[2, 1], M33 = (float)M[2, 2], M34 = 0,
        M41 = 0, M42 = 0, M43 = 0, M44 = 1,
        M51 = (float)O[0], M52 = (float)O[1], M53 = (float)O[2], M54 = 0,
    };
}
