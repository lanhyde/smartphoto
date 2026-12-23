using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using SmartPhoto.Core.Cards;
using SmartPhoto.Core.Cutout;
using SmartPhoto.Core.Duplicates;
using SmartPhoto.Imaging;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace SmartPhoto.Controls.Cards;

/// <summary>
/// 贺卡的贴纸图层（docs/design/subject-cutout.md 第 9 节）：抠出来的主体，放在照片框上面、文字下面；
/// 拖动挪位置、拖右下角的把手缩放和转、滚轮缩放、Delete 删掉。贴纸的图只在编辑器开着时在内存里（贺卡不存工程）。
/// </summary>
public sealed partial class CardEditor
{
    private readonly Dictionary<string, CanvasBitmap> _stickerImages = [];
    private string? _selectedSticker;
    private bool _pickerForSticker;

    // 拖贴纸：按下时的贴纸和纸上的点
    private enum StickerDrag { None, Move, Handle }
    private StickerDrag _stickerDrag;
    private CardSticker? _stickerStart;
    private Vector2 _stickerStartMm;

    private CanvasBitmap? StickerImage(string key) => _stickerImages.GetValueOrDefault(key);

    /// <summary>把一张抠出来的贴纸加到贺卡上（放在中间、选中它）。</summary>
    public void AddSticker(CutoutBitmap sticker)
    {
        if (_doc is null || _addressMode) return;
        var key = Guid.NewGuid().ToString("N");
        // Win2D 的位图是预乘透明度的
        var px = new byte[sticker.Bgra.Length];
        for (int i = 0; i < px.Length; i += 4)
        {
            int a = sticker.Bgra[i + 3];
            px[i] = (byte)((sticker.Bgra[i] * a + 127) / 255);
            px[i + 1] = (byte)((sticker.Bgra[i + 1] * a + 127) / 255);
            px[i + 2] = (byte)((sticker.Bgra[i + 2] * a + 127) / 255);
            px[i + 3] = (byte)a;
        }
        _stickerImages[key] = CanvasBitmap.CreateFromBytes(CanvasDevice.GetSharedDevice(), px, sticker.Width, sticker.Height,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
        var s = CardStickers.Default(_doc.Template, key, key, sticker.Width, sticker.Height);
        _doc.AddSticker(s);
        SelectSticker(s.Id);
        Focus(FocusState.Programmatic);
    }

    private void ResetStickers()
    {
        _stickerImages.Clear();
        _selectedSticker = null;
        _stickerDrag = StickerDrag.None;
        _pickerForSticker = false;
    }

    private void SelectSticker(string? id)
    {
        if (id is not null) Select(null);   // 选贴纸时照片框不选
        if (_selectedSticker == id) { UpdateStickerUi(); return; }
        _selectedSticker = id;
        UpdateStickerUi();
        Preview.Invalidate();
    }

    /// <summary>右边「贴纸」那一块：删除按钮、印出来会不会糊。撤销以后选中的贴纸可能没有了。</summary>
    private void UpdateStickerUi()
    {
        if (_doc is null) return;
        if (_selectedSticker is not null && _doc.Sticker(_selectedSticker) is null) _selectedSticker = null;
        var s = _selectedSticker is null ? null : _doc.Sticker(_selectedSticker);
        StickerActions.Visibility = s is null ? Visibility.Collapsed : Visibility.Visible;
        string hint = _doc.State.Stickers.Count == 0
            ? L("从照片中提取人物、猫或物体，放到贺卡上。")
            : L("点击贴纸将其选中：拖动可移动位置，拖动右下角的圆点可缩放和旋转，滚轮可缩放，按 Delete 删除。");
        if (s is not null && s.Dpi < CardStickers.LowDpi) hint = L("贴纸放得过大，打印会模糊（原图分辨率不足）。");
        StickerHint.Text = hint;
        StickerHint.Opacity = s is not null && s.Dpi < CardStickers.LowDpi ? 1 : 0.7;
    }

    private void AddSticker_Click(object sender, RoutedEventArgs e)
    {
        _pickerForSticker = true;
        PickerFlyout.ShowAt(AddStickerButton);
    }

    private void DeleteSticker_Click(object sender, RoutedEventArgs e) => DeleteSelectedSticker();

    private bool DeleteSelectedSticker()
    {
        if (_doc is null || _selectedSticker is null) return false;
        _doc.RemoveSticker(_selectedSticker);
        SelectSticker(null);
        Focus(FocusState.Programmatic);
        return true;
    }

    /// <summary>换照片的面板里点了一张（加贴纸时）：选主体、做成贴纸、加进来。</summary>
    private async Task PickStickerFromAsync(DuplicateCandidate p)
    {
        if (_doc is null || XamlRoot is null) return;
        var recipe = await Task.Run(() => _recipeGetter?.Invoke(p.Id));
        var live = _liveResolver;
        var sticker = await StickerSubjectDialog.ShowAsync(XamlRoot, p.FullPath, recipe, () => live?.Invoke(p.Id));
        if (sticker is not null && IsOpen) AddSticker(sticker);
        Focus(FocusState.Programmatic);
    }

    // ---------------- 鼠标 ----------------

    /// <summary>这一点上的贴纸（后加的在上面，所以倒着找）。</summary>
    private CardSticker? StickerAt(Vector2 mm)
    {
        if (_doc is null) return null;
        var list = _doc.State.Stickers;
        for (int i = list.Count - 1; i >= 0; i--)
            if (CardStickers.Contains(list[i], mm.X, mm.Y)) return list[i];
        return null;
    }

    /// <summary>按在选中贴纸的把手上（屏幕上 <see cref="CardRenderer.StickerHandleDip"/> 加一点余量）。</summary>
    private bool OnHandle(CardSticker s, Point p)
    {
        var (hx, hy) = CardStickers.Handle(s);
        var h = Vector2.Transform(new Vector2((float)hx, (float)hy), PreviewTransform());
        return Vector2.Distance(h, new Vector2((float)p.X, (float)p.Y)) <= CardRenderer.StickerHandleDip + 5;
    }

    /// <summary>Preview_PointerPressed 先问这里：按在贴纸（或把手）上返回 true。</summary>
    private bool StickerPointerPressed(PointerRoutedEventArgs e, Point p)
    {
        if (_doc is null) return false;
        var mm = ToMm(p);
        var selected = _selectedSticker is null ? null : _doc.Sticker(_selectedSticker);
        StickerDrag mode;
        CardSticker? s;
        if (selected is not null && OnHandle(selected, p)) { s = selected; mode = StickerDrag.Handle; }
        else if (StickerAt(mm) is { } hit) { s = hit; mode = StickerDrag.Move; }
        else
        {
            SelectSticker(null);
            return false;
        }
        e.Handled = true;
        _doc.BringToFront(s.Id);
        SelectSticker(s.Id);
        if (Preview.CapturePointer(e.Pointer))
        {
            _stickerDrag = mode;
            _stickerStart = _doc.Sticker(s.Id);
            _stickerStartMm = mm;
            _dragPointer = e.Pointer.PointerId;
        }
        return true;
    }

    private bool StickerPointerMoved(Point p)
    {
        if (_stickerDrag == StickerDrag.None || _doc is null || _stickerStart is not { } start) return false;
        var mm = ToMm(p);
        var next = _stickerDrag == StickerDrag.Move
            ? start with { CenterX = start.CenterX + mm.X - _stickerStartMm.X, CenterY = start.CenterY + mm.Y - _stickerStartMm.Y }
            : CardStickers.DragHandle(start, CardStickers.Handle(start), (mm.X, mm.Y), _doc.Template);
        _doc.SetSticker(next);
        return true;
    }

    private bool StickerPointerReleased()
    {
        if (_stickerDrag == StickerDrag.None) return false;
        _stickerDrag = StickerDrag.None;
        _stickerStart = null;
        _doc?.EndCoalescing();
        UpdateStickerUi();
        return true;
    }

    private bool StickerWheel(PointerRoutedEventArgs e, Vector2 mm, int delta)
    {
        if (_doc is null || StickerAt(mm) is not { } s) return false;
        e.Handled = true;
        SelectSticker(s.Id);
        _doc.SetSticker(CardStickers.Zoom(s, Math.Pow(1.0015, delta), _doc.Template));
        UpdateStickerUi();
        _wheelIdle.Stop();
        _wheelIdle.Start();
        return true;
    }
}
