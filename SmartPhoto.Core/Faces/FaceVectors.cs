using System.Runtime.InteropServices;

namespace SmartPhoto.Core.Faces;

/// <summary>
/// 特征、关键点在数据库里的存法（docs/design/people-pets.md 8.2 节）：人 128 × float32（512 字节），
/// 猫狗 384 × float16（768 字节，第 0 步实测 fp16 和 fp32 的相似度 0.9999），关键点 10 × float32。都是小端。
/// </summary>
public static class FaceVectors
{
    public static byte[] EncodeEmbedding(FaceKind kind, ReadOnlySpan<float> v)
    {
        if (kind == FaceKind.Person) return MemoryMarshal.AsBytes(v).ToArray();
        var h = new Half[v.Length];
        for (int i = 0; i < v.Length; i++) h[i] = (Half)v[i];
        return MemoryMarshal.AsBytes(h.AsSpan()).ToArray();
    }

    public static float[] DecodeEmbedding(FaceKind kind, ReadOnlySpan<byte> b)
    {
        if (kind == FaceKind.Person) return MemoryMarshal.Cast<byte, float>(b).ToArray();
        var h = MemoryMarshal.Cast<byte, Half>(b);
        var v = new float[h.Length];
        for (int i = 0; i < h.Length; i++) v[i] = (float)h[i];
        return v;
    }

    public static byte[]? EncodeLandmarks(ReadOnlySpan<float> lm) => lm.Length == 0 ? null : MemoryMarshal.AsBytes(lm).ToArray();

    public static float[] DecodeLandmarks(ReadOnlySpan<byte> b) => MemoryMarshal.Cast<byte, float>(b).ToArray();
}
