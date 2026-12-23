using System.Collections.Immutable;

namespace SmartPhoto.Core.Cards;

/// <summary>一个照片框里放的照片；<see cref="Placement"/> 为 null 时用默认位置（铺满、对着人脸，由界面按照片大小算）。</summary>
public sealed record CardFramePhoto(long PhotoId, CardPlacement? Placement);

/// <summary>
/// 一张贺卡某一刻的样子（不可变，撤销就是回到上一个）：模板、每个框放的照片、改过的文字、用户选进来的照片（按顺序）、
/// 贴纸（后面的画在上面；换模板时留着，位置限在新的纸上）。
/// 改过的文字按文字框的 id 存，换模板时 id 一样的文字框接着用；换回原来的模板时也还在。
/// </summary>
public sealed record CardState(
    CardTemplate Template,
    ImmutableDictionary<string, CardFramePhoto> Frames,
    ImmutableDictionary<string, string> Texts,
    ImmutableList<long> Photos,
    ImmutableList<CardSticker> Stickers);

/// <summary>
/// 编辑器里正在做的贺卡（docs/design/greeting-cards.md 第 2、4 节）：换模板、换照片、调位置、改文字，都能撤销 / 重做。
/// 拖动、连续打字这类一下一下的改动用同一个 <c>coalesceKey</c> 合成一步撤销；松开鼠标、离开输入框时调 <see cref="EndCoalescing"/>。
/// 第一版不保存工程：<see cref="IsDirty"/> 只用来关掉时问一下。
/// </summary>
public sealed class CardDocument
{
    private readonly Stack<CardState> _undo = new(), _redo = new();
    private string? _coalesceKey;
    private CardState _saved;

    /// <param name="year">贺卡是哪一年的（生肖、默认文字里的 {year} {reiwa} {eto}）；不给就按今天算（<see cref="CardZodiac.CardYear"/>）。</param>
    public CardDocument(CardTemplate template, IReadOnlyList<long> photos, int? year = null)
    {
        Year = year ?? CardZodiac.CardYear(DateTime.Today);
        var list = photos.Distinct().ToImmutableList();
        State = new CardState(template, Assign(template, [], list), ImmutableDictionary<string, string>.Empty, list, []);
        _saved = State;
    }

    public CardState State { get; private set; }
    public int Year { get; }
    public CardTemplate Template => State.Template;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>存为图片以后又改过（或者从来没存过、但改过）。</summary>
    public bool IsDirty => !ReferenceEquals(State, _saved);

    /// <summary>每次改动、撤销、重做以后。</summary>
    public event EventHandler? Changed;

    public void MarkSaved() => _saved = State;

    public CardFramePhoto? PhotoIn(string frameId) => State.Frames.GetValueOrDefault(frameId);

    /// <summary>文字框现在的文字：改过的，没改过就是模板的默认文字。</summary>
    public string TextFor(string textId, CardLanguage lang)
    {
        if (State.Texts.TryGetValue(textId, out var t)) return t;
        return State.Template.Texts.FirstOrDefault(x => x.Id == textId) is { } box ? DefaultText(box, lang) : "";
    }

    /// <summary>模板的默认文字，年份占位换成这张卡的年份。</summary>
    public string DefaultText(CardTextBox box, CardLanguage lang) => CardZodiac.Expand(box.Default.Pick(lang), Year, lang);

    // ---------------- 改动 ----------------

    /// <summary>换模板：原来第 1、2… 个框的照片放进新模板的第 1、2… 个框，位置回到默认；新模板框多时用选进来的、还没放的照片补上。</summary>
    public void SetTemplate(CardTemplate template)
    {
        if (template.Id == State.Template.Id) return;
        var order = State.Template.Photos.Select(f => State.Frames.GetValueOrDefault(f.Id)?.PhotoId).ToList();
        Apply(State with
        {
            Template = template,
            Frames = Assign(template, order, State.Photos),
            Stickers = State.Stickers.Select(s => CardStickers.Clamp(s, template)).ToImmutableList(),
        }, null);
    }

    /// <summary>改文字（<paramref name="coalesce"/>：连续打字合成一步撤销）。和默认文字一样时不算改过。</summary>
    public void SetText(string textId, string text, CardLanguage lang, bool coalesce = true)
    {
        var box = State.Template.Texts.FirstOrDefault(x => x.Id == textId);
        if (box is null || TextFor(textId, lang) == text) return;
        var texts = text == DefaultText(box, lang) ? State.Texts.Remove(textId) : State.Texts.SetItem(textId, text);
        Apply(State with { Texts = texts }, coalesce ? "text:" + textId : null);
    }

    /// <summary>调照片在框里的位置（拖动、滚轮）；同一个框连续调合成一步撤销。</summary>
    public void SetPlacement(string frameId, CardPlacement placement)
    {
        if (State.Frames.GetValueOrDefault(frameId) is not { } fp || fp.Placement == placement) return;
        Apply(State with { Frames = State.Frames.SetItem(frameId, fp with { Placement = placement }) }, "place:" + frameId);
    }

