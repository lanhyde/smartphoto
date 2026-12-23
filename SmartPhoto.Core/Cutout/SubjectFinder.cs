using System.IO.Compression;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Retouching;

namespace SmartPhoto.Core.Cutout;

/// <summary>
/// 找到的一个主体：在分析用的那张图上的范围和透明度（只存 <see cref="Bounds"/> 里那一块，0..255）。
/// <see cref="Class"/> 是 COCO 类号，-1 = 整张图「最显眼」那遍补出来的。
/// </summary>
public sealed class Subject
{
    public int Class { get; init; }
    public float Score { get; init; }
    public PixelRect Bounds { get; init; }
    public byte[] Alpha { get; init; } = [];
    /// <summary>透明度 ≥ 128 的像素数。</summary>
    public int Area { get; init; }
    /// <summary>这个主体用的透明度图是不是对着它的框单独抠的（CPU 上先只用整张那遍，点到再单独抠）。</summary>
    public bool Refined { get; init; }

    public string Label => Class >= 0 && Class < CocoClasses.Names.Count ? CocoClasses.Names[Class] : "salient";

    public byte AlphaAt(int x, int y) =>
        x < Bounds.X || y < Bounds.Y || x >= Bounds.Right || y >= Bounds.Bottom ? (byte)0 : Alpha[(y - Bounds.Y) * Bounds.Width + x - Bounds.X];
}

/// <summary>一张照片上找到的全部主体（docs/design/subject-cutout.md 第 3 节）。坐标在分析用的那张图上（<see cref="Width"/> × <see cref="Height"/>）。</summary>
public sealed class SubjectSet
{
    public const int SerialVersion = 1;

    public int Width { get; init; }
    public int Height { get; init; }
    public IReadOnlyList<Subject> Subjects { get; init; } = [];

    public static SubjectSet Empty(int w, int h) => new() { Width = w, Height = h };

    /// <summary>点 (x, y) 上透明度最高（≥ 128）的主体；一样高时取小的（在前面的）。没有返回 -1。</summary>
    public int HitTest(int x, int y)
    {
        int best = -1, bestA = 127, bestArea = int.MaxValue;
        for (int i = 0; i < Subjects.Count; i++)
        {
            var s = Subjects[i];
            int a = s.AlphaAt(x, y);
            if (a > bestA || a == bestA && a >= 128 && s.Area < bestArea) { best = i; bestA = a; bestArea = s.Area; }
        }
        return best;
    }

    /// <summary>几个主体合在一起（每个像素取最大）：范围和那一块的透明度。没选东西时范围为空。</summary>
    public (PixelRect Bounds, byte[] Alpha) Combine(IEnumerable<int> indices)
    {
        var list = indices.Distinct().Where(i => i >= 0 && i < Subjects.Count).Select(i => Subjects[i]).ToList();
        var r = list.Aggregate(default(PixelRect), (acc, s) => acc.Union(s.Bounds));
        if (r.IsEmpty) return (default, []);
        var a = new byte[r.Width * r.Height];
        foreach (var s in list)
            for (int y = 0; y < s.Bounds.Height; y++)
            {
                int dst = (s.Bounds.Y - r.Y + y) * r.Width + s.Bounds.X - r.X, src = y * s.Bounds.Width;
                for (int x = 0; x < s.Bounds.Width; x++)
                    if (s.Alpha[src + x] > a[dst + x]) a[dst + x] = s.Alpha[src + x];
            }
        return (r, a);
    }

    /// <summary>存缓存用：头 + 每个主体（类、分数、范围、透明度 Deflate 压缩）。</summary>
    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write("SPCO"u8);
            w.Write(SerialVersion);
            w.Write(Width); w.Write(Height); w.Write(Subjects.Count);
            foreach (var s in Subjects)
            {
                w.Write(s.Class); w.Write(s.Score); w.Write(s.Refined);
                w.Write(s.Bounds.X); w.Write(s.Bounds.Y); w.Write(s.Bounds.Width); w.Write(s.Bounds.Height);
                w.Write(s.Area);
                using var packed = new MemoryStream();
                using (var z = new DeflateStream(packed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(s.Alpha);
                w.Write((int)packed.Length);
                w.Write(packed.GetBuffer(), 0, (int)packed.Length);
            }
        }
        return ms.ToArray();
    }

