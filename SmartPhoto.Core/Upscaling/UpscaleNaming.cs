namespace SmartPhoto.Core.Upscaling;

/// <summary>放大的照片的文件名：「原名_2x.jpg」「原名_4x.jpg」。规则在 <see cref="DerivedNaming"/>，和卡通化共用。</summary>
public static class UpscaleNaming
{
    /// <summary>存在原图旁边的完整路径，不和已有的文件重名。</summary>
    public static string UniquePath(string sourcePath, int scale, Func<string, bool>? exists = null)
    {
        if (!UpscalePlanner.IsSupportedScale(scale)) throw new ArgumentOutOfRangeException(nameof(scale));
        return DerivedNaming.UniquePath(sourcePath, $"_{scale}x", exists);
    }

    /// <inheritdoc cref="DerivedNaming.SourceStem"/>
    public static string? SourceStem(string stem) => DerivedNaming.SourceStem(stem);
}
