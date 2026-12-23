namespace SmartPhoto.Core.Thumbnails;

/// <summary>
/// 把一张原图解码、缩小并写成 JPEG 缩略图。Core 不依赖具体解码库，
/// Windows 上的实现在界面项目里（WIC / Windows.Graphics.Imaging）。
/// 实现必须线程安全，会被多个工作线程同时调用。
/// </summary>
public interface IThumbnailEncoder
{
    /// <param name="sourcePath">原图路径</param>
    /// <param name="destinationPath">输出 JPEG 路径（调用方负责原子替换）</param>
    /// <param name="targetShortSide">缩小到短边等于这个值（不放大）</param>
    /// <param name="maxLongSide">长边上限，防止全景图的缩略图过大</param>
    /// <param name="recipe">编辑配方（没编辑过为 null）：按配方渲染后再缩小，短边对应的是编辑后的画面</param>
    /// <param name="liveVideoPath">实况照片的视频（配方选了视频帧当主照片时才用到）</param>
    /// <returns>缩略图的实际像素尺寸（已按 EXIF 方向转正）</returns>
    Task<(int Width, int Height)> CreateThumbnailAsync(
        string sourcePath, string destinationPath, int targetShortSide, int maxLongSide,
        Editing.EditRecipe? recipe, string? liveVideoPath, CancellationToken ct);
}
