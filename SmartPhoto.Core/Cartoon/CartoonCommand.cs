using System.Globalization;
using SmartPhoto.Core.Ml;

namespace SmartPhoto.Core.Cartoon;

/// <summary>画一张要给 sd-cli 的参数（docs/design/cartoon-generative.md 第 5 节）。</summary>
public static class CartoonCommand
{
    /// <summary>这个模型只要 4 步。</summary>
    public const int Steps = 4;

    /// <param name="modelDirectory">模型包文件夹。</param>
    /// <param name="photo">缩到 <see cref="CartoonPlanner.WorkSize"/> 的照片（PNG）。</param>
    /// <param name="output">结果（PNG）。</param>
    /// <param name="seed">换一个就是另一张。不能是负数（负数是让它自己随机）。</param>
    public static IReadOnlyList<string> Arguments(string modelDirectory, VulkanDevice device, string photo, string output,
        string prompt, int width, int height, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seed);
        static string N(int v) => v.ToString(CultureInfo.InvariantCulture);
        return
        [
            "--diffusion-model", Model(CartoonModelPackage.DiffusionId),
            "--llm", Model(CartoonModelPackage.TextId),
            "--vae", Model(CartoonModelPackage.VaeId),
            "-r", photo,
            "-p", prompt,
            "--cfg-scale", "1",
            "--steps", N(Steps),
            "-W", N(width), "-H", N(height),
            "-s", N(seed),
            "--backend", device.Id,
            "--offload-to-cpu",            // 用到哪个模型才放进显存：8 GB 的显卡也够
            "--disable-image-metadata",    // 不在结果里写提示词和路径
            "-o", output,
        ];

        string Model(string id) => Path.Combine(modelDirectory, CartoonModelPackage.Files.First(f => f.Id == id).File);
    }
}
