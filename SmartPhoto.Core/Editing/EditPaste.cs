using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Editing;

/// <summary>
/// 粘贴编辑（docs/design/copy-paste-edits.md）：把拷来的调节和滤镜套到一批照片 / 视频上，每张保留自己的裁剪、旋转、实况主照片、剪头尾。
/// </summary>
public static class EditPaste
{
    /// <param name="Applied">套上了的照片，和它们原来的配方（原来没编辑过是 null）：撤销时原样存回去。</param>
    /// <param name="Skipped">跳过的：配方是新版本程序写的，不能覆盖。</param>
    public sealed record Result(IReadOnlyList<(long Id, EditRecipe? Before)> Applied, int Skipped);

    /// <summary>
    /// 逐张读配方、套上、保存。调用方先去掉最近删除里的、图库外的。在后台线程调用。
    /// 视频之间粘贴时还带上转 90° 和翻转（docs/design/video-edit.md 第 10 节第 7 条）：<paramref name="fromVideo"/> = 拷的是视频，
    /// <paramref name="isVideo"/> 说哪些目标是视频（null = 都是照片）。照片和视频之间只粘调节和滤镜。剪头尾、裁剪、拉直从不粘。
    /// </summary>
    public static Result Apply(LibraryDatabase db, IReadOnlyCollection<long> ids, EditRecipe look, Func<long, bool>? isVideo = null, bool fromVideo = false)
    {
        var applied = new List<(long, EditRecipe?)>();
        int skipped = 0;
        foreach (var id in ids)
        {
            EditRecipe? before;
            try { before = db.GetEdit(id); }
            catch (Exception ex) when (ex is NotSupportedException or FormatException or System.Text.Json.JsonException)
            {
                skipped++;
                continue;
            }
            var mine = before ?? EditRecipe.Identity;
            bool targetIsVideo = isVideo?.Invoke(id) == true;
            var after = (fromVideo && targetIsVideo ? mine.WithLookAndTurnOf(look) : mine.WithLookOf(look)).Normalized();
            if (targetIsVideo) after = after with { Colorize = ColorizeSettings.None };   // 视频不上色（docs/design/colorize.md 第 1 节）
            if (before is not null && after == before.Normalized()) continue;   // 本来就一样
            if (before is null && after.IsIdentity) continue;
            db.SaveEdit(id, after);
            applied.Add((id, before));
        }
        return new Result(applied, skipped);
    }

    /// <summary>撤销：每张存回原来的配方（原来没编辑过就复原）。</summary>
    public static void Undo(LibraryDatabase db, Result result)
    {
        foreach (var (id, before) in result.Applied)
            db.SaveEdit(id, before ?? EditRecipe.Identity);
    }
}
