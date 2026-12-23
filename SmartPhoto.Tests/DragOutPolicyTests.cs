using SmartPhoto.Core.Editing;
using SmartPhoto.Core.Metadata;

namespace SmartPhoto.Tests;

/// <summary>拖出到其他程序（docs/design/drag-out.md）：哪些要渲染、哪些给原文件。</summary>
public sealed class DragOutPolicyTests
{
    private static readonly EditRecipe Edited = new() { Adjust = new Adjustments { Exposure = 0.2 } };

    [Fact]
    public void Untouched_GivesTheOriginal() => Assert.False(DragOutPolicy.NeedsRender(false, null, null));

    [Fact]
    public void IdentityRecipe_GivesTheOriginal() => Assert.False(DragOutPolicy.NeedsRender(false, EditRecipe.Identity, null));

    [Fact]
    public void Edited_IsRendered() => Assert.True(DragOutPolicy.NeedsRender(false, Edited, null));

    [Fact]
    public void ChangedDateOrLocation_IsRendered()
    {
        Assert.True(DragOutPolicy.NeedsRender(false, null, new ExifOverrides(TakenAt: new DateTime(2001, 1, 1))));
        Assert.True(DragOutPolicy.NeedsRender(false, null, new ExifOverrides(RemoveLocation: true)));
        Assert.False(DragOutPolicy.NeedsRender(false, null, new ExifOverrides()));
    }

    [Fact]
    public void Videos_AreRenderedOnlyWhenTheVideoItselfChanged()
    {
        // 只改了日期：给原文件
        Assert.False(DragOutPolicy.NeedsRender(true, null, new ExifOverrides(TakenAt: new DateTime(2001, 1, 1))));
        // 照片上才有用的（主照片选帧）：视频上不算
        Assert.False(DragOutPolicy.NeedsRender(true, EditRecipe.Identity with { KeyFrameMs = 500 }, null));
        Assert.True(DragOutPolicy.NeedsRender(true, Edited, null));
        Assert.True(DragOutPolicy.NeedsRender(true, EditRecipe.Identity with { Video = new VideoSettings { TrimStartMs = 1000 } }, null));
        Assert.True(DragOutPolicy.NeedsRender(true, EditRecipe.Identity with { Video = new VideoSettings { Muted = true } }, null));
    }
}
