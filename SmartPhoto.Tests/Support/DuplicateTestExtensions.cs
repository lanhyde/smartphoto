using SmartPhoto.Core;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Storage;

namespace SmartPhoto.Tests.Support;

public static class DuplicateTestExtensions
{
    /// <summary>测试里只关心粗哈希时用：细哈希都是 0。</summary>
    public static void SetPerceptualHashes(this LibraryDatabase db, IReadOnlyList<(long Id, PhashState State, ulong Hash)> results) =>
        db.SetPerceptualHashes(results.Select(r => (r.Id, r.State, new PerceptualHashResult(r.Hash, default, r.State == PhashState.Ready))).ToList());
}
