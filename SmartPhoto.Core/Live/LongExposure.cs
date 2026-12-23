namespace SmartPhoto.Core.Live;

/// <summary>
/// 长曝光（docs/design/live-effects.md 第 7 节）：对齐后的每一帧按线性亮度加起来平均（先去掉 sRGB 的伽马，平均完再加回去）。
/// 第 0 步和直接平均比过：大多一样，夜里的灯和倒影线性的亮一点。帧是 BGRA（alpha 不管，结果是 255）。
/// </summary>
public sealed class LongExposure
{
    private static readonly float[] s_toLinear = BuildToLinear();
    private static readonly byte[] s_toSrgb = BuildToSrgb();
    private const int SrgbSteps = 16384;   // 暗部也要分得够细（sRGB 的 1 只有线性的 0.0003）

    private readonly float[] _sum;
    private readonly int _width, _height;

    public LongExposure(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        _width = width;
        _height = height;
        _sum = new float[width * height * 3];
    }

    public int Count { get; private set; }

    /// <summary>加一帧（一行 <paramref name="stride"/> 字节）。</summary>
    public void Add(ReadOnlySpan<byte> bgra, int stride)
    {
        if (stride < _width * 4 || bgra.Length < stride * (_height - 1) + _width * 4) throw new ArgumentException(L("帧大小不正确"));
        var lin = s_toLinear;
        for (int y = 0; y < _height; y++)
        {
            var row = bgra.Slice(y * stride, _width * 4);
            int o = y * _width * 3;
            for (int x = 0; x < _width; x++, o += 3)
            {
                _sum[o] += lin[row[x * 4]];
                _sum[o + 1] += lin[row[x * 4 + 1]];
                _sum[o + 2] += lin[row[x * 4 + 2]];
            }
        }
        Count++;
    }

    /// <summary>平均好的结果（BGRA，一行 宽 × 4 字节）。一帧都没加时抛出。</summary>
    public byte[] Result()
    {
        if (Count == 0) throw new InvalidOperationException(L("没有任何帧"));
        var outPx = new byte[_width * _height * 4];
        float inv = 1f / Count;
        for (int i = 0, o = 0; i < _sum.Length; i += 3, o += 4)
        {
            outPx[o] = ToSrgb(_sum[i] * inv);
            outPx[o + 1] = ToSrgb(_sum[i + 1] * inv);
            outPx[o + 2] = ToSrgb(_sum[i + 2] * inv);
            outPx[o + 3] = 255;
        }
        return outPx;
    }

    private static byte ToSrgb(float linear) => s_toSrgb[Math.Clamp((int)(linear * (SrgbSteps - 1) + 0.5f), 0, SrgbSteps - 1)];

    public static double SrgbToLinear(double v)
    {
        v /= 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    public static double LinearToSrgb(double l)
    {
        l = Math.Clamp(l, 0, 1);
        return 255.0 * (l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055);
    }

    private static float[] BuildToLinear()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++) t[i] = (float)SrgbToLinear(i);
        return t;
    }

    private static byte[] BuildToSrgb()
    {
        var t = new byte[SrgbSteps];
        for (int i = 0; i < SrgbSteps; i++) t[i] = (byte)Math.Clamp((int)Math.Round(LinearToSrgb(i / (double)(SrgbSteps - 1))), 0, 255);
        return t;
    }
}
