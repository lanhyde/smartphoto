using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Imaging;
using Windows.System;
using Windows.UI.Core;
using SmartPhoto.ViewModels;

namespace SmartPhoto.Controls.Viewer;

/// <summary>
/// 大图的主体模式（docs/design/subject-cutout.md 第 2 节）：照片变暗、找到的主体亮着带一圈光；点选、Shift 点加选、全部；
/// 拷贝成透明 PNG、存为 PNG、做成贴纸、用在贺卡、直接拖出去。抠的是编辑后的样子。
/// 盖在照片上的那层（<see cref="SubjectLayer"/>）在 ImageHost 里，跟着放大、平移走。
/// </summary>
public sealed partial class PhotoViewer
{
    private const int OverlaySide = 1024;

    private bool _subjectOpen;
    private bool _subjectBusy;
    private CutoutSession? _subject;
    private SubjectPickState? _pickState;
    private int _subjectVersion;        // 主体变了（CPU 上点到一个、单独抠细了）加 1：出图的缓存跟着换
    private CancellationTokenSource? _subjectCts;
    private (string Key, Task<CutoutBitmap?> Task)? _cut;
    private DispatcherQueueTimer? _introTimer;
    private DispatcherQueueTimer? _prerenderTimer;
    private DateTime _introStart;
    private DispatcherQueueTimer? _ribbonTimer;
    private DateTime _ribbonStart;

    /// <summary>点了「去设置」（没下载抠图模型时）：主窗口关掉大图、打开设置。</summary>
    public event EventHandler? OpenSettingsRequested;

    /// <summary>「用在贺卡」：(照片 id, 贴纸图) → 主窗口关掉大图、用这张照片做贺卡、把贴纸加上去。</summary>
    public event EventHandler<(long PhotoId, CutoutBitmap Sticker)>? StickerCardRequested;

    private bool CanCutout => CanEdit && !IsTrashMode && AppPurpose.IsFull;

    private SubjectPickState Pick => _pickState ??= new SubjectPickState(SubjectLayer, SubjectRibbonLayer);
    private HashSet<int> _selected => Pick.Selected;
    private int _hover => Pick.Hover;

    private bool StickerStyle => SubjectStickerToggle.IsChecked == true;

