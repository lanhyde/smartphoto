namespace SmartPhoto.Core.Faces;

/// <summary>
/// 人物页头像的缓存文件（式样书 docs/design/people-pets.md 8.5 节）：LocalState\faces\{脸的 id}.jpg。
/// 人脸裁剪图和特征一样敏感：关掉人物识别时整个删掉，照片移进私密相册、脸没了时删掉没主的文件。
/// </summary>
public static class FaceAvatarFiles
{
    /// <summary>头像的边长（像素）。人物页上显示 96–120，留够高分屏的余量。</summary>
    public const int Size = 256;

    /// <summary>裁剪的正方形边长 = 脸框长边 × 这个倍数（带上一点头发、下巴）。</summary>
    public const double Padding = 1.6;

    public static string PathFor(string dir, long faceId) => Path.Combine(dir, $"{faceId}.jpg");

    /// <summary>
    /// 在一张 width × height 的图上，脸框（相对坐标）对应的正方形裁剪区域（像素）：以脸框中心为中心，边长是脸框长边的 Padding 倍；
    /// 超出图的边时往里挪，比图还大时缩到图的短边。
    /// </summary>
    public static (int X, int Y, int Side) CropSquare(int width, int height, float x, float y, float w, float h)
    {
        double side = Math.Max(w * width, h * height) * Padding;
        side = Math.Max(1, Math.Min(side, Math.Min(width, height)));
        double cx = (x + w / 2) * width, cy = (y + h / 2) * height;
        double left = Math.Clamp(cx - side / 2, 0, width - side), top = Math.Clamp(cy - side / 2, 0, height - side);
        int s = (int)Math.Floor(side);
        return ((int)Math.Round(left), (int)Math.Round(top), s);
    }

    /// <summary>删掉 keep 以外的头像文件（没主的：脸删了、照片移进私密相册、重新识别过）。返回删掉的个数。</summary>
    public static int SweepOrphans(string dir, IReadOnlySet<long> keep)
    {
        if (!Directory.Exists(dir)) return 0;
        int n = 0;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            // 写到一半的临时文件（*.tmp）也删
            if (Path.GetExtension(file) == ".jpg" && long.TryParse(name, out var id) && keep.Contains(id)) continue;
            try { File.Delete(file); n++; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return n;
    }

    /// <summary>整个缓存删掉（关掉人物识别时）。</summary>
    public static void DeleteAll(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, recursive: true); }
        catch (IOException) { SweepOrphans(dir, new HashSet<long>()); }
        catch (UnauthorizedAccessException) { SweepOrphans(dir, new HashSet<long>()); }
    }
}
