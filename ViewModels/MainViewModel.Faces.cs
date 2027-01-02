using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Core.Faces;
using SmartPhoto.Core.Ocr;
using SmartPhoto.Core.Storage;
using SmartPhoto.Imaging;

namespace SmartPhoto.ViewModels;

/// <summary>人物与宠物：后台识别的调度、开关、设置页上的状态（式样书 docs/design/people-pets.md）。</summary>
public sealed partial class MainViewModel
{
    private FaceStats? _faceStats;
    private DateTime _lastFaceStatsRead;
    private bool _readingFaceStats;
    private SynchronizationContext? _faceUiContext;

    private FaceAnalyzer? Faces => _library.Faces;
    private FaceAvatarService? _faceAvatars;

    /// <summary>人物页的头像缓存（LocalStateaces）。</summary>
    public FaceAvatarService FaceAvatars => _faceAvatars ??= new FaceAvatarService(_library.Database, Path.Combine(DataDirectory, "faces"));

    /// <summary>人物识别能不能用（模型在、能加载）。</summary>
    public bool PeopleAvailable => Faces is { } f && f.Status.Phase != FacePhase.Unavailable;

    /// <summary>人物识别的进度（人物页上显示）。</summary>
    public FaceAnalysisStatus? FaceAnalysis => Faces?.Status;

    /// <summary>设置 › 人物与宠物里的状态行。</summary>
    [ObservableProperty]
    public partial string FaceStatus { get; set; } = "";

    /// <summary>识别出了新结果（UI 线程上触发）。第 4 步人物页刷新用。</summary>
    public event EventHandler? FaceResultsChanged;

    /// <summary>「识别人物和宠物」开着没有。</summary>
    public bool PeopleEnabled => Faces?.Enabled ?? false;