    /// <summary>读缓存；格式不对、版本不对返回 null。</summary>
    public static SubjectSet? Deserialize(byte[] data)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(data));
            if (!r.ReadBytes(4).AsSpan().SequenceEqual("SPCO"u8) || r.ReadInt32() != SerialVersion) return null;
            int w = r.ReadInt32(), h = r.ReadInt32(), n = r.ReadInt32();
            if (w <= 0 || h <= 0 || n < 0 || n > 10_000) return null;
            var list = new List<Subject>(n);
            for (int i = 0; i < n; i++)
            {
                int cls = r.ReadInt32(); float score = r.ReadSingle(); bool refined = r.ReadBoolean();
                var b = new PixelRect(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
                int area = r.ReadInt32(), len = r.ReadInt32();
                if (b.IsEmpty || b.X < 0 || b.Y < 0 || b.Right > w || b.Bottom > h || len < 0) return null;
                var alpha = new byte[b.Width * b.Height];
                using (var z = new DeflateStream(new MemoryStream(r.ReadBytes(len)), CompressionMode.Decompress)) z.ReadExactly(alpha);
                list.Add(new Subject { Class = cls, Score = score, Refined = refined, Bounds = b, Area = area, Alpha = alpha });
            }
            return new SubjectSet { Width = w, Height = h, Subjects = list };
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or IOException or ArgumentException) { return null; }
    }
}

/// <summary>
/// 找主体（docs/design/subject-cutout.md 第 3 节、第 15 节第 0 步）：
/// 1. YOLOX 找东西，去掉太小（&lt; 1%）和当背景的大东西（沙发、床、餐桌、电视），最多 <see cref="MaxBoxes"/> 个；
/// 2. 每个框四边放大 10% 单独抠一遍（<c>perBox</c>；CPU 上太慢时先用整张那遍裁出来，点到哪个再 <see cref="Refine"/>）；
/// 3. 框之间重叠的像素归透明度最高的那个；每个主体里的小洞（&lt; 主体的 4%）补上（第 0 步：按框抠时黑衣服、头发上有白点）；
/// 4. 整张图跑一遍「最显眼的」：亮着的一大块（&gt; 照片 2%）大部分没被前面的主体盖住，也算一个主体；
/// 5. 最后透明度 ≥ 128 的部分不到照片 1% 的去掉。
/// </summary>
public sealed class SubjectFinder
{
    public const float MinAreaFraction = 0.01f;
    public const float SalientMinFraction = 0.02f;
    public const float SalientMaxCovered = 0.3f;
    public const float BoxGrow = 0.1f;
    public const float HoleMaxFraction = 0.04f;
    public const int MaxBoxes = 24;
    /// <summary>两个框的透明度差这么多以内算「一样高」，归框小的。</summary>
    public const float TieMargin = 0.05f;

    private static readonly HashSet<int> s_background = [CocoClasses.Couch, CocoClasses.Bed, CocoClasses.DiningTable, CocoClasses.Tv];

    private readonly ISubjectModels _models;
    private readonly BgraImage _img;
    private readonly List<ObjectBox> _boxes;
    private readonly float[] _salient;          // 整张图那遍，W × H
    private readonly float[]?[] _boxMattes;     // 每个框单独抠的（MatteSize 见方），没抠过是 null

    public int Width => _img.Width;
    public int Height => _img.Height;
    /// <summary>用到的框（过滤以后）。</summary>
    public IReadOnlyList<ObjectBox> Boxes => _boxes;

    private SubjectFinder(ISubjectModels models, BgraImage img, List<ObjectBox> boxes, float[] salient)
    {
        (_models, _img, _boxes, _salient) = (models, img, boxes, salient);
        _boxMattes = new float[]?[boxes.Count];
    }

