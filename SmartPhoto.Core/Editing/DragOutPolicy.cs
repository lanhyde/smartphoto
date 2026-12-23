using SmartPhoto.Core.Metadata;

namespace SmartPhoto.Core.Editing;

/// <summary>拖出到其他程序（docs/design/drag-out.md）：哪些照片要先渲染成 JPEG，哪些直接给原文件。</summary>
public static class DragOutPolicy
{
    /// <summary>
    /// 编辑过、或者改过拍摄时间 / 位置的照片要渲染（拖出去的是看到的样子、带着改过的时间）；没改过的给原文件。
    /// 视频：剪过、转裁调色滤镜改过、去掉了声音的要重新做（docs/design/video-edit.md 第 7 节）；只改了日期位置的给原文件（不为这个重新编码）。
    /// </summary>
    public static bool NeedsRender(bool isVideo, EditRecipe? recipe, ExifOverrides? overrides) =>
        isVideo ? recipe?.ForVideo() is { IsIdentity: false }
                : recipe is { IsIdentity: false } || overrides is { HasChanges: true };
}
