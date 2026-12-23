using SmartPhoto.Core.Faces;

namespace SmartPhoto.Tests;

/// <summary>分组（docs/design/people-pets.md 第 5 节）：用固定的假特征，不用模型。</summary>
public sealed class FaceClusteringTests
{
    private const int Dim = 128;

    /// <summary>只用一个阈值的参数（归进已有的人也按 0.36；「像一部分」0.46、至少 3 张；不拆松散的组）。
    /// 同一张照片也不合（这些测试里有几张特征几乎一样的脸）。</summary>
    private static ClusterOptions Simple(int minGroupSize = 3, int maxClusterInput = 5000) =>
        new(0.36f, AssignThreshold: 0.36f, StrongThreshold: 0.46f, StrongMinFaces: 3, MinGroupSize: minGroupSize, MaxClusterInput: maxClusterInput);

    /// <summary>平面上角度为 <paramref name="degrees"/> 的单位向量（两两的余弦就是夹角的余弦）。</summary>
    private static float[] Angle(double degrees)
    {
        var v = new float[Dim];
        v[0] = (float)Math.Cos(degrees * Math.PI / 180);
        v[1] = (float)Math.Sin(degrees * Math.PI / 180);
        return v;
    }

    private static float[] Normalize(float[] v)
    {
        double n = Math.Sqrt(v.Sum(x => (double)x * x));
        return v.Select(x => (float)(x / n)).ToArray();
    }

    /// <summary>围着几个随机中心的几团脸：同一团的相似度约 0.8，不同团约 0。id 从 1 起、各团交错（1 在第一团、2 在第二团……）。</summary>
    private static List<(ClusterFace Face, int Blob)> Blobs(int seed, params int[] sizes)
    {
        var rnd = new Random(seed);
        float[] Gauss() => Enumerable.Range(0, Dim).Select(_ => (float)(Math.Sqrt(-2 * Math.Log(1 - rnd.NextDouble())) * Math.Cos(2 * Math.PI * rnd.NextDouble()))).ToArray();
        var centers = sizes.Select(_ => Normalize(Gauss())).ToArray();
        var list = new List<(ClusterFace, int)>();
        long id = 1;
        for (int k = 0; k < sizes.Max(); k++)
            for (int b = 0; b < sizes.Length; b++)
                if (k < sizes[b])
                {
                    var noise = Normalize(Gauss());
                    list.Add((new ClusterFace(id++, Normalize(centers[b].Zip(noise, (c, n) => c + 0.5f * n).ToArray())), b));
                }
        return list;
    }

    [Fact]
    public void Cluster_FindsBlobs_AndDropsSmallOnes()
    {
        var items = Blobs(1, 6, 4, 2, 1);
        var groups = FaceClustering.Cluster(items.Select(x => x.Face).ToList(), FaceClustering.FaceThreshold, minSize: 3);

        Assert.Equal(2, groups.Count);
        var blobOf = items.ToDictionary(x => x.Face.Id, x => x.Blob);
        Assert.Equal([0, 1], groups.Select(g => blobOf[g[0]]));               // 按组里最小的 id 排
        Assert.All(groups, g => Assert.Single(g.Select(id => blobOf[id]).Distinct()));
        Assert.Equal([6, 4], groups.Select(g => g.Count));
        Assert.All(groups, g => Assert.Equal(g.Order(), g));                   // 组里按 id 排

        var all = FaceClustering.Cluster(items.Select(x => x.Face).ToList(), FaceClustering.FaceThreshold, minSize: 1);
        Assert.Equal([6, 4, 2, 1], all.Select(g => g.Count).OrderDescending());
    }

    [Fact]
    public void Cluster_IsDeterministic_RegardlessOfInputOrder()
    {
        var faces = Blobs(2, 5, 5, 3, 3, 2).Select(x => x.Face).ToList();
        var expected = FaceClustering.Cluster(faces, FaceClustering.FaceThreshold, 3);
        var rnd = new Random(7);
        for (int i = 0; i < 5; i++)
        {
            var shuffled = faces.OrderBy(_ => rnd.Next()).ToList();
            var got = FaceClustering.Cluster(shuffled, FaceClustering.FaceThreshold, 3);
            Assert.Equal(expected.Count, got.Count);
            for (int g = 0; g < got.Count; g++) Assert.Equal(expected[g], got[g]);
        }
    }

