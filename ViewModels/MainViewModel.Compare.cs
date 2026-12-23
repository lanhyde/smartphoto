using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SmartPhoto.Core.Duplicates;

namespace SmartPhoto.ViewModels;

/// <summary>对比视图（docs/design/compare.md）要的数据。</summary>
public sealed partial class MainViewModel
{
    private static readonly IImageHasher s_compareHasher = new Imaging.WicImageHasher();

    /// <summary>对比的几张：按 <paramref name="ids"/> 的顺序；视频、已经删掉的不在里面。</summary>
    public async Task<IReadOnlyList<DuplicateCandidate>> GetComparePhotosAsync(IReadOnlyList<long> ids)
    {
        var rows = await Task.Run(() => _library.Database.GetDuplicateCandidates(ids));
        var byId = rows.Where(r => !r.IsVideo).ToDictionary(r => r.Id);
        return ids.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    /// <summary>
    /// 还没算过清晰度的当场算（和重复项同一种算法、同一列，算完存起来），返回每张的分数（算不了的不在里面）。
    /// 网盘「仅在线」的不算（会把原图下载下来）。
    /// </summary>
    public async Task<IReadOnlyDictionary<long, double>> MeasureCompareSharpnessAsync(IReadOnlyList<DuplicateCandidate> photos, CancellationToken ct)
    {
        var scores = new Dictionary<long, double>();
        var measured = new List<(long, double)>();
        foreach (var p in photos)
        {
            if (p.Sharpness is { } s) { scores[p.Id] = s; continue; }
            try
            {
                if (DuplicateAnalyzer.IsOnlineOnly(p.FullPath)) continue;
                double v = await s_compareHasher.MeasureSharpnessAsync(p.FullPath, ct);
                scores[p.Id] = v;
                measured.Add((p.Id, v));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { }
        }
        if (measured.Count > 0) await Task.Run(() => _library.Database.SetSharpness(measured), CancellationToken.None);
        return scores;
    }
}