    /// <summary>跑检测和整张那遍；<paramref name="perBox"/> 时每个框也单独抠。</summary>
    public static SubjectFinder Run(ISubjectModels models, BgraImage img, bool perBox, CancellationToken ct = default)
    {
        var boxes = FilterBoxes(models.Detect(img), img.Width, img.Height);
        ct.ThrowIfCancellationRequested();
        int S = models.MatteSize;
        var whole = models.Matte(img, 0, 0, img.Width, img.Height);
        var salient = new float[img.Width * img.Height];
        Resample.MapInto(whole, S, S, 0, 0, img.Width, img.Height, salient, img.Width, 0, 0, img.Width, img.Height, (_, a) => a);
        var f = new SubjectFinder(models, img, boxes, salient);
        if (perBox)
            for (int i = 0; i < boxes.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                f.MatteBox(i);
            }
        return f;
    }

    /// <summary>过滤检测结果：去掉背景类和太小的，按分数排，最多 <see cref="MaxBoxes"/> 个。</summary>
    public static List<ObjectBox> FilterBoxes(IEnumerable<ObjectBox> dets, int w, int h) =>
        dets.Where(d => !s_background.Contains(d.Class) && d.W * d.H >= MinAreaFraction * w * h)
            .OrderByDescending(d => d.Score).Take(MaxBoxes).ToList();

    /// <summary>框四边各放大 10%，裁到图里。</summary>
    public static (float X, float Y, float W, float H) GrowBox(ObjectBox b, int w, int h)
    {
        float ex = b.W * BoxGrow, ey = b.H * BoxGrow;
        float x1 = Math.Max(0, b.X - ex), y1 = Math.Max(0, b.Y - ey), x2 = Math.Min(w, b.X + b.W + ex), y2 = Math.Min(h, b.Y + b.H + ey);
        return (x1, y1, x2 - x1, y2 - y1);
    }

    private void MatteBox(int i)
    {
        var (x, y, w, h) = GrowBox(_boxes[i], Width, Height);
        _boxMattes[i] = _models.Matte(_img, x, y, w, h);
    }

    /// <summary>
    /// 第 <paramref name="boxIndex"/> 个框还没单独抠过时抠一遍（CPU 上点到哪个抠哪个）。<paramref name="boxIndex"/> 是
    /// <see cref="Subject"/> 在 <see cref="Build"/> 结果里对应的框号（<see cref="BoxIndexOf"/>）。
    /// </summary>
    public void Refine(int boxIndex)
    {
        if (boxIndex >= 0 && boxIndex < _boxes.Count && _boxMattes[boxIndex] is null) MatteBox(boxIndex);
    }

    private readonly List<int> _subjectBox = [];

    /// <summary>上一次 <see cref="Build"/> 的第 <paramref name="subjectIndex"/> 个主体是哪个框来的（显眼那遍补的是 -1）。</summary>
    public int BoxIndexOf(int subjectIndex) => subjectIndex >= 0 && subjectIndex < _subjectBox.Count ? _subjectBox[subjectIndex] : -1;

