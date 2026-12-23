using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Memories;

/// <summary>
/// 给回忆的候选照片补算清晰度（docs/design/memories.md 第 4 节）。和重复项「相似」组用的是同一种算法、同一列
/// （<c>photos.sharpness</c>：原图缩到 1024 的拉普拉斯方差），排名才能放在一起比。一张 JPEG 约 0.2 秒、HEIC 约 0.6 秒，所以在后台慢慢做。
/// 网盘「仅在线」的不算（会把原图下载下来）。
/// </summary>
public static class MemorySharpness
{
    private const int WriteBatch = 50;

    /// <param name="targets">要算的照片（已经有清晰度的跳过）。</param>
    /// <param name="failed">算不了的 id（读不了、仅在线）：记下来，下次跳过。调用方保管。</param>
    /// <param name="beforeEach">每张之前调用（第几张、一共几张）：暂停、报进度用。</param>
    /// <returns>这次算出来的张数。</returns>
    public static async Task<int> FillAsync(LibraryDatabase db, IImageHasher hasher, IEnumerable<DuplicateCandidate> targets,
        ISet<long> failed, Func<int, int, Task>? beforeEach, CancellationToken ct)
    {
        var todo = targets.Where(t => t.Sharpness is null && !t.IsVideo && !failed.Contains(t.Id)).DistinctBy(t => t.Id).ToList();
        var batch = new List<(long, double)>();
        int measured = 0;
        for (int i = 0; i < todo.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (beforeEach is not null) await beforeEach(i, todo.Count).ConfigureAwait(false);
            var t = todo[i];
            try
            {
                if (DuplicateAnalyzer.IsOnlineOnly(t.FullPath)) { failed.Add(t.Id); continue; }
                batch.Add((t.Id, await hasher.MeasureSharpnessAsync(t.FullPath, ct).ConfigureAwait(false)));
                measured++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { failed.Add(t.Id); }
            if (batch.Count >= WriteBatch) { db.SetSharpness(batch); batch.Clear(); }
        }
        db.SetSharpness(batch);
        return measured;
    }

    /// <summary>精选的输入：重复项的候选（尺寸、收藏、编辑、pHash、清晰度）+ 文字识别的字数和面积 + 是不是实况。</summary>
    public static CuratePhoto ToCuratePhoto(DuplicateCandidate c, (int Chars, double Area) text, bool isLive) => new(
        c.Id, c.TakenAt, c.IsFavorite, c.IsEdited, isLive, c.Width ?? 0, c.Height ?? 0, c.Sharpness,
        c.PhashState == PhashState.Ready ? c.Phash : null, c.PhashState == PhashState.NotComparable,
        text.Chars, text.Area);
}
