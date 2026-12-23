using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SmartPhoto.Core;
using SmartPhoto.Core.Geo;

namespace SmartPhoto.ViewModels;

/// <summary>改地名面板打开时要的东西（docs/design/place-override.md 第 4 节）。</summary>
/// <param name="Current">现在显示的地名（几张不一样时 null）。</param>
/// <param name="Auto">按坐标算出来的地名（第一张有位置的；没有时 null）。</param>
/// <param name="AnyCustom">有改过地名的（显示「复原为自动地名」）。</param>
/// <param name="Located">有位置的张数（只有这些能改）。</param>
public sealed record PlaceNameContext(
    string? Current, string? Auto, bool AnyCustom, int Located, int Total,
    IReadOnlyList<(string Name, double Km)> Nearby, IReadOnlyList<string> Recent);

/// <summary>手动改地名（docs/design/place-override.md）。撤销和改日期 / 位置共用 <see cref="UndoDateLocationAsync"/>。</summary>
public sealed partial class MainViewModel
{
    public Task<PlaceNameContext> GetPlaceNameContextAsync(IReadOnlyCollection<long> ids) => Task.Run(() =>
    {
        var db = _library.Database;
        var geo = _library.Geocoder;
        var states = db.GetDateLocation(ids);
        var located = states.Where(s => s.Latitude is not null && s.Longitude is not null).ToList();
        string? AutoOf(DateLocationState s) =>
            geo is not null && geo.Lookup(s.Latitude!.Value, s.Longitude!.Value) is >= 0 and var i ? geo.Names[i] : null;
        var shown = located.Select(s => s.UserPlace ?? AutoOf(s)).Distinct().ToList();
        string? auto = located.Count > 0 ? AutoOf(located[0]) : null;
        IReadOnlyList<(string, double)> nearby = geo is not null && located.Count > 0
            ? [.. geo.Nearby(located[0].Latitude!.Value, located[0].Longitude!.Value).Select(n => (geo.Names[n.Place], n.Km))]
            : [];
        return new PlaceNameContext(shown.Count == 1 ? shown[0] : null, auto, located.Any(s => s.UserPlace is not null),
            located.Count, states.Count, nearby, db.GetRecentUserPlaces(8));
    });

    /// <summary>
    /// 改地名（<paramref name="name"/> 为 null / 空 = 复原为自动地名）。没有位置的照片跳过；
    /// 名字和这张照片自己的自动地名一样时不存（就是复原）。
    /// 返回改之前的状态（撤销用 <see cref="UndoDateLocationAsync"/>）和真正改了的张数（0 时什么都没动）。
    /// </summary>
    public async Task<(IReadOnlyList<DateLocationState> Before, int Changed)> SetPlaceNameAsync(IReadOnlyCollection<long> ids, string? name)
    {
        name = PlaceNameTable.Normalize(name);
        var (before, targets) = await Task.Run(() =>
        {
            var geo = _library.Geocoder;
            var states = _library.Database.GetDateLocation(ids);
            var changes = new List<(long, string?)>();
            var changed = new List<DateLocationState>();
            foreach (var s in states)
            {
                if (s.Latitude is not { } lat || s.Longitude is not { } lon) continue;
                string? auto = geo is not null && geo.Lookup(lat, lon) is >= 0 and var i ? geo.Names[i] : null;
                var target = name == auto ? null : name;
                if (target == s.UserPlace) continue;
                changes.Add((s.Id, target));
                changed.Add(s);
            }
            if (changes.Count > 0) _library.Database.SetUserPlaces(changes);
            return ((IReadOnlyList<DateLocationState>)changed, changes.Count);
        });
        if (targets > 0) await RefreshPhotosAsync();
        return (before, targets);
    }
}
