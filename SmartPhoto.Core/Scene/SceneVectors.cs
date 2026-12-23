using System.Runtime.InteropServices;

namespace SmartPhoto.Core.Scene;

/// <summary>特征在数据库里的存法（式样书 8.2 节）：512 × float16 = 1 KB，小端。第 0 步实测 fp16 和 fp32 选出的照片几乎一样。</summary>
public static class SceneVectors
{
    public static byte[] Encode(ReadOnlySpan<float> v)
    {
        var h = new Half[v.Length];
        for (int i = 0; i < v.Length; i++) h[i] = (Half)v[i];
        return MemoryMarshal.AsBytes(h.AsSpan()).ToArray();
    }

    public static float[] Decode(ReadOnlySpan<byte> b)
    {
        var h = MemoryMarshal.Cast<byte, Half>(b);
        var v = new float[h.Length];
        for (int i = 0; i < h.Length; i++) v[i] = (float)h[i];
        return v;
    }

    /// <summary>归一化成单位长度（全零的保持全零）。</summary>
    public static float[] Normalize(float[] v)
    {
        double n = 0;
        foreach (var x in v) n += (double)x * x;
        if (n <= 0) return v;
        float inv = (float)(1 / Math.Sqrt(n));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return v;
    }
}
