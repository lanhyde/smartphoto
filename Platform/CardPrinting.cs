using System;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Printing;
using Microsoft.UI.Dispatching;
using Windows.Graphics.Printing;

namespace SmartPhoto.Platform;

/// <summary>
/// 打印贺卡（docs/design/greeting-cards.md 第 5 节）：WinUI 3 没有打印控件，用 <see cref="PrintManagerInterop"/> 把系统打印对话框接到窗口上，
/// Win2D 的 <see cref="CanvasPrintDocument"/> 提供预览和打印内容（和预览、导出同一套渲染，由外面给的 draw 画）。
/// 第 0 步试出来的：<see cref="CanvasPrintDocument"/> 要在 UI 线程上新建、每次打印一个（同一个第二次用不会再有回调）；
/// 应用建议的明信片纸张默认不生效，所以把「纸张大小」放到对话框第一页，由用户选，贺卡按选的纸张摆。
/// 每个窗口建一个（<see cref="PrintManager"/> 按窗口拿，事件只挂一次）。
/// </summary>
internal sealed class CardPrinting
{
    private readonly IntPtr _hwnd;
    private readonly DispatcherQueue _queue;
    private CanvasPrintDocument? _document;
    private string _title = "";
    private bool _landscape;

    /// <summary>打印结束（已交给打印机 / 取消 / 失败），在 UI 线程上。</summary>
    public event Action<PrintTaskCompletion>? Completed;

    public CardPrinting(IntPtr hwnd, DispatcherQueue queue)
    {
        _hwnd = hwnd;
        _queue = queue;
        PrintManagerInterop.GetForWindow(hwnd).PrintTaskRequested += OnPrintTaskRequested;
    }

    /// <summary>
    /// 打开打印对话框（一页）。<paramref name="draw"/> 在 UI 线程上调用：画一页（纸的大小和可打印区域是 DIP）。
    /// 返回 false：对话框打不开（没有打印机之类）。
    /// </summary>
    public Task<bool> ShowAsync(string title, bool landscape, Action<CanvasDrawingSession, PrintPageDescription> draw) =>
        ShowAsync(title, landscape, 1, (ds, page, _) => draw(ds, page));

    /// <summary>
    /// 打开打印对话框，<paramref name="pageCount"/> 页（宛名面：每个收件人一页，预览可以翻页）。
    /// <paramref name="draw"/> 的第三个参数是第几页（从 0 开始）。
    /// </summary>
    public async Task<bool> ShowAsync(string title, bool landscape, int pageCount, Action<CanvasDrawingSession, PrintPageDescription, int> draw)
    {
        _title = title;
        _landscape = landscape;
        _document?.Dispose();
        var doc = new CanvasPrintDocument();
        doc.PrintTaskOptionsChanged += (d, a) =>
        {
            d.SetPageCount((uint)Math.Max(1, pageCount));
            d.InvalidatePreview();
        };
        doc.Preview += (d, a) => draw(a.DrawingSession, a.PrintTaskOptions.GetPageDescription(a.PageNumber), (int)a.PageNumber - 1);
        doc.Print += (d, a) =>
        {
            // 每建一个绘图会话就是新的一页
            for (int i = 0; i < Math.Max(1, pageCount); i++)
            {
                using var ds = a.CreateDrawingSession();
                draw(ds, a.PrintTaskOptions.GetPageDescription((uint)i + 1), i);
            }
        };
        _document = doc;
        try { return await PrintManagerInterop.ShowPrintUIForWindowAsync(_hwnd); }
        catch (Exception ex)
        {
            App.LogCrash("贺卡：打印对话框打不开", ex);
            return false;
        }
    }

    private void OnPrintTaskRequested(PrintManager sender, PrintTaskRequestedEventArgs e)
    {
        var doc = _document;
        if (doc is null) return;
        var task = e.Request.CreatePrintTask(_title, src => src.SetSource(doc));
        // 只是建议：用户不勾「允许应用更改我的打印首选项」时打印机用自己的默认纸张
        task.Options.MediaSize = PrintMediaSize.JapanHagakiPostcard;
        task.Options.Orientation = _landscape ? PrintOrientation.Landscape : PrintOrientation.Portrait;
        task.Options.Bordering = PrintBordering.Borderless;
        task.Options.DisplayedOptions.Add(StandardPrintTaskOptions.MediaSize);
        task.Completed += (_, c) => _queue.TryEnqueue(() => Completed?.Invoke(c.Completion));
    }
}
