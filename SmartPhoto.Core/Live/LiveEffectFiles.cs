using System.Security.Cryptography;
using System.Text;
using SmartPhoto.Core.Editing;

namespace SmartPhoto.Core.Live;

/// <summary>
/// 实况效果缓存文件的名字（docs/design/live-effects.md 第 8 节）：<c>&lt;视频路径的哈希&gt;_&lt;效果&gt;_&lt;内容的哈希&gt;.mp4 / .png</c>。
/// <list type="bullet">
/// <item>视频路径的哈希：照片删掉、移进私密相册时按它删这个视频的全部效果文件（<see cref="AllOf"/>）。</item>
/// <item>内容的哈希：视频的大小、修改时间、<see cref="AlgorithmVersion"/>；循环、来回还有套的编辑（裁剪、旋转、调色、滤镜）。
///   改了编辑就是另一个文件；主照片那一帧、修补、效果本身不影响小视频的画面，不算。长曝光不套编辑（它是原图），不算配方。</item>
/// </list>
/// </summary>
public static class LiveEffectFiles
{
    /// <summary>算法改了（对齐、循环点、编码）就加 1：旧文件的名字对不上，自然重做。</summary>
    public const int AlgorithmVersion = 1;

    /// <summary>这个效果的文件名；实况（原样）没有文件，返回 null。</summary>
    public static string? NameFor(string videoPath, long size, long modifiedTicks, LiveEffect effect, EditRecipe recipe)
    {
        string content = $"{size}|{modifiedTicks}|v{AlgorithmVersion}";
        switch (effect)
        {
            case LiveEffect.LongExposure:
                return $"{SameEffect(videoPath, effect)}{Hash(content)}.png";
            case LiveEffect.Loop or LiveEffect.Bounce:
                return $"{SameEffect(videoPath, effect)}{Hash(content + "|" + EditRecipeJson.Serialize(ClipLook(recipe)))}.mp4";
            default:
                return null;
        }
    }

    /// <summary>小视频套的编辑：配方去掉主照片那一帧、修补和效果。</summary>
    public static EditRecipe ClipLook(EditRecipe recipe) =>
        recipe with { KeyFrameMs = null, Retouch = RetouchSettings.None, LiveEffect = LiveEffect.Live };

    /// <summary>这个视频这个效果的所有文件（做了新的就删旧的）：文件名的开头。</summary>
    public static string SameEffect(string videoPath, LiveEffect effect) => $"{PathHash(videoPath)}_{LiveEffects.Name(effect)}_";

    /// <summary>这个视频的所有效果文件：文件名的开头。</summary>
    public static string AllOf(string videoPath) => PathHash(videoPath) + "_";

    /// <summary>路径不分大小写（Windows）。</summary>
    private static string PathHash(string videoPath) => Hash(Path.GetFullPath(videoPath).ToLowerInvariant());

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)), 0, 8).ToLowerInvariant();
}
