using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SmartPhoto.Core;
using SmartPhoto.Core.Geo;
using SmartPhoto.Core.Scanning;

namespace SmartPhoto.ViewModels;

/// <summary>修改拍摄日期和位置（式样书 docs/design/date-location.md）。每次改动都返回改之前的状态，用来撤销。</summary>
public sealed partial class MainViewModel
{
    /// <summary>地名搜索索引（Assets/geo/search.bin.gz，约 2 MB），第一次搜索时读。</summary>
    private static readonly Lazy<PlaceSearch?> s_placeSearch = new(
        () => PlaceSearch.TryLoad(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "geo", "search.bin.gz")), isThreadSafe: true);

    /// <summary>搜地名（「调整位置」面板；后台线程调用）。索引读不了时没有结果。</summary>
    public IReadOnlyList<PlaceSearch.Match> SearchPlaces(string query, int max) => s_placeSearch.Value?.Search(query, max) ?? [];

    /// <summary>坐标附近的地名（和时间线、大图显示的一样）；附近没有地名时 null。</summary>
    public string? PlaceNameAt(double latitude, double longitude)
    {
        var geo = _library.Geocoder;
        return geo is not null && geo.Lookup(latitude, longitude) is >= 0 and var i ? geo.Names[i] : null;
    }

    /// <summary>这些照片现在的日期和位置（后台线程调用也可以）。</summary>
    public IReadOnlyList<DateLocationState> GetDateLocation(IEnumerable<long> ids) => _library.Database.GetDateLocation(ids);

    /// <summary>改拍摄时间。返回改之前的状态（撤销用）。</summary>
    public async Task<IReadOnlyList<DateLocationState>> SetTakenAtAsync(IReadOnlyList<(long Id, DateTime TakenAt)> values)
    {
        var before = await Task.Run(() =>
        {
            var b = _library.Database.GetDateLocation(values.Select(v => v.Id));
            _library.Database.SetUserTakenAt(values);
            return b;
        });
        await RefreshPhotosAsync();
        return before;
    }

    /// <summary>改位置；<paramref name="location"/> 为 null 表示删除位置。返回改之前的状态。</summary>
    public async Task<IReadOnlyList<DateLocationState>> SetLocationAsync(IReadOnlyCollection<long> ids, (double Latitude, double Longitude)? location)
    {
        var before = await Task.Run(() =>
        {
            var b = _library.Database.GetDateLocation(ids);
            _library.Database.SetUserLocation(ids, location);
            return b;
        });
        await RefreshPhotosAsync();
        return before;
    }

    /// <summary>复原为文件里的日期 / 位置：清掉用户值，马上重读文件。返回改之前的状态。</summary>
    public async Task<IReadOnlyList<DateLocationState>> RevertDateLocationAsync(IReadOnlyCollection<long> ids, bool date, bool location)
    {
        var before = await Task.Run(() =>
        {
            var db = _library.Database;
            var b = db.GetDateLocation(ids);
            var records = new List<PhotoFileRecord>();
            foreach (var f in db.ClearUserDateLocation(ids, date, location))
            {
                try
                {
                    if (LibraryScanner.ReadRecord(f.FolderId, f.FolderPath, f.RelativePath, f.Format) is { } rec) records.Add(rec);
                }
                catch (Exception) { }   // 读不到的（盘没插着之类）下次扫描会重读
            }
            db.UpsertPhotos(records);
            return b;
        });
        await RefreshPhotosAsync();
        return before;
    }

    // ---------------- 按时间补位置（docs/design/date-location.md 3.5） ----------------

    /// <summary>补位置建议，按「哪天 + 补到哪里」分组（新的日子在前）。后台线程计算。</summary>
    public Task<IReadOnlyList<LocationSuggestionGroup>> GetLocationSuggestionsAsync() => Task.Run(() =>
    {
        var (candidates, references) = _library.Database.GetLocationSuggestionInputs();
        var suggestions = LocationSuggester.Suggest(candidates, references, LocationSuggester.DefaultWindow);
        return LocationSuggester.Group(suggestions, PlaceNameAt);
    });

    /// <summary>有多少张可以按时间补上位置（地图页顶部的入口）。</summary>
    public Task<int> CountLocationSuggestionsAsync() => Task.Run(() =>
    {
        var (candidates, references) = _library.Database.GetLocationSuggestionInputs();
        return LocationSuggester.Suggest(candidates, references, LocationSuggester.DefaultWindow).Count;
    });

    /// <summary>补上这些建议。返回改之前的状态（撤销用 <see cref="UndoDateLocationAsync"/>）。</summary>
    public async Task<IReadOnlyList<DateLocationState>> ApplyLocationSuggestionsAsync(IReadOnlyCollection<LocationSuggestion> items)
    {
        var before = await Task.Run(() =>
        {
            var b = _library.Database.GetDateLocation(items.Select(i => i.PhotoId));
            _library.Database.SetSuggestedLocations(items.Select(i => (i.PhotoId, i.Latitude, i.Longitude)));
            return b;
        });
        await RefreshPhotosAsync();
        return before;
    }

    /// <summary>跳过这些照片的建议，以后不再提示；<paramref name="skip"/> = false 是撤销跳过。</summary>
    public Task SkipLocationSuggestionsAsync(IReadOnlyCollection<long> ids, bool skip) =>
        Task.Run(() => _library.Database.SetLocationSuggestionsSkipped(ids, skip));

    /// <summary>撤销：把改之前的状态原样写回。</summary>
    public async Task UndoDateLocationAsync(IReadOnlyList<DateLocationState> before)
    {
        await Task.Run(() => _library.Database.RestoreDateLocation(before));
        await RefreshPhotosAsync();
    }
}
