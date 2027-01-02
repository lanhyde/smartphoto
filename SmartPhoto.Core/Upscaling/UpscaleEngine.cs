using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Upscaling;

/// <summary>
/// 切块放大、2 倍时缩一半、拼起来（docs/design/upscale.md 第 4 节）。
/// 透明度不管：调用方先铺好白底，结果的 alpha 都是 255。
/// </summary>
public static class UpscaleEngine
{
    private const int In = UpscalePlanner.InputSize;
    private const int ModelScale = IUpscaleModel.Scale;

    /// <summary>放大整张。</summary>
    /// <param name="progress">做完的比例，0..1。</param>
    public static BgraImage Run(BgraImage source, int scale, IUpscaleModel model, IProgress<double>? progress = null, CancellationToken ct = default) =>
        RunRegion(source, 0, 0, source.Width, source.Height, scale, model, progress, ct);

    /// <summary>
    /// 只放大一块（对话框里的预览）：四周取的是原图里真的像素，所以和放大整张再裁出来的一样。
    /// 每块之间检查一次取消。
    /// </summary>
    public static BgraImage RunRegion(BgraImage source, int x, int y, int width, int height, int scale, IUpscaleModel model,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, source.Width - x);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, source.Height - y);
        if (!UpscalePlanner.CanUpscale(width, height, scale)) throw new ArgumentOutOfRangeException(nameof(scale));

        ct.ThrowIfCancellationRequested();
        int outWidth = width * scale;
        var result = new byte[outWidth * height * scale * 4];
        var input = new float[3 * In * In];
        var output = new float[3 * In * ModelScale * In * ModelScale];
        var tiles = UpscalePlanner.Tiles(width, height);
        for (int i = 0; i < tiles.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var t = tiles[i];
            Fill(source, x + t.X - UpscalePlanner.Padding, y + t.Y - UpscalePlanner.Padding, input);
            model.Predict(input, output);
            Place(output, t, scale, result, outWidth);
            progress?.Report((i + 1.0) / tiles.Count);
        }
        return new BgraImage(result, outWidth, height * scale);
    }

    /// <summary>从 (left, top) 起取 In × In，换成 RGB 平面、0..1；出了原图的取最近的边，每块大小都一样。</summary>
    private static void Fill(BgraImage source, int left, int top, float[] input)
    {
        const int N = In * In;
        var src = source.Pixels;
        Parallel.For(0, In, v =>
        {
            int row = Math.Clamp(top + v, 0, source.Height - 1) * source.Width;
            for (int u = 0; u < In; u++)
            {
                int o = (row + Math.Clamp(left + u, 0, source.Width - 1)) * 4, q = v * In + u;
                input[q] = src[o + 2] / 255f;
                input[N + q] = src[o + 1] / 255f;
                input[2 * N + q] = src[o] / 255f;
            }
        });
    }

    /// <summary>取模型输出中间的部分写进结果；2 倍时每 2 × 2 个像素取平均。</summary>
    private static void Place(float[] output, UpscaleTile tile, int scale, byte[] result, int outWidth)
    {
        const int Side = In * ModelScale, Plane = Side * Side, Pad = UpscalePlanner.Padding * ModelScale;
        int step = ModelScale / scale;
        float weight = 255f / (step * step);
        Parallel.For(0, tile.Height * scale, v =>
        {
            int dst = ((tile.Y * scale + v) * outWidth + tile.X * scale) * 4;
            for (int u = 0; u < tile.Width * scale; u++, dst += 4)
            {
                float r = 0, g = 0, b = 0;
                for (int j = 0; j < step; j++)
                {
                    int s = (Pad + v * step + j) * Side + Pad + u * step;
                    for (int k = 0; k < step; k++, s++)
                    {
                        r += Math.Clamp(output[s], 0f, 1f);
                        g += Math.Clamp(output[Plane + s], 0f, 1f);
                        b += Math.Clamp(output[2 * Plane + s], 0f, 1f);
                    }
                }
                result[dst] = (byte)(b * weight + 0.5f);
                result[dst + 1] = (byte)(g * weight + 0.5f);
                result[dst + 2] = (byte)(r * weight + 0.5f);
                result[dst + 3] = 255;
            }
        });
    }
}
