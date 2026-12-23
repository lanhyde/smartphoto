using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Memories;
using SmartPhoto.Core.Music;
using SmartPhoto.Core.Storage;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>人物回忆（docs/design/person-memories.md）：找、精选（脸大的优先、按日子铺开）、标题、回忆页、后台。</summary>
public sealed class PersonMemoryTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private int _serial;
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime s_today = new(2026, 12, 2);

    public PersonMemoryTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    // ---------------- 找 ----------------

    private static Dictionary<long, MemoryPhoto> Photos(int count, Func<int, DateTime> time, Func<int, bool>? real = null) =>
        Enumerable.Range(1, count).ToDictionary(i => (long)i, i => new MemoryPhoto(i, time(i), real?.Invoke(i) ?? true));

    private static PersonMemorySubject Subject(long id, string name, IEnumerable<long> photos, FaceKind kind = FaceKind.Person) =>
        new(id, kind, name, photos.ToDictionary(p => p, _ => 0.1));

    [Fact]
    public void Find_OneMemoryPerSubject_TitleWithYears_StableId()
    {
        var photos = Photos(40, i => new DateTime(2015 + i % 3, 3, 1).AddDays(i));
        var found = PersonMemoryFinder.Find(
            [Subject(7, " 小明 ", Enumerable.Range(1, 20).Select(i => (long)i)), Subject(9, "豆豆", Enumerable.Range(21, 12).Select(i => (long)i), FaceKind.Cat)],
            photos);
        Assert.Equal(2, found.Count);
        var m = found.Single(f => f.Id == "person:7");
        Assert.Equal(MemoryKind.Person, m.Kind);
        Assert.Equal("小明 · 2015–2017年", m.Title);             // 名字去掉空白
        Assert.Equal(20, m.CandidateIds.Count);
        Assert.Equal(m.CandidateIds.OrderBy(id => photos[id].TakenAt).ThenBy(id => id), m.CandidateIds);   // 按时间
        Assert.Null(m.Place);
        Assert.Equal(MemoryKind.Pet, found.Single(f => f.Id == "person:9").Kind);
    }

    [Fact]
    public void Find_TooFewOrOnlyVideosAndScreenshots_NoMemory()
    {
        var photos = Photos(20, i => new DateTime(2020, 1, 1).AddDays(i));
        photos[1] = photos[1] with { IsVideo = true };
        photos[2] = photos[2] with { IsScreenshot = true };
        // 12 张里两张不算（视频、截屏）、一张不在图库里 → 9 张，不够
        var ids = Enumerable.Range(1, 11).Select(i => (long)i).Append(999).ToList();
        Assert.Empty(PersonMemoryFinder.Find([Subject(1, "a", ids)], photos));
        Assert.Single(PersonMemoryFinder.Find([Subject(1, "a", Enumerable.Range(1, 14).Select(i => (long)i))], photos));
        Assert.Empty(PersonMemoryFinder.Find([Subject(1, "  ", Enumerable.Range(1, 14).Select(i => (long)i))], photos));
    }

    [Fact]
    public void Find_PhotosWithoutRealTimeCount_ButYearsOnlyFromRealOnes()
    {
        // 没有真的拍摄时间的（聊天软件存下来的）算候选，但年份不看它们的时间（文件时间 2024 年）
        var photos = Photos(20, i => i <= 10 ? new DateTime(2018, 5, i) : new DateTime(2024, 1, i), i => i <= 10);
        var m = Assert.Single(PersonMemoryFinder.Find([Subject(3, "人", photos.Keys)], photos));
        Assert.Equal(20, m.CandidateIds.Count);
        Assert.Equal("人 · 2018年", m.Title);
        Assert.Equal(new DateTime(2018, 5, 1), m.Start);
        Assert.Equal(new DateTime(2018, 5, 10), m.End);

        var none = Photos(15, i => new DateTime(2024, 1, i), _ => false);
        Assert.Equal("人", Assert.Single(PersonMemoryFinder.Find([Subject(3, "人", none.Keys)], none)).Title);
    }

    [Fact]
    public void Titles()
    {
        Assert.Equal("小明 · 2015–2026年", MemoryTitles.Person("小明", 2015, 2026));
        Assert.Equal("豆豆 · 2026年", MemoryTitles.Person("豆豆", 2026, 2026));
        Assert.Equal("豆豆", MemoryTitles.Person("豆豆", null, null));
        Assert.Equal(("小明", "2015–2026年 · 20 张"), MemoryShelf.CardText(Stored("person:1", MemoryKind.Person, 20) with { Title = "小明 · 2015–2026年" }));
        Assert.Equal(MusicMood.Warm, MusicLibrary.DefaultMood(new Memory("person:1", MemoryKind.Person, default, default, "", null, []), []));
        Assert.Equal(MusicMood.Cheerful, MusicLibrary.DefaultMood(new Memory("person:2", MemoryKind.Pet, default, default, "", null, []), []));
    }

    // ---------------- 精选 ----------------

    [Fact]
    public void Curate_BigFacesPreferred_CoverIsBiggestFaceLandscape()
    {
        Assert.Equal(0, MemoryCurator.FaceBonus(0));
        Assert.Equal(0, MemoryCurator.FaceBonus(0.05));
        Assert.Equal(0.5, MemoryCurator.FaceBonus(0.10), 6);
        Assert.Equal(1, MemoryCurator.FaceBonus(0.4));

        // 一天里每小时一张，一半是合影里的小脸、一半是特写；只挑 5 张
        var photos = Enumerable.Range(0, 20).Select(i => new CuratePhoto(i + 1, new DateTime(2020, 1, 1).AddDays(i / 2).AddHours(i),
            Width: 4000, Height: 3000, FaceShare: i % 2 == 0 ? 0.02 : 0.3)).ToList();
        var curated = MemoryCurator.Curate(photos, null, new MemoryCurator.Options { TargetCount = 5, ForPerson = true });
        Assert.Equal(5, curated.PhotoIds.Count);
        Assert.All(curated.PhotoIds, id => Assert.Equal(0, id % 2));   // id 偶数 = 特写（i 奇数）

        var withCover = photos.Select(p => p.Id == 8 ? p with { FaceShare = 0.6 } : p).ToList();
        Assert.Equal(8, MemoryCurator.Curate(withCover, null, new MemoryCurator.Options { TargetCount = 10, ForPerson = true }).CoverId);
    }

    [Fact]
    public void Curate_ForPerson_SpreadsByDay_EveryPeriodGetsPhotos()
    {
        // 2015 年一天 3 张、2019 年一天 3 张、2026 年一天 40 张（时间按年平均分的话 2026 年几乎占满）
        var photos = new List<CuratePhoto>();
        long id = 1;
        foreach (var (day, n) in new[] { (new DateTime(2015, 3, 1), 3), (new DateTime(2019, 7, 1), 3), (new DateTime(2026, 5, 1), 40) })
            for (int i = 0; i < n; i++) photos.Add(new CuratePhoto(id++, day.AddHours(8).AddMinutes(5 * i), Width: 4000, Height: 3000));
        // 2015、2019 那两天的照片分低一点（竖图），按分数补的话挑不到
        photos = photos.Select(p => p.TakenAt.Year < 2026 ? p with { Width = 3000, Height = 4000 } : p).ToList();

        var picked = MemoryCurator.Curate(photos, null, new MemoryCurator.Options { TargetCount = 6, ForPerson = true }).PhotoIds
            .Select(i => photos.Single(p => p.Id == i).TakenAt.Year).ToList();
        Assert.Equal(6, picked.Count);
        Assert.Contains(2015, picked);
        Assert.Contains(2019, picked);

        // 日子比名额多：按日子的先后平均分，开头结尾都有
        var many = Enumerable.Range(0, 30).Select(i => new CuratePhoto(i + 1, new DateTime(2010, 1, 1).AddDays(i * i), Width: 4000, Height: 3000)).ToList();
        var spread = MemoryCurator.Curate(many, null, new MemoryCurator.Options { TargetCount = 5, ForPerson = true }).PhotoIds;
        Assert.Equal(5, spread.Count);
        Assert.Contains(1L, spread);
        Assert.Contains(spread, i => i >= 25);
    }

    // ---------------- 回忆页 ----------------

    private static StoredMemory Stored(string id, MemoryKind kind, int candidates, DateTime? start = null) =>
        new(id, kind, start ?? new DateTime(2019, 1, 1), (start ?? new DateTime(2019, 1, 1)).AddDays(1), id, null, 1,
            Enumerable.Range(1, 20).Select(i => (long)i).ToList(), candidates, MusicMood.Warm, null, "h", DateTime.UtcNow);

    [Fact]
    public void Shelf_PeopleSectionAfterTrips_PeopleBeforePets_ByPhotoCount()
    {
        var lib = new List<StoredMemory>
        {
            Stored("trip:a", MemoryKind.Trip, 50),
            Stored("event:a", MemoryKind.Event, 30),
            Stored("person:3", MemoryKind.Pet, 90),
            Stored("person:1", MemoryKind.Person, 20),
            Stored("person:2", MemoryKind.Person, 60),
        };
        var sections = MemoryShelf.Sections(lib);
        Assert.Equal(["旅行", "人物与宠物", "事件"], sections.Select(s => s.Title));
        Assert.Equal(["person:2", "person:1", "person:3"], sections[1].Memories.Select(m => m.Id));
    }

    [Fact]
    public void Recommend_AtMostOnePersonMemory_SameAllDay()
    {
        var lib = Enumerable.Range(1, 8).Select(i => Stored($"person:{i}", MemoryKind.Person, 20 + i))
            .Append(Stored("event:old", MemoryKind.Event, 30)).ToList();
        for (int d = 0; d < 20; d++)
        {
            var rec = MemoryShelf.Recommend(lib, s_today.AddDays(d));
            Assert.Single(rec, m => PersonMemoryFinder.IsPersonKind(m.Kind));
            Assert.Equal(rec.Select(m => m.Id), MemoryShelf.Recommend(lib, s_today.AddDays(d).AddHours(12)).Select(m => m.Id));
        }
        var picks = Enumerable.Range(0, 30).Select(d => MemoryShelf.Recommend(lib, s_today.AddDays(d)).Single(m => m.Kind == MemoryKind.Person).Id).ToHashSet();
        Assert.True(picks.Count > 1);                          // 每天换
    }

    [Fact]
    public void DistinctCovers_SecondPersonInSameGroupPhotoGetsAnotherCover()
    {
        var a = Stored("person:1", MemoryKind.Person, 60) with { CoverId = 5 };
        var b = Stored("person:2", MemoryKind.Person, 20) with { CoverId = 5 };   // 同一张合影
        var ev = Stored("event:x", MemoryKind.Event, 30) with { CoverId = 5 };     // 别的回忆不管
        var shares = new Dictionary<long, double> { [3] = 0.4, [7] = 0.2, [9] = 0.5 };
        var result = PersonMemoryFinder.DistinctCovers([b, ev, a], _ => shares, id => id != 9);   // 9 是竖图
        Assert.Equal(5, result.Single(m => m.Id == "person:1").CoverId);              // 照片多的先定
        Assert.Equal(3, result.Single(m => m.Id == "person:2").CoverId);              // 横图里脸最大的
        Assert.Equal(5, result.Single(m => m.Id == "event:x").CoverId);
        Assert.Same(a, PersonMemoryFinder.DistinctCovers([a], _ => shares, _ => true)[0]);
    }

    // ---------------- 数据库、后台 ----------------

    /// <summary>一张照片（每张隔一天，真的拍摄时间），里面一张脸，脸宽 <paramref name="w"/>。返回 (照片 id, 脸 id)。</summary>
    private (long Photo, long Face) PhotoWithFace(float w = 0.2f, FaceKind kind = FaceKind.Person, int faces = 1)
    {
        var name = $"p{_serial++:D3}.jpg";
        var path = _dir.Write(Path.Combine("lib", name), new byte[10 + _serial]);
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, 10 + _serial, s_mtime, "jpg",
            new PhotoMetadata { TakenAt = new DateTime(2019, 3, 1, 10, 0, 0).AddDays(_serial), TakenAtSource = TakenAtSource.ExifOriginal, Width = 4000, Height = 3000 }, 1)]);
        long id = _db.IdOfPath(path)!.Value;
        int dim = kind == FaceKind.Person ? 128 : 384;
        var list = Enumerable.Range(0, faces).Select(i =>
        {
            var v = new float[dim];
            v[i] = 1;
            return new RecognizedFace(kind, 0.1f, 0.2f, w * (i + 1), 0.25f, 0.9f, [], new FaceQuality(100, 0, 0.5f, 50, true), v);
        }).ToList();
        _db.SaveFaces(id, 10 + _serial, s_mtime.Ticks, 1, FaceScanState.Done, list, DateTime.UtcNow);
        return (id, _db.GetFaces(id).Select(f => f.Id).First());
    }

    private long Person(string? name, IEnumerable<long> photos, FaceKind kind = FaceKind.Person, bool hidden = false)
    {
        long id = Scalar($"INSERT INTO persons(kind, name, hidden, created_at) VALUES ({(int)kind}, {(name is null ? "NULL" : $"'{name}'")}, {(hidden ? 1 : 0)}, 7); SELECT last_insert_rowid();");
        Scalar($"UPDATE faces SET person_id = {id} WHERE photo_id IN ({string.Join(",", photos)});");
        return id;
    }

    private long Scalar(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_db.DatabasePath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; " + sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    [Fact]
    public void Db_Subjects_NamedAndVisibleOnly_BiggestFacePerPhoto()
    {
        var a = Enumerable.Range(0, 3).Select(_ => PhotoWithFace(0.1f, faces: 2).Photo).ToList();   // 两个框：0.1、0.2
        var b = Enumerable.Range(0, 3).Select(_ => PhotoWithFace().Photo).ToList();
        var c = Enumerable.Range(0, 3).Select(_ => PhotoWithFace(kind: FaceKind.Cat).Photo).ToList();
        var d = Enumerable.Range(0, 3).Select(_ => PhotoWithFace().Photo).ToList();
        long named = Person("小明", a);
        Person(null, b);
        long cat = Person("豆豆", c, FaceKind.Cat);
        Person("路人", d, hidden: true);

        var subjects = _db.GetPersonMemorySubjects();
        Assert.Equal([named, cat], subjects.Select(s => s.PersonId));
        var s = subjects[0];
        Assert.Equal("小明", s.Name);
        Assert.Equal(FaceKind.Person, s.Kind);
        Assert.Equal(a.Order(), s.FaceShares.Keys.Order());
        Assert.All(s.FaceShares.Values, v => Assert.Equal(0.2, v, 4));
        Assert.Equal(FaceKind.Cat, subjects[1].Kind);
    }

    [Fact]
    public async Task Analyzer_MakesPersonMemory_GoneWhenHidden()
    {
        var photos = Enumerable.Range(0, 15).Select(i => PhotoWithFace(i % 3 == 0 ? 0.3f : 0.03f).Photo).ToList();
        long person = Person("小明", photos);
        await using var a = new MemoryAnalyzer(_db, null, () => null) { Today = () => s_today };
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Null(a.Status.LastError);
        var m = Assert.Single(a.Memories, m => m.Kind == MemoryKind.Person);
        Assert.Equal($"person:{person}", m.Id);
        Assert.Equal("小明 · 2019年", m.Title);
        Assert.Equal(15, m.Candidates);
        Assert.InRange(m.PhotoIds.Count, 10, 15);
        Assert.Equal(MusicMood.Warm, m.Mood);
        Assert.Contains(m.CoverId!.Value, photos.Where((_, i) => i % 3 == 0));   // 封面是脸大的

        _db.SetPersonHidden(person, true);
        a.Request();
        await a.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.DoesNotContain(a.Memories, m => m.Kind == MemoryKind.Person);
    }
}
