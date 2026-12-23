using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.UI.Xaml;
using SmartPhoto.Core.Editing;

namespace SmartPhoto.Controls.Editor;

/// <summary>
/// 撤销 / 重做。配方是不可变的记录，历史就是"之前的配方"的栈，撤销 = 换回上一份，不涉及像素。
///   · 每次改动前把旧配方压栈，新的改动清空重做栈；
///   · 连续拖同一个滑块（1.2 秒内、同一个 key）合并成一步，不会每动一像素占一步；
///   · 拖裁剪框从按下到松开算一步；
///   · 历史只在这次编辑里有效，「完成」或「取消」后清空。
/// </summary>
public sealed partial class PhotoEditor
{
    private const int MaxHistory = 200;
    private static readonly TimeSpan s_coalesceWindow = TimeSpan.FromMilliseconds(1200);

    private readonly List<EditRecipe> _undo = [];
    private readonly Stack<EditRecipe> _redo = new();
    private string? _lastKey;
    private DateTime _lastChange;

    /// <summary>
    /// 用户改了配方：换成 next 并记进历史。key 相同、而且离上次改动很近的连续改动合并成一步（null = 从不合并）。
    /// 调用方负责之后的界面刷新（Changed()）。
    /// </summary>
    private void Apply(string? key, EditRecipe next)
    {
        var before = _recipe;
        _recipe = next;
        if (next == before) return;
        bool coalesce = key is not null && key == _lastKey && DateTime.UtcNow - _lastChange < s_coalesceWindow && _redo.Count == 0;
        if (!coalesce) PushHistory(before, key);
        _lastKey = key;
        _lastChange = DateTime.UtcNow;
        UpdateHistoryButtons();
    }

    private void PushHistory(EditRecipe before, string? key)
    {
        _undo.Add(before);
        if (_undo.Count > MaxHistory) _undo.RemoveAt(0);
        _redo.Clear();
        _lastKey = key;
        _lastChange = DateTime.UtcNow;
    }

    private void ClearHistory()
    {
        _undo.Clear();
        _redo.Clear();
        _lastKey = null;
        UpdateHistoryButtons();
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(_recipe);
        _recipe = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        AfterHistoryJump();
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Add(_recipe);
        _recipe = _redo.Pop();
        AfterHistoryJump();
    }

    /// <summary>撤销/重做之后：控件跟着配方走，需要时把对应的视频帧取出来。</summary>
    private void AfterHistoryJump()
    {
        _lastKey = null;   // 撤销之后再拖滑块，算新的一步
        _candidate?.Dispose();
        _candidate = null;
        ScrubVideo.Visibility = Visibility.Collapsed;
        SyncControls();
        if (_mode == Mode.Filter) RefreshFilterPreviews();
        _ = EnsureKeyFrameLoadedAsync();
        _ = EnsureLongExposureLoadedAsync();
        RefreshEffectVideo();
        UpdateLiveStatus();
        Changed();
    }

    /// <summary>配方里选的视频帧还没取到（比如撤销回了以前选的那一帧）：取出来，取到之前先显示原照片。</summary>
    private async System.Threading.Tasks.Task EnsureKeyFrameLoadedAsync()
    {
        if (_recipe.KeyFrameMs is not { } ms || _keyFrame?.Ms == ms || _livePath is null) return;
        var slot = await LoadFrameAsync(ms, CancellationToken.None);
        if (slot is null) return;
        if (_recipe.KeyFrameMs != ms) { slot.Dispose(); return; }
        _keyFrame?.Dispose();
        _keyFrame = slot;
        Preview.Invalidate();
    }

    private void UpdateHistoryButtons()
    {
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();
}