    /// <summary>按现在有的透明度图拼出主体。</summary>
    public SubjectSet Build()
    {
        int W = Width, H = Height, N = W * H, S = _models.MatteSize;
        var best = new float[N];
        var owner = new short[N];
        Array.Fill(owner, (short)-1);
        var mattes = new (PixelRect R, float[] A)[_boxes.Count];
        var boxArea = new float[_boxes.Count];
        for (int i = 0; i < _boxes.Count; i++)
        {
            var (gx, gy, gw, gh) = GrowBox(_boxes[i], W, H);
            boxArea[i] = gw * gh;
            var r = PixelRect.FromEdges((int)MathF.Floor(gx), (int)MathF.Floor(gy), (int)MathF.Ceiling(gx + gw), (int)MathF.Ceiling(gy + gh))
                .Intersect(new PixelRect(0, 0, W, H));
            var a = new float[r.Width * r.Height];
            if (_boxMattes[i] is { } m)
            {
                var tmp = new float[N];
                Resample.MapInto(m, S, S, gx, gy, gw, gh, tmp, W, r.X, r.Y, r.Right, r.Bottom, (_, v) => v);
                for (int y = 0; y < r.Height; y++) Array.Copy(tmp, (r.Y + y) * W + r.X, a, y * r.Width, r.Width);
            }
            else
                for (int y = 0; y < r.Height; y++) Array.Copy(_salient, (r.Y + y) * W + r.X, a, y * r.Width, r.Width);
            mattes[i] = (r, a);
            for (int y = 0; y < r.Height; y++)
                for (int x = 0; x < r.Width; x++)
                {
                    int p = (r.Y + y) * W + r.X + x;
                    float v = a[y * r.Width + x];
                    // 归透明度高的；差不多一样高时归框小的（人抱着猫：人的框里猫也亮着，猫归猫）
                    int o = owner[p];
                    if (v > best[p] + TieMargin || v > best[p] - TieMargin && v > 0 && (o < 0 || boxArea[i] < boxArea[o]))
                    { best[p] = v; owner[p] = (short)i; }
                }
        }

        var subjects = new List<Subject>();
        _subjectBox.Clear();
        int minArea = (int)(MinAreaFraction * N);
        for (int i = 0; i < _boxes.Count; i++)
        {
            var (r, a) = mattes[i];
            var own = new byte[r.Width * r.Height];
            for (int y = 0; y < r.Height; y++)
                for (int x = 0; x < r.Width; x++)
                {
                    int p = (r.Y + y) * W + r.X + x;
                    if (owner[p] == i) own[y * r.Width + x] = ToByte(a[y * r.Width + x]);
                }
            FillSmallHoles(own, r.Width, r.Height, HoleMaxFraction);
            if (MakeSubject(own, r, _boxes[i].Class, _boxes[i].Score, _boxMattes[i] is not null, minArea) is { } s)
            {
                subjects.Add(s);
                _subjectBox.Add(i);
            }
        }

        // 整张那遍补漏：一大块亮着、大部分没被框里的主体盖住
        var fg = new bool[N];
        for (int p = 0; p < N; p++) fg[p] = _salient[p] >= 0.5f;
        var (labels, count) = Components(fg, W, H);
        var compArea = new int[count + 1];
        var compCovered = new int[count + 1];
        var compBox = new PixelRect[count + 1];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int l = labels[y * W + x];
                if (l == 0) continue;
                compArea[l]++;
                if (best[y * W + x] >= 0.5f && owner[y * W + x] >= 0) compCovered[l]++;
                compBox[l] = compBox[l].Union(new PixelRect(x, y, 1, 1));
            }
        for (int l = 1; l <= count; l++)
        {
            if (compArea[l] < SalientMinFraction * N || compCovered[l] > SalientMaxCovered * compArea[l]) continue;
            int grow = Math.Max(2, Math.Max(compBox[l].Width, compBox[l].Height) / 50);
            var r = compBox[l].Inflate(grow).Intersect(new PixelRect(0, 0, W, H));
            var near = Dilate(labels, W, H, r, l, grow);
            var a = new byte[r.Width * r.Height];
            for (int y = 0; y < r.Height; y++)
                for (int x = 0; x < r.Width; x++)
                {
                    int p = (r.Y + y) * W + r.X + x, q = y * r.Width + x;
                    // 已经归了框里主体的像素（那个主体更亮）不再给它
                    if (near[q] && !(owner[p] >= 0 && best[p] >= _salient[p])) a[q] = ToByte(_salient[p]);
                }
            FillSmallHoles(a, r.Width, r.Height, HoleMaxFraction);
            if (MakeSubject(a, r, -1, compArea[l] / (float)N, false, minArea) is { } s)
            {
                subjects.Add(s);
                _subjectBox.Add(-1);
            }
        }
        return new SubjectSet { Width = W, Height = H, Subjects = subjects };
    }

    private static byte ToByte(float v) => (byte)Math.Clamp(v * 255f + 0.5f, 0, 255);

    /// <summary>透明度收紧到 ≥ 1 的范围；≥ 128 的面积不够就不要。</summary>
    private static Subject? MakeSubject(byte[] a, PixelRect r, int cls, float score, bool refined, int minArea)
    {
        int area = 0, l = int.MaxValue, t = int.MaxValue, rr = -1, b = -1;
        for (int y = 0; y < r.Height; y++)
            for (int x = 0; x < r.Width; x++)
            {
                byte v = a[y * r.Width + x];
                if (v == 0) continue;
                if (v >= 128) area++;
                if (x < l) l = x; if (x > rr) rr = x; if (y < t) t = y; if (y > b) b = y;
            }
        if (area < Math.Max(1, minArea) || rr < 0) return null;
        var tight = PixelRect.FromEdges(r.X + l, r.Y + t, r.X + rr + 1, r.Y + b + 1);
        var alpha = new byte[tight.Width * tight.Height];
        for (int y = 0; y < tight.Height; y++) Array.Copy(a, (t + y) * r.Width + l, alpha, y * tight.Width, tight.Width);
        return new Subject { Class = cls, Score = score, Refined = refined, Bounds = tight, Alpha = alpha, Area = area };
    }

    /// <summary>
    /// 补小洞：透明度 &lt; 128、和外圈不连通、面积 &lt; 主体（≥ 128 部分）的 <paramref name="maxFraction"/> 的连通块，
    /// 每个像素换成洞边上一圈的平均透明度（一般是 255）。
    /// </summary>
    public static void FillSmallHoles(byte[] a, int w, int h, float maxFraction)
    {
        int area = 0;
        var bg = new bool[w * h];
        for (int i = 0; i < a.Length; i++) { bg[i] = a[i] < 128; if (!bg[i]) area++; }
        if (area == 0) return;
        var (labels, count) = Components(bg, w, h, eight: false);
        if (count == 0) return;
        var size = new int[count + 1];
        var touches = new bool[count + 1];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int l = labels[y * w + x];
                if (l == 0) continue;
                size[l]++;
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1) touches[l] = true;
            }
        var rimSum = new long[count + 1];
        var rimN = new int[count + 1];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (labels[y * w + x] != 0) continue;
                // 前景像素：给相邻的洞记一次
                int v = a[y * w + x];
                if (x > 0 && labels[y * w + x - 1] is var l1 and > 0) { rimSum[l1] += v; rimN[l1]++; }
                if (x < w - 1 && labels[y * w + x + 1] is var l2 and > 0) { rimSum[l2] += v; rimN[l2]++; }
                if (y > 0 && labels[(y - 1) * w + x] is var l3 and > 0) { rimSum[l3] += v; rimN[l3]++; }
                if (y < h - 1 && labels[(y + 1) * w + x] is var l4 and > 0) { rimSum[l4] += v; rimN[l4]++; }
            }
        int max = (int)(maxFraction * area);
        for (int i = 0; i < a.Length; i++)
        {
            int l = labels[i];
            if (l > 0 && !touches[l] && size[l] <= max && rimN[l] > 0) a[i] = (byte)(rimSum[l] / rimN[l]);
        }
    }

    /// <summary>连通块标号（1 开始；0 = 不是前景）。默认 8 连通。</summary>
    public static (int[] Labels, int Count) Components(bool[] fg, int w, int h, bool eight = true)
    {
        var labels = new int[w * h];
        int count = 0;
        var stack = new Stack<int>();
        for (int s = 0; s < fg.Length; s++)
        {
            if (!fg[s] || labels[s] != 0) continue;
            count++;
            labels[s] = count;
            stack.Push(s);
            while (stack.Count > 0)
            {
                int p = stack.Pop(), x = p % w, y = p / w;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0 || !eight && dx != 0 && dy != 0) continue;
                        int nx = x + dx, ny = y + dy;
                        if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                        int q = ny * w + nx;
                        if (fg[q] && labels[q] == 0) { labels[q] = count; stack.Push(q); }
                    }
            }
        }
        return (labels, count);
    }

    /// <summary>r 里离标号 l 的像素不超过 d 的位置。</summary>
    private static bool[] Dilate(int[] labels, int W, int H, PixelRect r, int l, int d)
    {
        var inside = new bool[r.Width * r.Height];
        for (int y = 0; y < r.Height; y++)
            for (int x = 0; x < r.Width; x++) inside[y * r.Width + x] = labels[(r.Y + y) * W + r.X + x] == l;
        var dist = DistanceTransform.ToNearest(inside, r.Width, r.Height);
        var res = new bool[inside.Length];
        float d2 = d * d;
        for (int i = 0; i < res.Length; i++) res[i] = dist[i] <= d2;
        return res;
    }
}
