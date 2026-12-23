namespace SmartPhoto.Core.Import;

/// <summary>一项导入要放到哪里（式样书 3.4）。</summary>
public abstract record ImportPlacement
{
    /// <summary>放到这里（实况照片的视频和照片同一个文件夹、同一个文件名后缀）。</summary>
    public sealed record Place(string MainPath, string? LiveVideoPath) : ImportPlacement;

    /// <summary>目标位置已经有同一个文件（同名同大小）：不复制，当作已导入。</summary>
    public sealed record AlreadyThere(string ExistingPath) : ImportPlacement;
}

/// <summary>
/// 导入的文件布局：<c>&lt;根&gt;\yyyy\MM\原文件名</c>。
/// 先复制到根下的隐藏临时目录（同一个盘，最后一步只是改名），确认完整后才移到最终位置。
/// </summary>
public static class ImportPlanner
{
    /// <summary>临时目录的名字（扫描器跳过隐藏文件夹，半截文件不会进图库）。</summary>
    public const string StagingFolderName = ".smartphoto-import";

    /// <summary>空间检查时给目标盘留的余量。</summary>
    public const long ReserveBytes = 1L << 30;

    /// <summary>最多试多少个重名后缀，超过就报错（正常不会发生）。</summary>
    private const int MaxSuffix = 999;

    public static string MonthFolder(string root, DateTime date) =>
        Path.Combine(root, date.Year.ToString("0000"), date.Month.ToString("00"));

    public static string StagingRoot(string root) => Path.Combine(root, StagingFolderName);

    public static string StagingFolder(string root, string sessionId) => Path.Combine(StagingRoot(root), sessionId);

    /// <summary>
    /// 决定这一项的最终路径。<paramref name="sizeOf"/> 返回某个路径上已有文件的大小，没有文件返回 null。
    ///   · 目标没有同名文件：就放这里；
    ///   · 有同名、同大小、内容也相同的（<paramref name="sameContent"/>；没给时只看大小）：认为是同一个文件，不再复制；
    ///   · 有同名、不同大小（或不同内容）的：加后缀「IMG_1234 (1).HEIC」，实况视频用同一个后缀（「IMG_1234 (1).MOV」）保持配对。
    /// </summary>
    /// <param name="date">放进哪个月份文件夹：复制后从文件里读到的拍摄时间，读不到用设备给的日期。</param>
    /// <param name="sameContent">同名、同大小时再比一次内容（参数是已有文件的路径）：换了手机，IMG_0001 这种名字会重新编号。</param>
    public static ImportPlacement Place(string root, DateTime date, string mainName, long mainSize, string? liveVideoName, Func<string, long?> sizeOf,
        Func<string, bool>? sameContent = null)
    {
        var folder = MonthFolder(root, date);
        var stem = Path.GetFileNameWithoutExtension(mainName);
        var ext = Path.GetExtension(mainName);
        var liveExt = liveVideoName is null ? null : Path.GetExtension(liveVideoName);

        for (int n = 0; n <= MaxSuffix; n++)
        {
            var suffix = n == 0 ? "" : $" ({n})";
            var main = Path.Combine(folder, stem + suffix + ext);
            var live = liveExt is null ? null : Path.Combine(folder, stem + suffix + liveExt);
            var existing = sizeOf(main);
            if (existing == mainSize && (sameContent is null || sameContent(main))) return new ImportPlacement.AlreadyThere(main);
            if (existing is null && (live is null || sizeOf(live) is null)) return new ImportPlacement.Place(main, live);
        }
        throw new IOException(L($"{folder} 中同名文件过多：{mainName}"));
    }

    /// <summary>
    /// 用真实文件系统判断（<see cref="Place(string, DateTime, string, long, string?, Func{string, long?}, Func{string, bool}?)"/> 的常用形式）。
    /// <paramref name="copiedMain"/>：已经复制到本机的主文件，同名同大小时和它逐字节比较。
    /// </summary>
    public static ImportPlacement Place(string root, DateTime date, string mainName, long mainSize, string? liveVideoName, string? copiedMain = null) =>
        Place(root, date, mainName, mainSize, liveVideoName, p => File.Exists(p) ? new FileInfo(p).Length : null,
            copiedMain is null ? null : p => SameBytes(p, copiedMain));

    /// <summary>两个文件内容是否相同（调用方已确认大小相同）。读不了的当作相同：宁可不复制，也不多出一份。</summary>
    public static bool SameBytes(string a, string b)
    {
        try
        {
            using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (fa.Length != fb.Length) return false;
            var ba = new byte[1 << 16];
            var bb = new byte[1 << 16];
            while (true)
            {
                int na = fa.ReadAtLeast(ba, ba.Length, throwOnEndOfStream: false);
                int nb = fb.ReadAtLeast(bb, bb.Length, throwOnEndOfStream: false);
                if (na != nb || !ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb))) return false;
                if (na == 0) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>目标盘剩余空间够不够（留 <see cref="ReserveBytes"/> 余量）。</summary>
    public static bool HasEnoughSpace(long neededBytes, long freeBytes) => freeBytes - ReserveBytes >= neededBytes;
}
