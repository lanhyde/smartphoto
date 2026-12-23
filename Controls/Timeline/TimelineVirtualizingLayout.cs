using System.Collections.Generic;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SmartPhoto.Core.Timeline;
using Windows.Foundation;

namespace SmartPhoto.Controls.Timeline;

/// <summary>
/// 给 ItemsRepeater 用的虚拟化布局。所有行的位置在 <see cref="TimelineModel"/> 里已经算好，
/// 这里只做两件事：二分找出可视范围内的行并实例化，把范围外的回收。
/// 不需要估算行高，所以滚动条不会跳、跳转是精确的。
/// </summary>
internal sealed partial class TimelineVirtualizingLayout : VirtualizingLayout
{
    private readonly Dictionary<int, UIElement> _realized = new();
    private readonly List<int> _toRecycle = new();

    public TimelineModel? Model { get; set; }

    /// <summary>行的位置变了（同一个模型原地更新）时调用。</summary>
    public void Invalidate() => InvalidateMeasure();

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        var model = Model;
        double width = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;

        if (model is null || context.ItemCount == 0 || model.Rows.Count != context.ItemCount)
        {
            RecycleAll(context);
            return new Size(width, model?.TotalHeight ?? 0);
        }

        var rect = context.RealizationRect;
        int first = model.FindRowAt(rect.Y);
        int last = model.FindRowAt(rect.Y + rect.Height);

        // 先回收范围外的，这样新行可以直接复用它们
        _toRecycle.Clear();
        foreach (var i in _realized.Keys)
            if (i < first || i > last) _toRecycle.Add(i);
        foreach (var i in _toRecycle)
        {
            context.RecycleElement(_realized[i]);
            _realized.Remove(i);
        }

        var rows = model.Rows;
        for (int i = first; i <= last; i++)
        {
            var el = context.GetOrCreateElementAt(i);
            _realized[i] = el;
            el.Measure(new Size(width, rows[i].Height));
        }

        return new Size(width, model.TotalHeight);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        var model = Model;
        if (model is null) return finalSize;
        var rows = model.Rows;
        foreach (var (i, el) in _realized)
        {
            if (i >= rows.Count) continue;
            var row = rows[i];
            el.Arrange(new Rect(0, row.Top, finalSize.Width, row.Height));
        }
        return finalSize;
    }

    protected override void OnItemsChangedCore(VirtualizingLayoutContext context, object source, NotifyCollectionChangedEventArgs args)
    {
        // 自定义 VirtualizingLayout 必须自己回收：ItemsRepeater 不会在换数据源时替我们清掉元素
        //（StackLayout/UniformGridLayout 是在它们内部的布局算法里做的）。
        // 不回收的话，旧元素仍被当作"已实例化"，会被原样拿去当新数据的同下标元素用，
        // 行数变少时（日 → 年）还会越界崩溃。
        RecycleAll(context);
        InvalidateMeasure();
    }

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        _realized.Clear();
    }

    private void RecycleAll(VirtualizingLayoutContext context)
    {
        foreach (var el in _realized.Values) context.RecycleElement(el);
        _realized.Clear();
    }
}
