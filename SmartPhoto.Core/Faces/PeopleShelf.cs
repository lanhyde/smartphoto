using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Faces;

/// <summary>人物页上排什么、怎么排（式样书 docs/design/people-pets.md 第 1、2 节）。</summary>
public static class PeopleShelf
{
    /// <summary>没起名字的人要有这么多张照片才显示。</summary>
    public const int MinPersonPhotos = 5;

    /// <summary>没起名字的宠物要有这么多张照片才显示（宠物分得没那么准，门槛高一点）。</summary>
    public const int MinPetPhotos = 8;

    public sealed record Shelf(IReadOnlyList<PersonSummary> People, IReadOnlyList<PersonSummary> Pets, IReadOnlyList<PersonSummary> Hidden);

    /// <summary>
    /// 够显示的：起了名字的（还有照片的）都显示，没起名字的要照片够多。起了名字的在前，各自按照片多少，平局按 id。
    /// 藏起来的单独一组放最下面（人在前、宠物在后）。
    /// </summary>
    public static Shelf Arrange(IEnumerable<PersonSummary> all)
    {
        var shown = all.Where(Shown).OrderBy(p => p.Name is null).ThenByDescending(p => p.Photos).ThenBy(p => p.Id).ToList();
        return new Shelf(
            shown.Where(p => !p.Hidden && p.Kind == FaceKind.Person).ToList(),
            shown.Where(p => !p.Hidden && p.Kind != FaceKind.Person).ToList(),
            shown.Where(p => p.Hidden).OrderBy(p => p.Kind != FaceKind.Person).ToList());
    }

    /// <summary>够不够在人物页上显示（不管藏没藏）。</summary>
    public static bool Shown(PersonSummary p) =>
        p.Photos > 0 && (p.Name is not null || p.Photos >= (p.Kind == FaceKind.Person ? MinPersonPhotos : MinPetPhotos));

    /// <summary>头像下面的字：名字和张数；没起名字的只有张数。</summary>
    public static (string? Name, string Count) Caption(PersonSummary p) => (p.Name, L($"{p.Photos:N0} 张"));

    /// <summary>「合并到…」能选的：同一类、不是自己、人物页上有的（藏起来的也算，排在后面）。起了名字的在前，照片多的在前。</summary>
    public static IReadOnlyList<PersonSummary> MergeTargets(IEnumerable<PersonSummary> all, PersonSummary from) =>
        all.Where(p => p.Kind == from.Kind && p.Id != from.Id && Shown(p))
           .OrderBy(p => p.Name is null).ThenBy(p => p.Hidden).ThenByDescending(p => p.Photos).ThenBy(p => p.Id).ToList();

    /// <summary>称呼：名字，或者「这个人」/「这只宠物」。</summary>
    public static string DisplayName(PersonSummary p) => p.Name ?? (p.Kind == FaceKind.Person ? L("此人物") : L("此宠物"));
}
