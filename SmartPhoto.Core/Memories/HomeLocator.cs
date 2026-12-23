namespace SmartPhoto.Core.Memories;

/// <summary>
/// 定「家」（docs/design/memories.md 第 3 节「旅行」）：带位置的照片最多的那个 0.1° 格子（约 10 km），
/// 返回格子里照片的平均位置。带位置的照片太少时不定（返回 null，不出旅行）。
/// </summary>
public static class HomeLocator
{
    /// <summary>至少要有这么多张带位置的照片才定「家」。</summary>
    public const int MinLocatedPhotos = 20;

    public static GeoPoint? Find(IEnumerable<MemoryPhoto> photos)
    {
        var located = photos.Where(p => p.HasLocation).ToList();
        if (located.Count < MinLocatedPhotos) return null;
        var cell = located
            .GroupBy(p => (Math.Round(p.Lat!.Value, 1), Math.Round(p.Lon!.Value, 1)))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)   // 一样多时结果固定
            .First();
        return new GeoPoint(cell.Average(p => p.Lat!.Value), cell.Average(p => p.Lon!.Value));
    }
}