    /// <summary>回到默认位置（双击）。</summary>
    public void ResetPlacement(string frameId)
    {
        if (State.Frames.GetValueOrDefault(frameId) is not { Placement: not null } fp) return;
        Apply(State with { Frames = State.Frames.SetItem(frameId, fp with { Placement = null }) }, null);
    }

    /// <summary>
    /// 这个框换成 <paramref name="photoId"/>：新照片加进选进来的照片里；它原来在别的框里的话两个框对调。位置都回到默认。
    /// </summary>
    public void ReplacePhoto(string frameId, long photoId)
    {
        if (State.Template.Photos.All(f => f.Id != frameId)) return;
        var current = State.Frames.GetValueOrDefault(frameId);
        if (current?.PhotoId == photoId) return;
        var frames = State.Frames;
        var other = frames.FirstOrDefault(kv => kv.Value.PhotoId == photoId).Key;
        if (other is not null)
            frames = current is null ? frames.Remove(other) : frames.SetItem(other, new CardFramePhoto(current.PhotoId, null));
        frames = frames.SetItem(frameId, new CardFramePhoto(photoId, null));
        var photos = State.Photos.Contains(photoId) ? State.Photos : State.Photos.Add(photoId);
        Apply(State with { Frames = frames, Photos = photos }, null);
    }

    /// <summary>照片被删掉、读不出来：从选进来的照片和框里拿掉（框空着，不算一步撤销——撤销回去也读不出来）。</summary>
    public void ForgetPhoto(long photoId)
    {
        if (!State.Photos.Contains(photoId)) return;
        var frames = State.Frames.Where(kv => kv.Value.PhotoId != photoId).ToImmutableDictionary();
        State = State with { Frames = frames, Photos = State.Photos.Remove(photoId) };
        _coalesceKey = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public CardSticker? Sticker(string id) => State.Stickers.FirstOrDefault(s => s.Id == id);

    /// <summary>加一张贴纸（放在最上面）。</summary>
    public void AddSticker(CardSticker sticker) =>
        Apply(State with { Stickers = State.Stickers.Add(CardStickers.Clamp(sticker, State.Template)) }, null);

    /// <summary>挪、缩放、转贴纸；同一张连续调合成一步撤销。</summary>
    public void SetSticker(CardSticker sticker)
    {
        int i = State.Stickers.FindIndex(s => s.Id == sticker.Id);
        if (i < 0) return;
        var next = CardStickers.Clamp(sticker, State.Template);
        if (next == State.Stickers[i]) return;
        Apply(State with { Stickers = State.Stickers.SetItem(i, next) }, "sticker:" + sticker.Id);
    }

    public void RemoveSticker(string id)
    {
        int i = State.Stickers.FindIndex(s => s.Id == id);
        if (i >= 0) Apply(State with { Stickers = State.Stickers.RemoveAt(i) }, null);
    }

    /// <summary>放到最上面（点到它时）。不算一步撤销。</summary>
    public void BringToFront(string id)
    {
        int i = State.Stickers.FindIndex(s => s.Id == id);
        if (i < 0 || i == State.Stickers.Count - 1) return;
        var s = State.Stickers[i];
        State = State with { Stickers = State.Stickers.RemoveAt(i).Add(s) };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void EndCoalescing() => _coalesceKey = null;

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Push(State);
        State = _undo.Pop();
        _coalesceKey = null;
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        _undo.Push(State);
        State = _redo.Pop();
        _coalesceKey = null;
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void Apply(CardState next, string? coalesceKey)
    {
        // 同一串连续改动（拖动、打字）只在开头存一次撤销点
        if (coalesceKey is null || coalesceKey != _coalesceKey || _undo.Count == 0) _undo.Push(State);
        _redo.Clear();
        _coalesceKey = coalesceKey;
        State = next;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>按顺序把照片放进模板的框：先按 <paramref name="order"/>（原来每个框的照片），空着的框再用 <paramref name="pool"/> 里还没放的。</summary>
    private static ImmutableDictionary<string, CardFramePhoto> Assign(CardTemplate template, IReadOnlyList<long?> order, IReadOnlyList<long> pool)
    {
        var frames = ImmutableDictionary.CreateBuilder<string, CardFramePhoto>();
        var used = new HashSet<long>();
        for (int i = 0; i < template.Photos.Count && i < order.Count; i++)
            if (order[i] is { } id && used.Add(id)) frames[template.Photos[i].Id] = new CardFramePhoto(id, null);
        using var rest = pool.Where(id => !used.Contains(id)).GetEnumerator();
        foreach (var f in template.Photos)
        {
            if (frames.ContainsKey(f.Id)) continue;
            if (!rest.MoveNext()) break;
            frames[f.Id] = new CardFramePhoto(rest.Current, null);
        }
        return frames.ToImmutable();
    }
}