    /// <summary>启动时调一次：设置暂停条件，开始识别（升到 v16 后第一次会识别整个图库，约一小时）。</summary>
    private void StartFaces()
    {
        if (Faces is not { } f) return;
        _faceUiContext = SynchronizationContext.Current;
        // 投递到 UI 线程的回调里抛异常会直接结束进程（0xC000027B），所以兜住
        FaceResultsChanged += (_, _) => _personsCache = null;
        f.ResultsChanged += (_, _) => _faceUiContext?.Post(_ =>
        {
            try { _lastFaceStatsRead = default; FaceResultsChanged?.Invoke(this, EventArgs.Empty); RequestMemoriesSoon(); }
            catch (Exception ex) { App.LogCrash("人物识别结果", ex); }
        }, null);
        // 扫描、导入、补缩略图、重复分析、文字识别都闲下来以后做；私密相册在移动时也停（8.3 节）
        f.IsPaused = () => AppPurpose.IsSimple || IsScanning || ImportBusy() || _vaultBusy || Thumbnails.GetStats().IsBackgroundRunning
                           || Duplicates?.Status.Phase is not (null or DuplicateAnalysisPhase.Idle)
                           || Ocr?.Status.Phase is not (null or OcrPhase.Idle);
        if (!AppSettings.PeopleEnabled)
        {
            f.StartDisabled();
            _ = Task.Run(FaceAvatars.DeleteAll);
        }
        // 没主的头像（上次退出后照片删了、重新识别过）
        else _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(30)); FaceAvatars.SweepOrphans(); });
        f.Request();
    }

    private void RequestFaces() => Faces?.Request();

    /// <summary>设置里的开关。关掉时停下识别、删掉全部人脸、宠物数据和名字（调用方先确认）。</summary>
    public async Task SetPeopleEnabledAsync(bool enabled)
    {
        if (Faces is not { } f || f.Enabled == enabled) return;
        AppSettings.PeopleEnabled = enabled;
        if (enabled) f.Enable();
        else
        {
            await f.DisableAndDeleteAllAsync();
            await Task.Run(FaceAvatars.DeleteAll);
        }
        _lastFaceStatsRead = default;
        await UpdateFaceStatusAsync();
        AfterPeopleEdit();
    }

    // ---------------- 人物页（第 6 节：起名字、合并、藏起来） ----------------

    public Task<IReadOnlyList<PersonSummary>> GetPersonsAsync() => Task.Run(_library.Database.GetPersons);

    public Task<HashSet<long>> GetPersonPhotoIdsAsync(long personId) => Task.Run(() => _library.Database.GetPersonPhotoIds(personId));

    public Task<IReadOnlyList<long>> FindPersonsByNameAsync(FaceKind kind, string name, long exceptId) =>
        Task.Run(() => _library.Database.FindPersonsByName(kind, name, exceptId));

    public async Task RenamePersonAsync(long personId, string? name)
    {
        await Task.Run(() => _library.Database.RenamePerson(personId, name));
        AfterPeopleEdit();
    }

    public async Task SetPersonHiddenAsync(long personId, bool hidden)
    {
        await Task.Run(() => _library.Database.SetPersonHidden(personId, hidden));
        AfterPeopleEdit();
    }

    /// <summary>把 from 合并进 into。返回撤销用的记录（合并不了时 null）。</summary>
    public async Task<PersonMergeUndo?> MergePersonsAsync(long from, long into)
    {
        var undo = await Task.Run(() => _library.Database.MergePersons(from, into));
        AfterPeopleEdit();
        return undo;
    }

    /// <summary>给没有头像（或头像那张看不到了）的人重新挑一张（后台线程；时间线刷新时调）。</summary>
    private void FixPersonCovers()
    {
        if (!PeopleEnabled) return;
        try
        {
            foreach (var kind in new[] { FaceKind.Person, FaceKind.Cat, FaceKind.Dog }) _library.Database.PickMissingCovers(kind);
        }
        catch (Exception ex) { App.LogCrash("人物头像", ex); }
    }

    // ---------------- 搜索、大图（第 6 步） ----------------

    /// <summary>搜索框：名字和这个词匹配的人 / 宠物的照片（后台线程调用）。</summary>
    public PersonNameMatch? SearchPersonNames(string term) => PeopleEnabled ? _library.Database.SearchPersonNames(term) : null;

    private Task<IReadOnlyList<PersonSummary>>? _personsCache;

    /// <summary>
    /// 大图信息里的「人物」：这张照片里认出的、人物页上有的（没藏起来、照片够的）人和宠物。人在前、宠物在后，起了名字的在前。
    /// </summary>
    public async Task<IReadOnlyList<PersonSummary>> GetPhotoPeopleAsync(long photoId)
    {
        if (!PeopleEnabled) return [];
        var ids = await Task.Run(() => _library.Database.GetPhotoPersonIds(photoId));
        if (ids.Count == 0) return [];
        // 人物列表缓存起来（翻大图时每张都要），人物有变化时（FaceResultsChanged）重读
        var all = await (_personsCache ??= GetPersonsAsync());
        var byId = new Dictionary<long, PersonSummary>();
        foreach (var p in all) byId[p.Id] = p;
        return ids.Select(id => byId.GetValueOrDefault(id)).OfType<PersonSummary>()
            .Where(p => !p.Hidden && PeopleShelf.Shown(p))
            .OrderBy(p => p.Kind != FaceKind.Person).ThenBy(p => p.Name is null).ToList();
    }

    // ---------------- 改错（第 5 步） ----------------

    /// <summary>「这不是 ××」：这个人在这几张照片里的脸拿出来。返回撤销用的记录（没拿掉任何脸时 null）。</summary>
    public async Task<FaceRejectUndo?> RejectFacesAsync(long personId, IReadOnlyCollection<long> photoIds)
    {
        var undo = await Task.Run(() => _library.Database.RejectFaces(personId, photoIds));
        AfterPeopleEdit();
        return undo;
    }

    public async Task<bool> UndoRejectFacesAsync(FaceRejectUndo undo)
    {
        bool ok = await Task.Run(() => _library.Database.UndoRejectFaces(undo));
        AfterPeopleEdit();
        return ok;
    }

    /// <summary>「可能也是 ××」最多列这么多张。</summary>
    public const int MaxFaceSuggestions = 200;

    /// <summary>「可能也是 ××」的候选：脸、所在的照片（只要图库里看得到的），按接近程度从高到低。</summary>
    public Task<IReadOnlyList<FaceCropSource>> SuggestFacesAsync(long personId)
    {
        var timeline = Timeline;
        return Task.Run<IReadOnlyList<FaceCropSource>>(() =>
        {
            var list = new List<FaceCropSource>();
            foreach (var (faceId, _) in _library.Database.SuggestFaces(personId))
            {
                if (_library.Database.GetFaceCropSource(faceId) is { } src && timeline.IndexOf(src.PhotoId) >= 0) list.Add(src);
                if (list.Count >= MaxFaceSuggestions) break;
            }
            return list;
        });
    }

    /// <summary>「可能也是 ××」里点了「是」/「不是」（一张一张，不发通知；看完以后调 NotifyPeopleChanged）。</summary>
    public Task<bool> AnswerFaceSuggestionAsync(long faceId, long personId, bool yes) =>
        Task.Run(() => yes ? _library.Database.ConfirmFace(faceId, personId) : _library.Database.RejectFace(faceId, personId));

    public void NotifyPeopleChanged() => AfterPeopleEdit();

    /// <summary>
    /// 用户改了人物（起名字、合并、藏起来、「这不是 ××」、开关）：通知界面，马上要求重新算回忆（人物回忆的标题、照片跟着变，
    /// docs/design/person-memories.md 第 6 节）。后台识别出的新结果走 <see cref="RequestMemoriesSoon"/>（过一会儿再算）。
    /// </summary>
    private void AfterPeopleEdit()
    {
        FaceResultsChanged?.Invoke(this, EventArgs.Empty);
        Memories.Request();
    }

    public async Task<bool> UndoMergeAsync(PersonMergeUndo undo)
    {
        bool ok = await Task.Run(() => _library.Database.UndoMerge(undo));
        AfterPeopleEdit();
        return ok;
    }

    /// <summary>由缩略图状态的定时器调用（UI 线程）。数据库统计每 5 秒读一次。</summary>
    private async Task UpdateFaceStatusAsync()
    {
        if (Faces is not { } f) { FaceStatus = L("人物识别不可用。"); return; }
        if (!_readingFaceStats && DateTime.UtcNow - _lastFaceStatsRead > TimeSpan.FromSeconds(5))
        {
            _readingFaceStats = true;
            _lastFaceStatsRead = DateTime.UtcNow;
            try { _faceStats = await Task.Run(() => _library.Database.GetFaceStats(f.ModelVersion)); }
            catch { }
            finally { _readingFaceStats = false; }
        }
        FaceStatus = FormatFaceStatus(f.Status, _faceStats);
    }

    private static string FormatFaceStatus(FaceAnalysisStatus s, FaceStats? stats)
    {
        if (s.Phase == FacePhase.Off) return L("已关闭：不进行识别，也未保存任何人脸数据。");
        var head = s.Phase switch
        {
            FacePhase.Loading => L("正在加载模型"),
            FacePhase.Recognizing => L($"正在识别 {s.Done:N0} / {s.Total:N0}"),
            FacePhase.Waiting when AppPurpose.IsSimple => L("已暂停（当前用途为「简单看图和调色」）"),
            FacePhase.Waiting => L($"等待扫描、缩略图、重复分析或文字识别完成后继续（{s.Done:N0} / {s.Total:N0}）"),
            FacePhase.Unavailable => L("人物识别不可用"),
            FacePhase.Grouping => L("正在分组"),
            _ => L("空闲"),
        };
        var line = L($"人物识别：{head}");
        if (s.Device is { } d) line += d == InferenceDevice.DirectML ? L(" · 使用显卡（DirectML）") : L(" · 使用 CPU");
        if (stats is { } t)
            line += L($"\n已识别 {t.Done:N0} / {t.Photos:N0} 张；检测到人脸 {t.Faces:N0} 张（可分组 {t.GroupableFaces:N0}），猫狗 {t.Pets:N0} 只；失败 {t.Failed:N0} 张")
                    + L($"\n共分为 {t.People:N0} 个人物、{t.PetGroups:N0} 只宠物（含照片不足、未在人物页显示的）");
        if (s.LastError is not null) line += L($"\n最近一次{(s.Phase == FacePhase.Unavailable ? L("错误") : L("失败"))}：{s.LastError}");
        return line;
    }
}
