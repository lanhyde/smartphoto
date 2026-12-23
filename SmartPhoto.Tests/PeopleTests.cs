using Microsoft.Data.Sqlite;
using SmartPhoto.Core;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Storage;
using SmartPhoto.Core.Timeline;
using SmartPhoto.Tests.Support;

namespace SmartPhoto.Tests;

/// <summary>人物页（docs/design/people-pets.md 第 4 步）：起名字、藏起来、合并和撤销、一个人的照片、排法、头像缓存。</summary>
public sealed class PeopleTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly LibraryDatabase _db;
    private readonly long _folder;
    private static readonly DateTime s_mtime = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private int _serial;

    public PeopleTests()
    {
        _db = new LibraryDatabase(_dir.File("library.db"));
        _folder = _db.AddFolder(_dir.File("lib")).Id;
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>一张照片，里面 <paramref name="faces"/> 张人脸（或猫）。返回 (照片 id, 脸的 id)。</summary>
    private (long Photo, long[] Faces) Photo(int faces = 1, FaceKind kind = FaceKind.Person)
    {
        var name = $"p{_serial++}.jpg";
        var path = _dir.Write(Path.Combine("lib", name), [1, 2, 3]);
        _db.UpsertPhotos([new PhotoFileRecord(_folder, name, 3, s_mtime, "jpg",
            new PhotoMetadata { TakenAt = new DateTime(2026, 5, 1).AddMinutes(_serial), TakenAtSource = TakenAtSource.ExifOriginal }, 1)]);
        long id = _db.IdOfPath(path)!.Value;
        int dim = kind == FaceKind.Person ? 128 : 384;
        var list = Enumerable.Range(0, faces).Select(i =>
        {
            var v = new float[dim];
            v[i] = 1;
            return new RecognizedFace(kind, 0.1f + i * 0.3f, 0.2f, 0.2f, 0.25f, 0.9f, [], new FaceQuality(100, 0, 0.5f, 50, true), v);
        }).ToList();
        _db.SaveFaces(id, 3, s_mtime.Ticks, 1, FaceScanState.Done, list, DateTime.UtcNow);
        return (id, _db.GetFaces(id).Select(f => f.Id).ToArray());
    }

    private long Person(string? name, FaceKind kind = FaceKind.Person, params long[] faces)
    {
        long id = Scalar($"INSERT INTO persons(kind, name, created_at) VALUES ({(int)kind}, {(name is null ? "NULL" : $"'{name}'")}, 7); SELECT last_insert_rowid();");
        if (faces.Length > 0) Exec($"UPDATE faces SET person_id = {id} WHERE id IN ({string.Join(",", faces)}); UPDATE persons SET cover_face_id = {faces[0]} WHERE id = {id};");
        return id;
    }

    private long[] FacesOf(int photos, FaceKind kind = FaceKind.Person) =>
        [.. Enumerable.Range(0, photos).Select(_ => Photo(1, kind).Faces[0])];

    private void Exec(string sql) => Scalar(sql);

    private long Scalar(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={_db.DatabasePath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; " + sql;
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    private PersonSummary Get(long id) => _db.GetPersons().Single(p => p.Id == id);

    [Fact]
    public void Rename_TrimsAndEmptyClears()
    {
        long p = Person(null, FaceKind.Person, FacesOf(1));
        Assert.True(_db.RenamePerson(p, "  小坤坤 "));
        Assert.Equal("小坤坤", Get(p).Name);
        Assert.True(_db.RenamePerson(p, "   "));
        Assert.Null(Get(p).Name);
        Assert.False(_db.RenamePerson(999, "x"));
    }

    [Fact]
    public void FindByName_SameKindOnly_IgnoringCase()
    {
        long a = Person("Momo", FaceKind.Person, FacesOf(1));
        long b = Person("momo", FaceKind.Person, FacesOf(1));
        long cat = Person("MOMO", FaceKind.Cat, FacesOf(1, FaceKind.Cat));
        Assert.Equal([b], _db.FindPersonsByName(FaceKind.Person, " MoMo ", a));
        Assert.Equal([cat], _db.FindPersonsByName(FaceKind.Cat, "momo", -1));
        Assert.Empty(_db.FindPersonsByName(FaceKind.Person, " ", -1));
    }

    [Fact]
    public void Hidden_AndPhotoIds_CountOnlyVisiblePhotos()
    {
        var (ph1, f1) = Photo();
        var (ph2, f2) = Photo();
        var (ph3, f3) = Photo(2);   // 合影里两张脸都是这个人（不该，但只算一张照片）
        long p = Person(null, FaceKind.Person, f1[0], f2[0], f3[0], f3[1]);
        Assert.True(_db.SetPersonHidden(p, true));
        Assert.True(Get(p).Hidden);
        Assert.Equal(3, Get(p).Photos);
        Assert.Equal([ph1, ph2, ph3], _db.GetPersonPhotoIds(p).Order());

        Exec($"UPDATE photos SET trashed_at = 1 WHERE id = {ph2};");   // 进了最近删除
        Assert.Equal(2, Get(p).Photos);
        Assert.Equal(3, Get(p).Faces);
        Assert.Equal([ph1, ph3], _db.GetPersonPhotoIds(p).Order());
    }

    [Fact]
    public void Cover_OnTrashedPhoto_IsRepicked()
    {
        var (ph1, f1) = Photo();
        var (_, f2) = Photo();
        long p = Person(null, FaceKind.Person, f1[0], f2[0]);
        Assert.Equal(f1[0], Get(p).CoverFaceId);
        Exec($"UPDATE photos SET trashed_at = 1 WHERE id = {ph1};");
        _db.PickMissingCovers(FaceKind.Person);
        Assert.Equal(f2[0], Get(p).CoverFaceId);
    }

    [Fact]
    public void Merge_MovesEverything_AndUndoRestoresIt()
    {
        var a = FacesOf(3);
        var b = FacesOf(2);
        var loose = FacesOf(3);
        long from = Person("豆豆", FaceKind.Person, a);
        long into = Person(null, FaceKind.Person, b);
        Exec($"""
            UPDATE faces SET assigned_by = 1 WHERE id = {a[1]};
            UPDATE persons SET hidden = 1 WHERE id = {from};
            INSERT INTO face_rejections(face_id, person_id) VALUES ({loose[0]}, {from}), ({loose[1]}, {from}), ({loose[1]}, {into}), ({a[2]}, {into});
            """);

        var undo = _db.MergePersons(from, into)!;
        Assert.NotNull(undo);
        Assert.DoesNotContain(_db.GetPersons(), p => p.Id == from);
        var merged = Get(into);
        Assert.Equal("豆豆", merged.Name);                      // 没名字的用并过来的名字
        Assert.Equal(4, merged.Faces);                           // a[2] 被用户说过「这不是 into」：回到没分组
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM faces WHERE id = {a[2]} AND person_id IS NOT NULL;"));
        Assert.Equal(1, Scalar($"SELECT assigned_by FROM faces WHERE id = {a[0]};"));   // 用户合并的算确认过
        Assert.Equal(2, Scalar($"SELECT COUNT(*) FROM face_rejections WHERE person_id = {into} AND face_id IN ({loose[0]}, {loose[1]});"));

        Assert.True(_db.UndoMerge(undo));
        var back = Get(from);
        Assert.Equal("豆豆", back.Name);
        Assert.True(back.Hidden);
        Assert.Equal(3, back.Faces);
        Assert.Equal(a[0], back.CoverFaceId);
        Assert.Null(Get(into).Name);
        Assert.Equal(2, Get(into).Faces);
        Assert.Equal(0, Scalar($"SELECT assigned_by FROM faces WHERE id = {a[0]};"));
        Assert.Equal(1, Scalar($"SELECT assigned_by FROM faces WHERE id = {a[1]};"));
        // 拒绝记录：from 的两条回来；into 原来就有的那条（loose[1]）留着，从 from 移过去的（loose[0]）去掉
        Assert.Equal(2, Scalar($"SELECT COUNT(*) FROM face_rejections WHERE person_id = {from};"));
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM face_rejections WHERE person_id = {into} AND face_id = {loose[0]};"));
        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM face_rejections WHERE person_id = {into} AND face_id = {loose[1]};"));
        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM face_rejections WHERE person_id = {into} AND face_id = {a[2]};"));
    }

    [Fact]
    public void Merge_TwoNamed_KeepsTheTargetsName()
    {
        long from = Person("Momo", FaceKind.Person, FacesOf(1));
        long into = Person("桃子", FaceKind.Person, FacesOf(1));
        var undo = _db.MergePersons(from, into)!;
        Assert.Equal("桃子", Get(into).Name);
        Assert.True(_db.UndoMerge(undo));
        Assert.Equal("Momo", Get(from).Name);
        Assert.Equal("桃子", Get(into).Name);
    }

    [Fact]
    public void Merge_Refused_ForDifferentKindsOrSelf_UndoRefused_WhenTargetGone()
    {
        long person = Person(null, FaceKind.Person, FacesOf(1));
        long cat = Person(null, FaceKind.Cat, FacesOf(1, FaceKind.Cat));
        Assert.Null(_db.MergePersons(person, cat));
        Assert.Null(_db.MergePersons(person, person));
        Assert.Null(_db.MergePersons(person, 999));

        long other = Person(null, FaceKind.Person, FacesOf(1));
        var undo = _db.MergePersons(person, other)!;
        Exec($"DELETE FROM persons WHERE id = {other};");
        Assert.False(_db.UndoMerge(undo));
        Assert.DoesNotContain(_db.GetPersons(), p => p.Id == person);
    }

    [Fact]
    public void Shelf_Thresholds_Order_AndHidden()
    {
        PersonSummary P(long id, int photos, string? name = null, FaceKind kind = FaceKind.Person, bool hidden = false) =>
            new(id, kind, name, hidden, null, photos, photos);
        var shelf = PeopleShelf.Arrange([
            P(1, 40), P(2, 4), P(3, 5), P(4, 2, "奶奶"), P(5, 0, "不在了"), P(6, 30, "小坤坤"),
            P(7, 7, kind: FaceKind.Cat), P(8, 8, kind: FaceKind.Dog), P(9, 1, "豆豆", FaceKind.Cat),
            P(10, 50, hidden: true), P(11, 3, hidden: true), P(12, 9, kind: FaceKind.Cat, hidden: true),
        ]);
        Assert.Equal([6, 4, 1, 3], shelf.People.Select(p => p.Id));   // 起了名字的在前，各自按照片多少；不够 5 张、0 张的不显示
        Assert.Equal([9, 8], shelf.Pets.Select(p => p.Id));          // 宠物要 8 张
        Assert.Equal([10, 12], shelf.Hidden.Select(p => p.Id));      // 藏起来的：人在前
        Assert.Equal(("小坤坤", "30 张"), PeopleShelf.Caption(P(6, 30, "小坤坤")));

        var targets = PeopleShelf.MergeTargets([P(1, 40), P(2, 4), P(3, 5), P(6, 30, "小坤坤"), P(7, 9, kind: FaceKind.Cat), P(10, 50, hidden: true)], P(3, 5));
        Assert.Equal([6, 1, 10], targets.Select(p => p.Id));
    }

    [Fact]
    public void AvatarCrop_IsASquareAroundTheFace_InsideTheImage()
    {
        // 1000 × 500 的图，脸在正中 100 × 100：正方形 160，以脸为中心
        Assert.Equal((420, 170, 160), FaceAvatarFiles.CropSquare(1000, 500, 0.45f, 0.4f, 0.1f, 0.2f));
        // 脸贴着左上角：往里挪
        Assert.Equal((0, 0, 160), FaceAvatarFiles.CropSquare(1000, 500, 0f, 0f, 0.1f, 0.2f));
        // 脸贴着右下角
        Assert.Equal((840, 340, 160), FaceAvatarFiles.CropSquare(1000, 500, 0.9f, 0.8f, 0.1f, 0.2f));
        // 脸占满整张：缩到短边
        Assert.Equal((250, 0, 500), FaceAvatarFiles.CropSquare(1000, 500, 0.2f, 0f, 0.6f, 1f));
    }

    [Fact]
    public void AvatarFiles_SweepOrphans_AndDeleteAll()
    {
        var dir = _dir.File("faces");
        Directory.CreateDirectory(dir);
        foreach (var n in new[] { "1.jpg", "2.jpg", "3.jpg.tmp", "x.jpg" }) File.WriteAllBytes(Path.Combine(dir, n), [1]);
        Assert.Equal(3, FaceAvatarFiles.SweepOrphans(dir, new HashSet<long> { 1 }));
        Assert.Equal(["1.jpg"], Directory.GetFiles(dir).Select(Path.GetFileName));
        Assert.Equal(Path.Combine(dir, "1.jpg"), FaceAvatarFiles.PathFor(dir, 1));
        FaceAvatarFiles.DeleteAll(dir);
        Assert.False(Directory.Exists(dir));
        FaceAvatarFiles.DeleteAll(dir);   // 没有也不出错
    }

    [Fact]
    public void FaceCropSource_PointsAtThePhotoFile()
    {
        var (ph, f) = Photo();
        var src = _db.GetFaceCropSource(f[0])!;
        Assert.Equal(ph, src.PhotoId);
        Assert.Equal(_dir.File(Path.Combine("lib", "p0.jpg")), src.FullPath);
        Assert.Equal(0.1f, src.X);
        Assert.Null(_db.GetFaceCropSource(999));
        Assert.Contains(f[0], _db.GetAllFaceIds());
    }

    [Fact]
    public void NotThisPerson_TakesFacesOut_RemembersIt_AndUndoRestores()
    {
        var (ph1, f1) = Photo();
        var (ph2, f2) = Photo();
        var (_, f3) = Photo();
        long p = Person(null, FaceKind.Person, f1[0], f2[0], f3[0]);   // 头像是 f1
        Exec($"UPDATE faces SET assigned_by = 1 WHERE id = {f2[0]}; INSERT INTO face_rejections(face_id, person_id) VALUES ({f2[0]}, {p});");

        Assert.Null(_db.RejectFaces(p, [999]));                         // 照片里没有这个人
        var undo = _db.RejectFaces(p, [ph1, ph2, ph2])!;
        Assert.Equal(2, undo.Faces.Count);
        Assert.Equal(1, Get(p).Faces);
        Assert.Equal(f3[0], Get(p).CoverFaceId);                        // 头像那张拿掉了：换一张
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM faces WHERE id IN ({f1[0]}, {f2[0]}) AND person_id IS NOT NULL;"));
        Assert.Equal(2, Scalar($"SELECT COUNT(*) FROM face_rejections WHERE person_id = {p};"));

        // 「这不是」以后自动分组不会再放回去
        var (unassigned, persons, rejected) = _db.GetClusterInput(FaceKind.Person);
        var plan = FaceClustering.Plan(unassigned, persons, FaceClustering.Faces, rejected);
        Assert.DoesNotContain(plan.Assignments, a => a.PersonId == p);

        Assert.True(_db.UndoRejectFaces(undo));
        Assert.Equal(3, Get(p).Faces);
        Assert.Equal(f1[0], Get(p).CoverFaceId);
        Assert.Equal(1, Scalar($"SELECT assigned_by FROM faces WHERE id = {f2[0]};"));
        Assert.Equal(1, Scalar($"SELECT COUNT(*) FROM face_rejections WHERE person_id = {p};"));   // 原来就有的那条留着
        Assert.Equal(f2[0], Scalar($"SELECT face_id FROM face_rejections WHERE person_id = {p};"));

        Exec($"DELETE FROM persons WHERE id = {p};");
        Assert.False(_db.UndoRejectFaces(undo));
    }

    [Fact]
    public void Suggestions_ConfirmAndReject()
    {
        // 这个人 6 张脸都朝 0 号轴；候选的脸在 0、1 号轴之间，余弦约 0.44（差一点够 0.48）
        long p = Person(null, FaceKind.Person, FacesOf(6));
        var (_, near) = Photo();
        var (_, far) = Photo();
        var (_, cat) = Photo(1, FaceKind.Cat);
        static byte[] Blob(float[] v) => FaceVectors.EncodeEmbedding(FaceKind.Person, v);
        var nv = new float[128]; nv[0] = 0.44f; nv[1] = (float)Math.Sqrt(1 - 0.44 * 0.44);
        var fv = new float[128]; fv[1] = 1;
        using (var conn = new SqliteConnection($"Data Source={_db.DatabasePath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE faces SET embedding = $e WHERE id = $f;";
            var e = cmd.Parameters.Add("$e", SqliteType.Blob);
            var f = cmd.Parameters.Add("$f", SqliteType.Integer);
            (e.Value, f.Value) = (Blob(nv), near[0]); cmd.ExecuteNonQuery();
            (e.Value, f.Value) = (Blob(fv), far[0]); cmd.ExecuteNonQuery();
        }
        Assert.Equal([near[0]], _db.SuggestFaces(p).Select(x => x.FaceId));
        Assert.Empty(_db.SuggestFaces(999));

        Assert.True(_db.RejectFace(near[0], p));
        Assert.Empty(_db.SuggestFaces(p));                              // 「不是」以后不再问
        Assert.False(_db.ConfirmFace(cat[0], p));                       // 猫不能归进人
        Assert.True(_db.ConfirmFace(near[0], p));                       // 改主意了：「是」把「不是」去掉
        Assert.Equal(7, Get(p).Faces);
        Assert.Equal(1, Scalar($"SELECT assigned_by FROM faces WHERE id = {near[0]};"));
        Assert.Equal(0, Scalar($"SELECT COUNT(*) FROM face_rejections WHERE face_id = {near[0]};"));
        Assert.False(_db.ConfirmFace(near[0], p));                      // 已经有组了
    }

    [Fact]
    public void SearchNames_ExactBeatsPartial_SkipsHidden_CountsVisiblePhotos()
    {
        var (ph1, f1) = Photo();
        var (ph2, f2) = Photo();
        var (ph3, f3) = Photo();
        var (ph4, f4) = Photo();
        Person("豆豆", FaceKind.Cat, f1[0]);
        Person("大豆豆", FaceKind.Person, f2[0]);
        long hidden = Person("豆", FaceKind.Person, f3[0]);
        Person("Momo", FaceKind.Person, f4[0]);
        Exec($"UPDATE persons SET hidden = 1 WHERE id = {hidden};");

        var m = _db.SearchPersonNames(" 豆豆 ")!;
        Assert.True(m.Exact);
        Assert.Equal([ph1], m.PhotoIds);                         // 有人就叫「豆豆」：不算「大豆豆」
        m = _db.SearchPersonNames("大")!;
        Assert.False(m.Exact);
        Assert.Equal([ph2], m.PhotoIds);
        Assert.Equal([ph1, ph2], _db.SearchPersonNames("豆")!.PhotoIds.Order());   // 叫「豆」的藏起来了：按包含算
        Assert.True(_db.SearchPersonNames("momo")!.Exact);
        Assert.Null(_db.SearchPersonNames("小坤坤"));
        Exec($"UPDATE photos SET trashed_at = 1 WHERE id = {ph4};");
        Assert.Empty(_db.SearchPersonNames("Momo")!.PhotoIds);
    }

    [Fact]
    public void PhotoPersons_OnlyGroupableAssignedFaces()
    {
        var (ph, f) = Photo(3);
        long a = Person("A", FaceKind.Person, f[1]);
        long b = Person("B", FaceKind.Person, f[0]);
        Person("C", FaceKind.Person, f[2]);
        Exec($"UPDATE faces SET groupable = 0 WHERE id = {f[2]};");
        Assert.Equal([b, a], _db.GetPhotoPersonIds(ph));        // 按脸的顺序；不能分组的脸不标名字
        Assert.Empty(_db.GetPhotoPersonIds(999));
    }

    [Fact]
    public void PhotoSearch_ByName_CombinesWithOtherTerms()
    {
        TimelinePhoto P(long id, string path, int year) => new(id, 0, path, 1, 1, new DateTime(year, 5, 1).Ticks, 100, 100, 1);
        var photos = new[] { P(1, "a/豆豆的窝.jpg", 2019), P(2, "b.jpg", 2019), P(3, "c.jpg", 2020), P(4, "大豆豆.jpg", 2019) };
        PersonNameMatch? Names(string t) => t switch
        {
            "豆豆" => new PersonNameMatch(true, new HashSet<long> { 2, 3 }),
            "豆" => new PersonNameMatch(false, new HashSet<long> { 2, 3 }),
            _ => null,
        };
        long[] Run(string q) => [.. photos.Where(PhotoSearch.Parse(q, placeNames: null, null, Names)!).Select(p => p.Id)];
        Assert.Equal([2L, 3], Run("豆豆"));                      // 就叫这个名字：文件名里的「豆豆」不算
        Assert.Equal([2L], Run("豆豆 2019"));
        Assert.Equal([1L, 2, 3, 4], Run("豆"));                  // 只是包含：和文件名的匹配合在一起
        Assert.Equal([1L, 4], Run("窝 2019").Concat(Run("大豆豆")).Distinct().Order());
    }
}
