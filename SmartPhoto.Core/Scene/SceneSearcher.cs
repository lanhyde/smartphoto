using SmartPhoto.Core.Storage;

namespace SmartPhoto.Core.Scene;

/// <summary>
/// 搜索框里的一个词 → 按内容匹配的照片 id（式样书第 5 节、8.3 节）。
///   · 文字编码器第一次搜索时才加载（约 1 秒），<see cref="IdleUnload"/> 没人搜就卸载（int8 的文字模型约 300 MB 内存）。
///   · 特征从数据库读进来建成 <see cref="SceneMatcher"/> 缓存着；后台分析出了新结果时 <see cref="Invalidate"/>，下次搜索再重读。
///   · 同一个词的结果也缓存（一次搜索里 PhotoSearch 只问一次，但结果刷新时会再问）。
/// 可以多线程同时调用。
/// </summary>
public sealed class SceneSearcher : IDisposable
{
    /// <summary>多久没人搜就卸载文字模型。</summary>
    public static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(5);

    private readonly Func<int, List<(long PhotoId, float[] Vector)>> _readEmbeddings;
    private readonly Func<int?> _readModelVersion;
    private readonly Func<bool> _enabled;
    private readonly Func<Func<string, float[]>> _loadEncoder;
    private readonly Action? _unloadEncoder;
    private readonly object _lock = new();
    private readonly Timer _idleTimer;

    private readonly IReadOnlyList<string> _rivalWords;
    private readonly Func<IReadOnlySet<long>>? _readFacePhotos;
    private readonly IReadOnlyList<(string Male, string Female)> _genderWords;
    private Func<string, float[]>? _encoder;
    private float[][] _rivals = [];
    private (float[] Male, float[] Female)[] _gender = [];
    private int _encoderVersion;
    private SceneMatcher? _matcher;
    private int _matcherVersion;
    private readonly Dictionary<string, float[]> _textCache = new(StringComparer.Ordinal);