    private void SubjectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_subjectOpen) ExitSubjectMode(); else _ = EnterSubjectModeAsync();
        Focus(FocusState.Programmatic);
    }

    private void SubjectMenu_Click(object sender, RoutedEventArgs e) => _ = EnterSubjectModeAsync();

    /// <summary>换了一张照片（ShowAtAsync 里调）：退出主体模式，按钮跟着变。</summary>
    private void OnPhotoChangedForSubject()
    {
        ExitSubjectMode();
        SubjectButton.Visibility = CanCutout ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task EnterSubjectModeAsync()
    {
        if (_subjectOpen || _subjectBusy || !CanCutout) return;
        if (!CutoutService.ModelInstalled)
        {
            SubjectButton.IsChecked = false;
            ShowActionToast(L($"需先下载主体提取模型（约 {CutoutModelPackage.TotalBytes / 1_000_000} MB）"), L("前往设置"),
                () => { OpenSettingsRequested?.Invoke(this, EventArgs.Empty); return Task.CompletedTask; });
            return;
        }
        _subjectBusy = true;
        _subjectCts?.Cancel();
        var cts = new CancellationTokenSource();
        _subjectCts = cts;
        int index = _current;
        var photo = _index.Photos[index];
        var source = _index.GetFullPath(index);
        StopLive(immediate: true);
        SetTextOpen(false);
        SetLookupOpen(false);
        SubjectButton.IsChecked = true;
        LoadingRing.IsActive = true;
        ShowToast(CutoutService.IsLoaded ? L("正在查找主体…") : L("正在查找主体…（首次使用需加载模型）"), autoHide: false);
        try
        {
            var recipe = await Task.Run(() => GetRecipe(photo.Id));
            var session = await CutoutService.OpenAsync(source, recipe, () => LiveVideoFor(photo.Id, recipe), cts.Token);
            if (cts.IsCancellationRequested || index != _current || !IsOpen) return;
            if (session.Subjects.Subjects.Count == 0)
            {
                ShowToast(L("此照片中未找到主体"));
                return;
            }
            var overlay = await Task.Run(() => new SubjectOverlay(session.Subjects, OverlaySide));
            if (cts.IsCancellationRequested || index != _current || !IsOpen) return;
            ToastBorder.Visibility = Visibility.Collapsed;
            _subject = session;
            _subjectOpen = true;
            UpdateZoomBar();
            Pick.Clear();
            _cut = null;
            SubjectStickerToggle.IsChecked = false;
            Pick.SetOverlay(overlay);
            SubjectBar.Visibility = Visibility.Visible;
            UpdateSubjectBar();
            PlayIntro();
            StartRibbon();
            SchedulePrerender();
        }
        catch (OperationCanceledException) { }
        catch (CutoutModelUnavailableException ex)
        {
            ShowToast(L($"无法提取：{ex.Message}"));
        }
        catch (Exception ex)
        {
            App.LogCrash("抠出主体", ex);
            ShowToast(L($"无法提取：{ex.Message}"));
        }
        finally
        {
            _subjectBusy = false;
            if (index == _current) LoadingRing.IsActive = false;
            if (!_subjectOpen) SubjectButton.IsChecked = false;
        }
    }

    private void ExitSubjectMode()
    {
        _subjectCts?.Cancel();
        _introTimer?.Stop();
        _ribbonTimer?.Stop();
        _prerenderTimer?.Stop();
        SubjectButton.IsChecked = false;
        if (!_subjectOpen) return;
        _subjectOpen = false;
        UpdateZoomBar();
        _subject = null;
        _cut = null;
        Pick.Clear();
        SubjectBar.Visibility = Visibility.Collapsed;
    }

    private void SubjectDone_Click(object sender, RoutedEventArgs e)
    {
        ExitSubjectMode();
        Focus(FocusState.Programmatic);
    }

    // ---------------- 盖在照片上的那层 ----------------

    private void RenderOverlay(float glowScale = 1) => Pick.Render(glowScale);

    /// <summary>进场：暗下来，光亮一下再回到平常（约 0.7 秒）。</summary>
    private void PlayIntro()
    {
        if (!Motion.Enabled) { SubjectLayer.Opacity = 1; return; }
        _introStart = DateTime.UtcNow;
        SubjectLayer.Opacity = 0;
        _introTimer ??= CreateIntroTimer();
        _introTimer.Start();
    }

    private DispatcherQueueTimer CreateIntroTimer()
    {
        var t = DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(33);
        t.IsRepeating = true;
        t.Tick += (_, _) =>
        {
            double s = (DateTime.UtcNow - _introStart).TotalSeconds;
            if (!_subjectOpen || s >= 0.7)
            {
                t.Stop();
                SubjectLayer.Opacity = 1;
                RenderOverlay();
                return;
            }
            SubjectLayer.Opacity = Math.Min(1, s / 0.2);
            // 光先亮到 1.8 倍再落回来
            double p = Math.Clamp((s - 0.1) / 0.6, 0, 1);
            RenderOverlay((float)(1 + 0.8 * Math.Sin(Math.PI * p)));
        };
        return t;
    }

    /// <summary>
    /// 彩带：沿着主体轮廓一圈一圈地走（约 3.3 秒一圈），颜色慢慢变。跟着进场一起淡入；
    /// 系统关了动画效果时只画一帧不动的。
    /// </summary>
    private void StartRibbon()
    {
        _ribbonStart = DateTime.UtcNow;
        SubjectRibbonLayer.Opacity = Motion.Enabled ? 0 : 1;
        Pick.RenderRibbon(0);
        if (!Motion.Enabled) return;
        if (_ribbonTimer is null)
        {
            _ribbonTimer = DispatcherQueue.CreateTimer();
            _ribbonTimer.Interval = TimeSpan.FromMilliseconds(33);
            _ribbonTimer.IsRepeating = true;
            _ribbonTimer.Tick += (_, _) =>
            {
                if (!_subjectOpen) { _ribbonTimer.Stop(); return; }
                double s = (DateTime.UtcNow - _ribbonStart).TotalSeconds;
                SubjectRibbonLayer.Opacity = Math.Clamp((s - 0.15) / 0.5, 0, 1);
                Pick.RenderRibbon(s);
            };
        }
        _ribbonTimer.Start();
    }

    // ---------------- 选 ----------------

    /// <summary>ImageHost 上的点 → 哪个主体（-1 = 没有）。</summary>
    private int SubjectAt(Windows.Foundation.Point p) =>
        _subject is not { } s || ImageHost.Width <= 0 || ImageHost.Height <= 0 ? -1
        : SubjectPickState.HitTest(s.Subjects, p.X / ImageHost.Width, p.Y / ImageHost.Height);

    private void SubjectPointerMoved(PointerRoutedEventArgs e) => Pick.MoveTo(SubjectAt(e.GetCurrentPoint(ImageHost).Position));

    private void ImageHost_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_subjectOpen) Pick.MoveTo(-1);
    }

    private void SubjectTapped(TappedRoutedEventArgs e)
    {
        e.Handled = true;
        int k = SubjectAt(e.GetPosition(ImageHost));
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        Pick.Tap(k, shift);
        UpdateSubjectBar();
        SchedulePrerender();
        if (k >= 0 && _selected.Contains(k)) _ = RefineAsync(k);
    }

    private void SubjectAll_Click(object sender, RoutedEventArgs e)
    {
        SelectAllSubjects();
        Focus(FocusState.Programmatic);
    }

    private void SelectAllSubjects()
    {
        if (_subject is null) return;
        Pick.SelectAll();
        UpdateSubjectBar();
        SchedulePrerender();
    }

    /// <summary>CPU 上先只用整张那遍的透明度图：点到一个主体时对着它的框单独抠一遍（约几秒），抠好了换上。</summary>
    private async Task RefineAsync(int k)
    {
        if (_subject is not { } s || k >= s.Subjects.Subjects.Count) return;
        var sub = s.Subjects.Subjects[k];
        if (sub.Refined || sub.Class < 0) return;
        var ct = _subjectCts?.Token ?? CancellationToken.None;
        LoadingRing.IsActive = true;
        SubjectStatusText.Text = L($"正在细化{CocoClasses.ChineseName(sub.Class)}的边缘…");
        try
        {
            bool changed = await Task.Run(() => s.Refine(k, ct), ct);
            if (!changed || !ReferenceEquals(s, _subject)) return;
            var overlay = await Task.Run(() => new SubjectOverlay(s.Subjects, OverlaySide), ct);
            if (!ReferenceEquals(s, _subject)) return;
            _subjectVersion++;
            _cut = null;
            Pick.SetOverlay(overlay);
            SchedulePrerender();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { App.LogCrash("抠出主体（抠细）", ex); }
        finally
        {
            if (ReferenceEquals(s, _subject))
            {
                LoadingRing.IsActive = false;
                UpdateSubjectBar();
            }
        }
    }

    /// <summary>要拷贝、存、拖的主体：选了的；没选就是全部。</summary>
    private List<int> EffectiveSelection() => _subject is null ? [] : Pick.Effective();

    private void UpdateSubjectBar()
    {
        if (_subject is not { } s) return;
        var set = s.Subjects;
        SubjectStatusText.Text = _selected.Count == 0
            ? L($"已找到 {SubjectPickState.Names(set, Enumerable.Range(0, set.Subjects.Count))} · 点击主体以选择，按住 Shift 点击可多选")
            : L($"已选择 {SubjectPickState.Names(set, _selected.Order())}");
        SubjectAllButton.IsEnabled = _selected.Count < set.Subjects.Count;
    }

    private void SubjectSticker_Click(object sender, RoutedEventArgs e)
    {
        SchedulePrerender();
        Focus(FocusState.Programmatic);
    }

    // ---------------- 出图、拷贝、存、拖 ----------------

    private Task<CutoutBitmap?> CutAsync(IReadOnlyList<int> indices, bool sticker)
    {
        var session = _subject!;
        string key = $"{_subjectVersion}|{string.Join(",", indices)}|{sticker}";
        if (_cut is { } c && c.Key == key) return c.Task;
        var list = indices.ToList();
        var task = Task.Run(() => session.Cut(list, sticker));
        _cut = (key, task);
        return task;
    }

    /// <summary>选的东西停下来 0.3 秒就先在后台出图：按拷贝、拖出时不用等。</summary>
    private void SchedulePrerender()
    {
        if (_prerenderTimer is null)
        {
            _prerenderTimer = DispatcherQueue.CreateTimer();
            _prerenderTimer.Interval = TimeSpan.FromMilliseconds(300);
            _prerenderTimer.IsRepeating = false;
            _prerenderTimer.Tick += (_, _) =>
            {
                if (_subjectOpen && _subject is not null) _ = CutAsync(EffectiveSelection(), StickerStyle).ContinueWith(_ => { }, TaskScheduler.Default);
            };
        }
        _prerenderTimer.Stop();
        _prerenderTimer.Start();
    }

    private async Task<CutoutBitmap?> CurrentCutAsync(string busyText)
    {
        if (_subject is null) return null;
        var task = CutAsync(EffectiveSelection(), StickerStyle);
        if (!task.IsCompleted)
        {
            LoadingRing.IsActive = true;
            ShowToast(busyText, autoHide: false);
        }
        try { return await task; }
        finally { LoadingRing.IsActive = _subjectBusy; }
    }

    private string Describe(IReadOnlyList<int> idx)
    {
        if (_subject is not { } s) return L("主体");
        var subs = s.Subjects.Subjects;
        return idx.Count == 1 ? CocoClasses.ChineseName(subs[idx[0]].Class) : L($"{idx.Count} 个主体");
    }

    private void SubjectCopy_Click(object sender, RoutedEventArgs e)
    {
        _ = CopySubjectAsync();
        Focus(FocusState.Programmatic);
    }

    private async Task CopySubjectAsync()
    {
        if (_subject is not { } s) return;
        var idx = EffectiveSelection();
        try
        {
            var bmp = await CurrentCutAsync(L("正在提取…"));
            if (bmp is null || !ReferenceEquals(s, _subject)) return;
            await CutoutClipboard.CopyAsync(bmp, s.SourcePath);
            // 两句分开写，不把「贴纸」拼进句子（别的语言词序不同）
            ShowToast(StickerStyle
                ? L($"已复制贴纸：{Describe(idx)}（{bmp.Width} × {bmp.Height}，透明背景）")
                : L($"已复制：{Describe(idx)}（{bmp.Width} × {bmp.Height}，透明背景）"));
        }
        catch (Exception ex)
        {
            App.LogCrash("拷贝抠图", ex);
            ShowToast(L($"复制失败：{ex.Message}"));
        }
    }

    private async void SubjectSave_Click(object sender, RoutedEventArgs e)
    {
        if (_subject is not { } s) return;
        string? dest;
        try
        {
            var picker = new FileSavePicker(HostWindowId)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(s.SourcePath) + (StickerStyle ? L("_贴纸") : L("_主体")),
                DefaultFileExtension = ".png",
                SuggestedFolder = Path.GetDirectoryName(s.SourcePath) ?? "",
            };
            picker.FileTypeChoices.Add(L("PNG 图像（透明背景）"), new List<string> { ".png" });
            var result = await picker.PickSaveFileAsync();
            dest = result?.Path;
        }
        catch (Exception ex)
        {
            ShowToast(L($"无法打开保存对话框：{ex.Message}"));
            return;
        }
        Focus(FocusState.Programmatic);
        if (string.IsNullOrEmpty(dest)) return;
        try
        {
            var bmp = await CurrentCutAsync(L("正在保存…"));
            if (bmp is null) return;
            LoadingRing.IsActive = true;
            await CutoutService.SavePngAsync(bmp, dest);
            ShowToast(L($"已保存 {bmp.Width} × {bmp.Height}\n{dest}"));
        }
        catch (Exception ex)
        {
            App.LogCrash("存抠图", ex);
            ShowToast(L($"保存失败：{ex.Message}"));
        }
        finally { LoadingRing.IsActive = false; }
    }

    private async void SubjectCard_Click(object sender, RoutedEventArgs e)
    {
        if (_subject is null || _current < 0) return;
        long id = _index.Photos[_current].Id;
        try
        {
            var task = CutAsync(EffectiveSelection(), sticker: true);
            if (!task.IsCompleted) { LoadingRing.IsActive = true; ShowToast(L("正在制作贴纸…"), autoHide: false); }
            var bmp = await task;
            LoadingRing.IsActive = false;
            if (bmp is null) return;
            ExitSubjectMode();
            StickerCardRequested?.Invoke(this, (id, bmp));
        }
        catch (Exception ex)
        {
            LoadingRing.IsActive = false;
            App.LogCrash("抠图用在贺卡", ex);
            ShowToast(L($"贴纸制作失败：{ex.Message}"));
        }
    }

    /// <summary>主体模式里拖：按在主体上才拖，拖的是选中的（按在没选的主体上就拖那一个）。返回 false = 不能拖。</summary>
    private bool FillSubjectDrag(DragStartingEventArgs args)
    {
        if (_subject is not { } s || _hover < 0) return false;
        var idx = _selected.Contains(_hover) ? EffectiveSelection() : [_hover];
        bool sticker = StickerStyle;
        var task = CutAsync(idx, sticker);
        Imaging.DragOut.FillCutout(args, async () =>
        {
            var bmp = await task.ConfigureAwait(false);
            if (bmp is null) return null;
            var png = CutoutEncoding.Png(bmp);
            return await CutoutService.WriteTempPngAsync(png, s.SourcePath, "drag", sticker ? L("_贴纸") : L("_主体")).ConfigureAwait(false);
        });
        return true;
    }

    // ---------------- 按键 ----------------

    /// <summary>主体模式里的按键：Esc / S 退出，Ctrl+C 拷贝，Ctrl+A 全选。返回 true = 处理了。</summary>
    private bool HandleSubjectKey(VirtualKey key)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        switch (key)
        {
            case VirtualKey.Escape:
            case VirtualKey.S when !ctrl:
                ExitSubjectMode();
                return true;
            case VirtualKey.C when ctrl:
                _ = CopySubjectAsync();
                return true;
            case VirtualKey.A when ctrl:
                SelectAllSubjects();
                return true;
            default:
                return false;
        }
    }
}
