namespace SmartPhoto.Core.Faces;

/// <summary>
/// 「普通脸」方向（第 3 步实测）：很小、很糊、不是真人的脸（球上的卡通、雕像、截屏里的插画），SFace 给的特征
/// 都偏向同一个方向，互相的相似度能到 0.5，会被聚成一组。这个方向和模型给没有内容的图（灰、白、黑、噪声、
/// 示意的脸、糊的示意脸）的特征方向一样，所以用这几张图的特征平均定下来：只跟模型有关，跟图库里是谁无关
/// （不用图库的平均脸：图库里大多是一个小孩时，小孩自己的脸会显得「普通」）。
/// 换了人脸模型要重算（<c>FaceModelTests</c> 会检查）。
/// </summary>
public static class FaceGeneric
{
    /// <summary>和这个方向的相似度 ≥ 这个的人脸不参与分组。实测：真人大组的脸最高 0.30（95% 在 0.21 以下），那组杂物 0.33–0.51。</summary>
    public const float MaxGenericSimilarity = 0.32f;

    /// <summary>用 SFace 2021dec 对 <see cref="DegenerateInputs"/> 算的特征的平均（单位长度）。</summary>
    public static readonly float[] Direction =
    [
        -0.057028f, 0.051592f, 0.059806f, -0.024317f, 0.151889f, 0.131631f, -0.010115f, -0.173731f,
        -0.048717f, -0.020509f, -0.007781f, -0.022771f, -0.030965f, 0.031296f, 0.095860f, 0.061508f,
        -0.152973f, 0.024416f, -0.232966f, 0.000624f, -0.074690f, -0.085136f, 0.096194f, -0.042626f,
        0.063855f, 0.047184f, -0.012295f, 0.037044f, -0.030552f, -0.031948f, 0.073097f, -0.035351f,
        0.124427f, -0.046945f, -0.017003f, 0.068711f, 0.040386f, 0.126462f, -0.017277f, 0.019156f,
        0.000710f, -0.082982f, 0.084938f, -0.030769f, 0.149649f, 0.058532f, -0.007757f, 0.102646f,
        -0.042198f, 0.027556f, 0.124453f, -0.023015f, 0.120313f, -0.016572f, -0.186612f, 0.028743f,
        0.091008f, 0.023823f, -0.092445f, 0.138727f, 0.005696f, 0.003391f, -0.145425f, -0.236065f,
        0.166993f, -0.093518f, 0.127421f, 0.014734f, 0.106813f, 0.049736f, 0.081563f, -0.027864f,
        0.026664f, -0.087047f, 0.093002f, -0.041802f, -0.044163f, -0.016921f, -0.193834f, 0.023080f,
        0.077539f, 0.142310f, -0.042097f, 0.041898f, -0.055614f, -0.022081f, 0.082478f, -0.048110f,
        0.056234f, -0.014633f, 0.045884f, 0.129989f, 0.147149f, 0.142021f, -0.120578f, -0.016642f,
        -0.053370f, 0.082282f, -0.046441f, 0.103195f, 0.028038f, -0.089285f, -0.019774f, -0.154755f,
        0.035848f, 0.054107f, -0.057494f, 0.088745f, 0.100927f, -0.177900f, -0.002506f, -0.075199f,
        -0.064415f, -0.084192f, 0.081402f, 0.040187f, -0.158430f, 0.033816f, 0.056913f, -0.006225f,
        0.010640f, -0.020703f, 0.148655f, -0.009078f, 0.064393f, -0.222776f, 0.036851f, 0.085106f,
    ];

    public static float Similarity(ReadOnlySpan<float> embedding)
    {
        double s = 0;
        for (int i = 0; i < Direction.Length; i++) s += embedding[i] * Direction[i];
        return (float)s;
    }

    /// <summary>用来定方向的 6 张 112×112 图：灰、白、黑、噪声（种子 1）、示意的脸、糊的示意脸（眼、鼻、嘴在对齐模板的位置）。</summary>
    public static IReadOnlyList<BgraImage> DegenerateInputs()
    {
        var rnd = new Random(1);
        static double Blob(int x, int y, double cx, double cy, double r) => Math.Exp(-((x - cx) * (x - cx) + (y - cy) * (y - cy)) / (2 * r * r));
        static double Schematic(int x, int y, double blur) =>
            200 - 120 * (Blob(x, y, 38.3, 51.7, 5 + blur) + Blob(x, y, 73.5, 51.5, 5 + blur) + 0.5 * Blob(x, y, 56, 71.7, 4 + blur) + 0.8 * Blob(x, y, 56, 92.3, 7 + blur));
        return
        [
            Make((x, y) => 128), Make((x, y) => 230), Make((x, y) => 25), Make((x, y) => rnd.Next(256)),
            Make((x, y) => Schematic(x, y, 0)), Make((x, y) => Schematic(x, y, 8)),
        ];
    }

    private static BgraImage Make(Func<int, int, double> f)
    {
        var px = new byte[112 * 112 * 4];
        for (int y = 0; y < 112; y++)
            for (int x = 0; x < 112; x++)
            {
                byte v = (byte)Math.Clamp(f(x, y), 0, 255);
                int o = (y * 112 + x) * 4;
                px[o] = px[o + 1] = px[o + 2] = v;
                px[o + 3] = 255;
            }
        return new BgraImage(px, 112, 112);
    }
}