    [Fact]
    public void Cluster_UsesAverageLinkage_NotChaining()
    {
        // a–b 相似 0.5、b–c 相似 0.5、a–c 相似 −0.5：单连接会连成一串，平均连接时 c 和 {a, b} 平均为 0，不合并
        var faces = new List<ClusterFace> { new(1, Angle(0)), new(2, Angle(60)), new(3, Angle(120)) };
        var groups = FaceClustering.Cluster(faces, FaceClustering.FaceThreshold, 1);
        Assert.Equal([[1L, 2L], [3L]], groups.Select(g => g.ToArray()));
    }

    [Fact]
    public void Cluster_ThresholdIsInclusive_AndHandlesTinyInputs()
    {
        Assert.Empty(FaceClustering.Cluster([], 0.36f, 1));
        Assert.Equal([[5L]], FaceClustering.Cluster([new ClusterFace(5, Angle(0))], 0.36f, 1).Select(g => g.ToArray()));
        Assert.Empty(FaceClustering.Cluster([new ClusterFace(5, Angle(0)), new ClusterFace(6, Angle(0))], 0.36f, 3));
        // 夹角 60°：相似度 0.5。阈值 0.5 合并，0.51 不合并
        var pair = new List<ClusterFace> { new(1, Angle(0)), new(2, Angle(60)) };
        Assert.Single(FaceClustering.Cluster(pair, 0.49f, 1));
        Assert.Equal(2, FaceClustering.Cluster(pair, 0.51f, 1).Count);
    }

    [Fact]
    public void Plan_AssignsToExistingPeople_ByAverageSimilarity()
    {
        var persons = new List<ClusterPerson>
        {
            new(10, [Angle(0), Angle(10), Angle(20)]),
            new(20, [Angle(90), Angle(100)]),
            new(30, []),   // 起了名字、照片都删了的人：不参与
        };
        var faces = new List<ClusterFace>
        {
            new(1, Angle(5)),     // 像 10
            new(2, Angle(95)),    // 像 20
            new(3, Angle(200)),   // 谁都不像
            new(4, Angle(201)), new(5, Angle(202)),
        };
        var plan = FaceClustering.Plan(faces, persons, Simple());
        Assert.Equal([(1L, 10L), (2L, 20L)], plan.Assignments);
        Assert.Equal([[3L, 4L, 5L]], plan.NewGroups.Select(g => g.ToArray()));   // 剩下的聚成新组
    }

    [Fact]
    public void Plan_SkipsRejectedPeople_AndFallsBackToTheNextBest()
    {
        var persons = new List<ClusterPerson> { new(10, [Angle(0)]), new(20, [Angle(40)]) };
        var faces = new List<ClusterFace> { new(1, Angle(5)), new(2, Angle(5)) };
        var rejected = new Dictionary<long, IReadOnlySet<long>> { [1] = new HashSet<long> { 10 } };
        var plan = FaceClustering.Plan(faces, persons, Simple(), rejected);
        // 1 拒绝过 10：归进第二像的 20（cos 35° ≈ 0.82）；2 照常归 10
        Assert.Equal([(1L, 20L), (2L, 10L)], plan.Assignments);

        rejected[1] = new HashSet<long> { 10, 20 };
        plan = FaceClustering.Plan(faces, persons, Simple(minGroupSize: 1), rejected);
        Assert.Equal([(2L, 10L)], plan.Assignments);
        Assert.Equal([[1L]], plan.NewGroups.Select(g => g.ToArray()));
    }

    [Fact]
    public void Plan_StrongMatchWithPartOfAPerson_IsEnough()
    {
        // 一个人的照片分两类（小时候 / 长大以后）：新脸只像其中一类。平均相似度不够，最像的 3 张够「阈值 + 0.1」
        var kid = new[] { Angle(0), Angle(2), Angle(4) };
        var adult = new[] { Angle(120), Angle(122), Angle(124), Angle(126) };
        var person = new ClusterPerson(10, [.. kid, .. adult]);
        var face = Angle(1);
        Assert.Equal(10, FaceClustering.BestPerson(face, [person], Simple()));
        // 这个人的脸不够 StrongMinFaces 张时只看平均
        Assert.Null(FaceClustering.BestPerson(face, [new ClusterPerson(11, [Angle(0), Angle(150)])], Simple()));
        // 同样像的时候优先按平均相似度归
        var other = new ClusterPerson(5, [Angle(10), Angle(12), Angle(14)]);
        Assert.Equal(5, FaceClustering.BestPerson(face, [person, other], Simple()));
    }

