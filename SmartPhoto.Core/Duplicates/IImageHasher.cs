namespace SmartPhoto.Core.Duplicates;

/// <summary>
/// 重复分析要的两种像素计算。Core 不碰解码：Windows 上的实现在应用项目里（WIC），
/// 解出灰度后交给 <see cref="PerceptualHash"/> 和 <see cref="Sharpness"/>。
/// 实现必须线程安全（缩略图的工作线程和后台分析会同时调用）。
/// </summary>
public interface IImageHasher
{
    /// <summary>从缓存里的缩略图（JPEG，已经转正）算 pHash。</summary>
    Task<PerceptualHashResult> HashThumbnailAsync(string thumbnailPath, CancellationToken ct);

    /// <summary>把原图解码到长边 <see cref="Sharpness.SampleLongSide"/>，算清晰度。</summary>
    Task<double> MeasureSharpnessAsync(string originalPath, CancellationToken ct);
}