    /// <param name="loadEncoder">加载文字编码器（在调用线程上，约 1 秒）；返回词 → 特征。</param>
    /// <param name="unloadEncoder">卸载文字编码器（释放内存）。</param>
    /// <param name="rivalWords">别的动物（<see cref="SceneRivals.Words"/>）；null 时不比。</param>
    /// <param name="readFacePhotos">有人脸（能分组的）照片 id；搜男 / 女的词时才读（<see cref="SceneGender"/>）。null 时不比。</param>
    /// <param name="genderWords">比男 / 女用的几对词（<see cref="SceneGender.Pairs"/>）。</param>
    public SceneSearcher(Func<int, List<(long PhotoId, float[] Vector)>> readEmbeddings, Func<int?> readModelVersion,
        Func<bool> enabled, Func<Func<string, float[]>> loadEncoder, Action? unloadEncoder = null, IReadOnlyList<string>? rivalWords = null,
        Func<IReadOnlySet<long>>? readFacePhotos = null, IReadOnlyList<(string Male, string Female)>? genderWords = null)
    {
        (_readEmbeddings, _readModelVersion, _enabled, _loadEncoder, _unloadEncoder) =
            (readEmbeddings, readModelVersion, enabled, loadEncoder, unloadEncoder);
        _rivalWords = rivalWords ?? [];
        _readFacePhotos = readFacePhotos;
        _genderWords = genderWords ?? [];
        _idleTimer = new Timer(_ => Unload(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>应用里用的：特征读 <paramref name="db"/>，文字编码器从模型包文件夹加载。</summary>
    public static SceneSearcher Create(LibraryDatabase db, string modelDirectory, Func<bool> enabled)
    {
        SceneTextEncoder? loaded = null;
        return new SceneSearcher(db.GetSceneEmbeddings, () => SceneModels.TryReadVersion(modelDirectory), enabled,
            () =>
            {
                loaded?.Dispose();
                loaded = SceneTextEncoder.Load(modelDirectory);
                return loaded.Encode;
            },
            () => { loaded?.Dispose(); loaded = null; }, SceneRivals.Words,
            () => db.GetPhotoIdsWithFaces(Faces.FaceKind.Person, groupableOnly: true), SceneGender.Pairs);
    }

    /// <summary>最近一次搜索出的错（模型加载不了等）；没有为 null。</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// 按内容匹配这个词的照片 id。开关关着、模型包没下载、加载不了时返回 null（只是不按内容找，别的搜索照常，第 9 节）。
    /// </summary>
    public IReadOnlySet<long>? Search(string term) => Search(term, null);

    /// <summary>按内容匹配一整句（「sunset at the beach」），<paramref name="words"/> 是里面的实词（<see cref="SceneMatcher.MatchPhrase"/>）。</summary>
    public IReadOnlySet<long>? SearchPhrase(string phrase, IReadOnlyList<string> words) => Search(phrase, words);

    private IReadOnlySet<long>? Search(string term, IReadOnlyList<string>? phraseWords)
    {
        if (string.IsNullOrWhiteSpace(term) || !_enabled()) return null;
        if (_readModelVersion() is not { } version) return null;
        lock (_lock)
        {
            try
            {
                if (_encoder is null || _encoderVersion != version)
                {
                    _encoder = null;
                    _textCache.Clear();
                    _encoder = _loadEncoder();
                    _rivals = [.. _rivalWords.Select(_encoder)];
                    _gender = [.. _genderWords.Select(p => (_encoder(p.Male), _encoder(p.Female)))];
                    _encoderVersion = version;
                    _matcher = null;
                }
                if (_matcher is null || _matcherVersion != version)
                {
                    _matcher = new SceneMatcher(_readEmbeddings(version), rivals: _rivals);
                    _matcherVersion = version;
                }
                var key = term.Trim();
                var query = Encode(key);
                if (phraseWords is not null)
                {
                    var words = phraseWords.Select(Encode).ToList();
                    LastError = null;
                    return _matcher.MatchPhrase(query, words);
                }
                LastError = null;
                var matched = _matcher.Match(query);
                // 男 / 女：有人脸的照片按「男」「女」哪个更像来分；没有人脸的照照旧按标准分
                if (SceneGender.Of(key) is { } male && _gender.Length > 0 && _readFacePhotos?.Invoke() is { } faces)
                {
                    var result = new HashSet<long>(_matcher.MatchGender(male, _gender, faces));
                    foreach (var id in matched) if (!faces.Contains(id)) result.Add(id);
                    return result;
                }
                return matched;
            }
            catch (Exception e) when (e is SceneModelsUnavailableException or IOException or InvalidOperationException
                                          or Microsoft.ML.OnnxRuntime.OnnxRuntimeException or Microsoft.Data.Sqlite.SqliteException)
            {
                LastError = e.Message;
                return null;
            }
            finally
            {
                _idleTimer.Change(IdleUnload, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>词 → 特征，有缓存。只在拿着锁、文字模型加载好以后调用。</summary>
    private float[] Encode(string key)
    {
        if (_textCache.TryGetValue(key, out var v)) return v;
        v = _encoder!(key);
        if (_textCache.Count > 200) _textCache.Clear();
        _textCache[key] = v;
        return v;
    }

    /// <summary>后台分析出了新结果、关掉了开关、照片删了：下次搜索时重读特征。</summary>
    public void Invalidate()
    {
        lock (_lock) _matcher = null;
    }

    /// <summary>卸载文字模型和特征（没人搜一阵以后、关掉开关时）。</summary>
    public void Unload()
    {
        lock (_lock)
        {
            if (_encoder is not null) _unloadEncoder?.Invoke();
            _encoder = null;
            _matcher = null;
            _textCache.Clear();
        }
    }

    /// <summary>文字模型现在加载着没有（测试用）。</summary>
    public bool IsLoaded { get { lock (_lock) return _encoder is not null; } }

    public void Dispose()
    {
        _idleTimer.Dispose();
        Unload();
    }
}