    [Fact]
    public void Plan_DoesNotDependOnOrder_AndCapsClusterInput()
    {
        var faces = Blobs(3, 4, 4).Select(x => x.Face).ToList();
        var a = FaceClustering.Plan(faces, [], Simple());
        var b = FaceClustering.Plan(faces.AsEnumerable().Reverse().ToList(), [], Simple());
        Assert.Equal(a.NewGroups.Select(g => g.ToArray()), b.NewGroups.Select(g => g.ToArray()));
        Assert.Equal(2, a.NewGroups.Count);

        // 一次最多聚 maxClusterInput 张（id 小的先：1–4，两团各 2 张），多的下一轮
        var capped = FaceClustering.Plan(faces, [], Simple(minGroupSize: 2, maxClusterInput: 4));
        Assert.Equal([[1L, 3L], [2L, 4L]], capped.NewGroups.Select(g => g.ToArray()));
    }

    [Fact]
    public void Faces_SplitLooseGroups_IntoTightOnes()
    {
        // 6 个「角色」各 3 张：同一个角色的相似度 0.9，不同角色两两都是 0.38（像卡通脸：谁和谁都有点像）。
        // 按 0.36 平均连接会聚成一组 18 张，两两平均约 0.45 < 0.48：拆成 6 组
        float a = MathF.Sqrt(0.38f), b = MathF.Sqrt(0.52f), c = MathF.Sqrt(0.10f);
        var faces = new List<ClusterFace>();
        for (int k = 0; k < 6; k++)
            for (int j = 0; j < 3; j++)
            {
                var v = new float[Dim];
                v[0] = a; v[1 + k] = b; v[10 + 3 * k + j] = c;
                faces.Add(new ClusterFace(10 * k + j + 1, v));
            }
        Assert.InRange(FaceClustering.Cohesion(faces), 0.36, 0.48);

        Assert.Single(FaceClustering.Plan(faces, [], Simple()).NewGroups);
        var plan = FaceClustering.Plan(faces, [], FaceClustering.Faces);
        Assert.Equal(6, plan.NewGroups.Count);
        Assert.All(plan.NewGroups, g => Assert.Equal([g[0], g[0] + 1, g[0] + 2], g));
        // 猫狗不拆（阈值本来就严）
        Assert.Null(FaceClustering.Pets.LooseCohesion);
    }

    [Fact]
    public void Faces_AssignOnlyWhenAsTightAsAGroup()
    {
        // 一个 3 张的紧组；新脸和它平均 0.42（够 0.36、不够 0.48）：默认参数不归，留给以后聚
        var person = new ClusterPerson(10, [Angle(0), Angle(2), Angle(4)]);
        var face = Angle(67);
        Assert.Equal(10, FaceClustering.BestPerson(face, [person], Simple()));
        Assert.Null(FaceClustering.BestPerson(face, [person], FaceClustering.Faces));
        Assert.Equal(10, FaceClustering.BestPerson(Angle(30), [person], FaceClustering.Faces));   // 夹角 ~28°：0.88
    }

    [Fact]
    public void TrimOutliers_RemovesFacesThatDoNotFitTheRest()
    {
        // 5 张很像（夹角 ≤ 8°）+ 1 张和它们平均约 0.37（第 3 步实测：另一个人被吸进了一个 5 张的组）
        var group = Enumerable.Range(0, 5).Select(i => new ClusterFace(10 + i, Angle(i * 2))).Append(new ClusterFace(3, Angle(72))).ToList();
        var kept = FaceClustering.TrimOutliers(group, 0.48f);
        Assert.Equal([10L, 11L, 12L, 13L, 14L], kept.Select(f => f.Id));
        Assert.Equal(6, FaceClustering.TrimOutliers(group, 0.3f).Count);
    }

