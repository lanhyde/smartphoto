using SmartPhoto.Core.Faces;

namespace SmartPhoto.Core.Memories;

/// <summary>
/// 一个起了名字、没藏起来的人 / 宠物（docs/design/person-memories.md 第 3 节）。
/// <see cref="FaceShares"/>：这个人出现的照片 → 脸框宽度占画面宽度的比例（0–1；一张里有两个框时取大的）。
/// </summary>
public sealed record PersonMemorySubject(long PersonId, FaceKind Kind, string Name, IReadOnlyDictionary<long, double> FaceShares);

/// <summary>
/// 人物回忆（docs/design/person-memories.md）：每个起了名字、没藏起来的人 / 宠物一段，候选是他 / 它出现的全部照片
/// （不含视频、截屏）。和别的回忆不同，没有真的拍摄时间的照片也算（时间只用来排顺序）；标题里的年份只按有真的时间的照片算。
/// </summary>
public static class PersonMemoryFinder
{
    /// <summary>候选至少这么多张才出（精选后还要 ≥ <see cref="MemoryCurator.MinPhotos"/>）。</summary>
    public const int MinCandidates = 12;

    /// <param name="photos">图库里看得到的照片（找别的回忆用的那一份），按 id 查。</param>
    public static IReadOnlyList<Memory> Find(IReadOnlyList<PersonMemorySubject> subjects, IReadOnlyDictionary<long, MemoryPhoto> photos)
    {
        var result = new List<Memory>();
        foreach (var s in subjects.OrderBy(s => s.PersonId))
        {
            var name = s.Name.Trim();
            if (name.Length == 0) continue;
            var members = s.FaceShares.Keys
                .Select(id => photos.GetValueOrDefault(id))
                .OfType<MemoryPhoto>()
                .Where(p => !p.IsVideo && !p.IsScreenshot)
                .OrderBy(p => p.TakenAt).ThenBy(p => p.Id)
                .ToList();
            if (members.Count < MinCandidates) continue;
            var real = members.Where(p => p.HasRealTime).ToList();
            var timed = real.Count > 0 ? real : members;
            int? first = real.Count > 0 ? real[0].TakenAt.Year : null;
            int? last = real.Count > 0 ? real[^1].TakenAt.Year : null;
            result.Add(new Memory($"person:{s.PersonId}", s.Kind == FaceKind.Person ? MemoryKind.Person : MemoryKind.Pet,
                timed[0].TakenAt, timed[^1].TakenAt, MemoryTitles.Person(name, first, last), null,
                members.Select(p => p.Id).ToList()));
        }
        return result;
    }

    public static bool IsPersonKind(MemoryKind kind) => kind is MemoryKind.Person or MemoryKind.Pet;

    /// <summary>
    /// 两个人常在同一张合影里（脸都大），各自精选出来的封面会是同一张：回忆页上两张卡片一模一样。
    /// 照片多的人先定，后面的人封面被用过了就换成自己精选里没用过的：横图先，脸大的先。都用过了就不换。
    /// </summary>
    /// <param name="faceShares">回忆 id → 这个人每张照片的脸的大小。</param>
    public static IReadOnlyList<Storage.StoredMemory> DistinctCovers(IReadOnlyList<Storage.StoredMemory> memories,
        Func<string, IReadOnlyDictionary<long, double>?> faceShares, Func<long, bool> isLandscape)
    {
        var used = new HashSet<long>();
        var replaced = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var m in memories.Where(m => IsPersonKind(m.Kind)).OrderByDescending(m => m.Candidates).ThenBy(m => m.Id, StringComparer.Ordinal))
        {
            if (m.CoverId is not { } cover) continue;
            if (used.Contains(cover))
            {
                var shares = faceShares(m.Id);
                var other = m.PhotoIds.Where(id => !used.Contains(id))
                    .OrderByDescending(isLandscape).ThenByDescending(id => shares?.GetValueOrDefault(id) ?? 0).ThenBy(id => id)
                    .Select(id => (long?)id).FirstOrDefault();
                if (other is { } o) { replaced[m.Id] = o; cover = o; }
            }
            used.Add(cover);
        }
        return replaced.Count == 0 ? memories
            : memories.Select(m => replaced.TryGetValue(m.Id, out var c) ? m with { CoverId = c } : m).ToList();
    }
}