    [Fact]
    public void Faces_BigGroupDoesNotSwallowAnotherPerson()
    {
        // 一个人 20 张（两两 0.9），另外几个婴儿 4 张（互相 0.9，和那个人 0.40）。
        // 按 0.36 平均连接会合成一组 24 张（两两平均约 0.76，不算松散）；拿出不够像的以后，婴儿再聚成自己的一组
        float a = MathF.Sqrt(0.9f), c = MathF.Sqrt(0.1f);
        float x = 0.40f / a, y = MathF.Sqrt(0.9f - x * x), z = MathF.Sqrt(0.1f);
        var faces = new List<ClusterFace>();
        for (int j = 0; j < 20; j++) { var v = new float[Dim]; v[0] = a; v[10 + j] = c; faces.Add(new ClusterFace(1 + j, v)); }
        for (int j = 0; j < 4; j++) { var v = new float[Dim]; v[0] = x; v[1] = y; v[40 + j] = z; faces.Add(new ClusterFace(101 + j, v)); }

        Assert.Single(FaceClustering.Plan(faces, [], Simple()).NewGroups);
        var plan = FaceClustering.Plan(faces, [], FaceClustering.Faces);
        Assert.Equal(2, plan.NewGroups.Count);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), plan.NewGroups[0]);
        Assert.Equal([101L, 102L, 103L, 104L], plan.NewGroups[1]);
    }

    /// <summary>
    /// 一个人的两组：生活照在 0°附近，证件照在 80°附近（两组整体平均约 0.4），
    /// 但两组里各有几张同样的证件照（夹角 1°）。
    /// </summary>
    private static (ClusterPerson Casual, ClusterPerson Id) TwoGroupsOfOnePerson(long casualId, long idId)
    {
        var casual = new List<float[]> { Angle(0), Angle(2), Angle(4), Angle(6), Angle(79), Angle(80), Angle(81), Angle(82), Angle(83) };
        var ids = new List<float[]> { Angle(79.5), Angle(80.5), Angle(81.5), Angle(82.5), Angle(83.5), Angle(30), Angle(32) };
        return (new ClusterPerson(casualId, casual), new ClusterPerson(idId, ids));
    }

    [Fact]
    public void PlanMerges_JoinsGroupsWithNearIdenticalPhotos()
    {
        var (casual, id) = TwoGroupsOfOnePerson(1, 2);
        var other = new ClusterPerson(3, [Angle(150), Angle(152), Angle(154)]);
        Assert.Equal([(2L, 1L)], FaceClustering.PlanMerges([id, other, casual], FaceClustering.Faces));
        // 宠物不合并；参数不合并时也不合并
        Assert.Empty(FaceClustering.PlanMerges([id, casual], FaceClustering.Pets));
    }

    [Fact]
    public void PlanMerges_NeedsBothTopPairsAndOverallSimilarity()
    {
        // 最像的几对只有 cos 40° ≈ 0.77 → 够；cos 45° ≈ 0.71 → 不够
        static ClusterPerson A() => new(1, Enumerable.Range(0, 5).Select(_ => Angle(0)).ToList());
        Assert.Single(FaceClustering.PlanMerges([A(), new ClusterPerson(2, Enumerable.Range(0, 5).Select(_ => Angle(40)).ToList())], FaceClustering.Faces));
        Assert.Empty(FaceClustering.PlanMerges([A(), new ClusterPerson(2, Enumerable.Range(0, 5).Select(_ => Angle(45)).ToList())], FaceClustering.Faces));
        // 有几张一样，但整体平均不到 0.36（大部分照片很不像）：不合并
        var b = new ClusterPerson(2, [.. Enumerable.Range(0, 5).Select(_ => Angle(1)), .. Enumerable.Range(0, 20).Select(_ => Angle(120))]);
        Assert.Empty(FaceClustering.PlanMerges([A(), b], FaceClustering.Faces));
    }

    [Fact]
    public void PlanMerges_RespectsNamesAndRejections()
    {
        var (casual, id) = TwoGroupsOfOnePerson(1, 2);
        // 起了名字的那个留下（哪怕 id 大）
        Assert.Equal([(1L, 2L)], FaceClustering.PlanMerges([casual, id], FaceClustering.Faces, named: new HashSet<long> { 2 }));
        // 两个都起了名字：不合并（可能是用户特意分开的）
        Assert.Empty(FaceClustering.PlanMerges([casual, id], FaceClustering.Faces, named: new HashSet<long> { 1, 2 }));
        // 有脸被说过「这不是」对方：不合并（两个方向都算）
        Assert.Empty(FaceClustering.PlanMerges([casual, id], FaceClustering.Faces, forbidden: new HashSet<(long, long)> { (1, 2) }));
        Assert.Empty(FaceClustering.PlanMerges([casual, id], FaceClustering.Faces, forbidden: new HashSet<(long, long)> { (2, 1) }));
    }

    [Fact]
    public void PlanMerges_ChainsIntoTheOldestGroup_ButNeverJoinsTwoNamedOnes()
    {
        var a = new ClusterPerson(5, [Angle(0), Angle(1)]);
        var b = new ClusterPerson(7, [Angle(2), Angle(3)]);
        var c = new ClusterPerson(9, [Angle(4), Angle(5)]);
        Assert.Equal([(7L, 5L), (9L, 5L)], FaceClustering.PlanMerges([c, b, a], FaceClustering.Faces));
        // 5 和 9 都起了名字：7 只并进其中一个（更像的那个），5 和 9 不会因为 7 连到一起
        var merges = FaceClustering.PlanMerges([c, b, a], FaceClustering.Faces, named: new HashSet<long> { 5, 9 });
        Assert.Single(merges);
        Assert.Equal(7L, merges[0].From);
    }

    [Fact]
    public void Faces_SkipGenericFaces()
    {
        // 5 张「普通脸」（很小、不是真人：特征偏向 FaceGeneric.Direction），互相很像，但不参与分组；猫狗不查
        var rnd = new Random(5);
        var generic = Enumerable.Range(1, 5).Select(i =>
        {
            var v = FaceGeneric.Direction.Select(x => x + 0.08f * (float)(rnd.NextDouble() - 0.5)).ToArray();
            return new ClusterFace(i, Normalize(v));
        }).ToList();
        Assert.All(generic, f => Assert.True(FaceGeneric.Similarity(f.Vector) >= FaceGeneric.MaxGenericSimilarity));
        Assert.Empty(FaceClustering.Plan(generic, [], FaceClustering.Faces).NewGroups);
        Assert.Single(FaceClustering.Plan(generic, [], FaceClustering.Faces with { MaxGeneric = null }).NewGroups);
        // 也不会归进已有的人
        var person = new ClusterPerson(10, generic.Select(f => f.Vector).ToList());
        Assert.Empty(FaceClustering.Plan(generic, [person], FaceClustering.Faces).Assignments);
        Assert.Null(FaceClustering.Pets.MaxGeneric);
    }

    [Fact]
    public void Duplicates_CountOnceWhenClustering()
    {
        // 同一张照片存了三份：不算 3 张，不成组；和另外两张不同的照片一起才成组，三份都放回组里
        var copies = new List<ClusterFace> { new(1, Angle(0)), new(2, Angle(0.5)), new(3, Angle(1)) };
        Assert.Equal(new Dictionary<long, List<long>> { [1] = [1, 2, 3] }, FaceClustering.Duplicates(copies));
        Assert.Empty(FaceClustering.Plan(copies, [], FaceClustering.Faces).NewGroups);
        var more = copies.Concat([new ClusterFace(4, Angle(30)), new ClusterFace(5, Angle(55))]).ToList();
        Assert.Equal([[1L, 2L, 3L, 4L, 5L]], FaceClustering.Plan(more, [], FaceClustering.Faces).NewGroups.Select(g => g.ToArray()));
    }

    [Fact]
    public void Cohesion_IsMeanPairwiseSimilarity()
    {
        var faces = new List<ClusterFace> { new(1, Angle(0)), new(2, Angle(60)), new(3, Angle(120)) };
        // (0.5 + 0.5 − 0.5) / 3
        Assert.Equal(1.0 / 6, FaceClustering.Cohesion(faces), 1e-6);
        Assert.Equal(1, FaceClustering.Cohesion([new ClusterFace(1, Angle(0))]));
    }

    [Fact]
    public void PetOptions_AreStricterThanFaces() =>
        Assert.True(FaceClustering.OptionsOf(FaceKind.Cat).Threshold > FaceClustering.OptionsOf(FaceKind.Person).Threshold
                    && FaceClustering.OptionsOf(FaceKind.Dog) == FaceClustering.Pets);

    [Fact]
    public void Suggest_ListsNearMisses_ClosestFirst_SkippingRejectedAndGeneric()
    {
        var person = new ClusterPerson(1, [Angle(0), Angle(0), Angle(0)]);
        ClusterFace F(long id, double deg) => new(id, Angle(deg));
        var rejected = new Dictionary<long, IReadOnlySet<long>> { [13] = new HashSet<long> { 1 } };
        // 余弦 − 0.36 ≥ −0.08：60°（0.50）、70°（0.34）在里面，75°（0.26）不在；65° 被说过「这不是」
        var list = FaceClustering.Suggest(person, [F(10, 60), F(11, 70), F(12, 75), F(13, 65), F(14, 0)], Simple(), rejected);
        Assert.Equal([14L, 10, 11], list.Select(x => x.FaceId));
        Assert.True(list[0].Score > list[1].Score);

        // 「普通脸」不列
        var generic = new ClusterPerson(2, [FaceGeneric.Direction, FaceGeneric.Direction, FaceGeneric.Direction]);
        Assert.Empty(FaceClustering.Suggest(generic, [new ClusterFace(20, FaceGeneric.Direction)], FaceClustering.Faces));
    }
}
