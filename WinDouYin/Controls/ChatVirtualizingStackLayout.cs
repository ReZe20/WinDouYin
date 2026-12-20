using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 聊天列表的纵向虚拟化布局。
///
/// <see cref="StackLayout"/> 只记住当前 realized 窗口里的行高，行被回收后高度就丢了；
/// 再滚回来时它用平均行高重新估算 extent，滚动条就会在底部/中部来回校正。
/// 这里把量过的每一行高度都留在 <see cref="LayoutState"/> 里，已看过的区域再次进入视口
/// 时高度和总 extent 都不变。没量过的行仍用平均高度估，但不会影响已经缓存的行。
/// </summary>
public sealed partial class ChatVirtualizingStackLayout : VirtualizingLayout
{
    private const double DefaultItemHeight = 56;
    private const double HeightEpsilon = 0.5;

    private sealed class LayoutState
    {
        public List<double> Heights { get; } = [];

        /// <summary>
        /// 未量过行的固定估值。每次量到新行时只更新那一行自己，不回头改别的估值；
        /// 否则一次贴纸/长文测量就会把所有未实现行的位置一起推走。
        /// </summary>
        public List<double> Estimates { get; } = [];

        /// <summary>Prefix[i] = 第 i 行顶边；长度恒为 Heights.Count + 1。</summary>
        public List<double> Prefix { get; } = [0];

        public double MeasuredHeightTotal { get; set; }

        public int MeasuredHeightCount { get; set; }

        public double EstimatedHeight =>
            MeasuredHeightCount > 0
                ? Math.Clamp(MeasuredHeightTotal / MeasuredHeightCount, 32, 200)
                : DefaultItemHeight;

        public int FirstRealized { get; set; }

        public int LastRealized { get; set; } = -1;

        public double Width { get; set; }

        public double TotalHeight => Prefix[^1];

        public bool PrefixDirty { get; set; } = true;

        public void Clear()
        {
            Heights.Clear();
            Estimates.Clear();
            Prefix.Clear();
            Prefix.Add(0);
            MeasuredHeightTotal = 0;
            MeasuredHeightCount = 0;
            FirstRealized = 0;
            LastRealized = -1;
            PrefixDirty = true;
        }

        public void InvalidateHeights()
        {
            double estimate = EstimatedHeight;
            for (int i = 0; i < Heights.Count; i++)
            {
                Heights[i] = double.NaN;
                Estimates[i] = estimate;
            }

            MeasuredHeightTotal = 0;
            MeasuredHeightCount = 0;
            PrefixDirty = true;
        }

        public void SyncCount(int count)
        {
            bool changed = false;
            if (Heights.Count > count)
            {
                RemoveRange(count, Heights.Count - count);
                changed = true;
            }

            double estimate = EstimatedHeight;
            while (Heights.Count < count)
            {
                Heights.Add(double.NaN);
                Estimates.Add(estimate);
                changed = true;
            }

            if (changed)
            {
                PrefixDirty = true;
            }
        }

        public void SetHeight(int index, double height)
        {
            double oldHeight = Heights[index];
            if (double.IsFinite(oldHeight))
            {
                MeasuredHeightTotal -= oldHeight;
                MeasuredHeightCount--;
            }

            Heights[index] = height;
            MeasuredHeightTotal += height;
            MeasuredHeightCount++;
            PrefixDirty = true;
        }

        public void RemoveRange(int index, int count)
        {
            if (count <= 0 || index < 0 || index >= Heights.Count)
            {
                return;
            }

            int end = Math.Min(Heights.Count, index + count);
            for (int i = index; i < end; i++)
            {
                double height = Heights[i];
                if (double.IsFinite(height))
                {
                    MeasuredHeightTotal -= height;
                    MeasuredHeightCount--;
                }
            }

            Heights.RemoveRange(index, end - index);
            Estimates.RemoveRange(index, end - index);
            PrefixDirty = true;
        }

        public void RebuildPrefix()
        {
            Prefix.Clear();
            Prefix.Add(0);

            double y = 0;
            for (int i = 0; i < Heights.Count; i++)
            {
                double height = Heights[i];
                if (!double.IsFinite(height) || height < 0)
                {
                    height = Estimates[i];
                }

                y += height;
                Prefix.Add(y);
            }

            PrefixDirty = false;
        }

        public bool TryGetItemBounds(int index, out double top, out double height)
        {
            if (index < 0 || index >= Heights.Count)
            {
                top = 0;
                height = 0;
                return false;
            }

            if (PrefixDirty)
            {
                RebuildPrefix();
            }

            top = Prefix[index];
            height = Heights[index];
            if (!double.IsFinite(height) || height <= 0)
            {
                height = Estimates[index];
            }

            return double.IsFinite(top) && double.IsFinite(height) && height > 0;
        }

        public int IndexAt(double offset)
        {
            int count = Heights.Count;
            if (count == 0)
            {
                return 0;
            }

            if (offset <= 0)
            {
                return 0;
            }

            if (offset >= Prefix[count])
            {
                return count - 1;
            }

            int low = 0;
            int high = count - 1;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                if (Prefix[mid + 1] <= offset)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            return low;
        }
    }

    private LayoutState? _state;

    protected override void InitializeForContextCore(VirtualizingLayoutContext context)
    {
        var state = new LayoutState();
        context.LayoutState = state;
        _state = state;
    }

    protected override void UninitializeForContextCore(VirtualizingLayoutContext context)
    {
        if (ReferenceEquals(_state, context.LayoutState))
        {
            _state = null;
        }

        context.LayoutState = null;
    }

    internal bool TryGetItemBounds(int index, out double top, out double height)
    {
        if (_state is { } state)
        {
            return state.TryGetItemBounds(index, out top, out height);
        }

        top = 0;
        height = 0;
        return false;
    }

    protected override Size MeasureOverride(VirtualizingLayoutContext context, Size availableSize)
    {
        LayoutState state = GetState(context);
        state.SyncCount(context.ItemCount);

        double width = NormalizeWidth(availableSize.Width, context);
        if (width <= 0)
        {
            // 还没拿到列宽就别量：按 0 宽折行会把每行都量成一条竖排长文。
            state.FirstRealized = 0;
            state.LastRealized = -1;
            return new Size(0, 0);
        }

        if (state.Width > 0 && Math.Abs(state.Width - width) > 0.5)
        {
            // 换宽度会让文字重新折行，旧高度全部失效；等它们再次进入视口时按新宽度重量。
            state.InvalidateHeights();
        }

        state.Width = width;
        if (state.PrefixDirty)
        {
            state.RebuildPrefix();
        }

        if (context.ItemCount == 0)
        {
            state.FirstRealized = 0;
            state.LastRealized = -1;
            context.LayoutOrigin = new Point(0, 0);
            return new Size(width, 0);
        }

        Rect viewport = GetViewport(context, width, availableSize.Height);
        (int first, int last) = GetRealizedRange(state, viewport, context.ItemCount);

        // 行高要在本文档的宽度下量；量完后 extent 可能变，范围也可能跟着挪，
        // 所以最多再收敛两次。正常只会走一遍。
        for (int pass = 0; pass < 3; pass++)
        {
            bool changed = false;
            for (int i = first; i <= last; i++)
            {
                UIElement element = context.GetOrCreateElementAt(i);
                element.Measure(new Size(width, double.PositiveInfinity));

                double height = element.DesiredSize.Height;
                if (!double.IsFinite(height) || height < 0)
                {
                    height = DefaultItemHeight;
                }

                height = Math.Max(0.01, height);
                if (!double.IsFinite(state.Heights[i])
                    || Math.Abs(state.Heights[i] - height) > HeightEpsilon)
                {
                    state.SetHeight(i, height);
                    changed = true;
                }
            }

            if (changed)
            {
                state.RebuildPrefix();
            }

            (int nextFirst, int nextLast) = GetRealizedRange(state, viewport, context.ItemCount);
            if (nextFirst == first && nextLast == last)
            {
                break;
            }

            first = nextFirst;
            last = nextLast;
        }

        state.FirstRealized = first;
        state.LastRealized = last;
        context.LayoutOrigin = new Point(0, 0);
        return new Size(width, state.TotalHeight);
    }

    protected override Size ArrangeOverride(VirtualizingLayoutContext context, Size finalSize)
    {
        LayoutState state = GetState(context);
        double width = state.Width > 0 ? state.Width : NormalizeWidth(finalSize.Width, context);

        int first = Math.Max(0, state.FirstRealized);
        int last = Math.Min(state.Heights.Count - 1, state.LastRealized);
        for (int i = first; i <= last; i++)
        {
            UIElement element = context.GetOrCreateElementAt(i);
            double height = state.Heights[i];
            if (!double.IsFinite(height))
            {
                height = element.DesiredSize.Height;
            }

            element.Arrange(new Rect(0, state.Prefix[i], width, Math.Max(0, height)));
        }

        return finalSize;
    }

    protected override void OnItemsChangedCore(
        VirtualizingLayoutContext context,
        object source,
        NotifyCollectionChangedEventArgs args)
    {
        LayoutState state = GetState(context);

        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Add:
                InsertHeights(
                    state,
                    args.NewStartingIndex >= 0 ? args.NewStartingIndex : state.Heights.Count,
                    args.NewItems?.Count ?? 0);
                break;

            case NotifyCollectionChangedAction.Remove:
                state.RemoveRange(
                    args.OldStartingIndex >= 0 ? args.OldStartingIndex : 0,
                    args.OldItems?.Count ?? 0);
                break;

            case NotifyCollectionChangedAction.Replace:
            {
                int index = args.NewStartingIndex >= 0 ? args.NewStartingIndex : args.OldStartingIndex;
                int oldCount = args.OldItems?.Count ?? 0;
                int newCount = args.NewItems?.Count ?? 0;
                if (index >= 0)
                {
                    if (oldCount > 0)
                    {
                        state.RemoveRange(index, oldCount);
                    }

                    if (newCount > 0)
                    {
                        InsertHeights(state, index, newCount);
                    }
                }

                break;
            }

            case NotifyCollectionChangedAction.Move:
            {
                int oldIndex = args.OldStartingIndex;
                int newIndex = args.NewStartingIndex;
                if (oldIndex >= 0 && newIndex >= 0
                    && oldIndex < state.Heights.Count && newIndex < state.Heights.Count
                    && oldIndex != newIndex)
                {
                    double height = state.Heights[oldIndex];
                    double estimate = state.Estimates[oldIndex];
                    state.Heights.RemoveAt(oldIndex);
                    state.Estimates.RemoveAt(oldIndex);
                    state.Heights.Insert(newIndex, height);
                    state.Estimates.Insert(newIndex, estimate);
                    state.PrefixDirty = true;
                }

                break;
            }

            case NotifyCollectionChangedAction.Reset:
                state.Clear();
                break;
        }

        state.PrefixDirty = true;
        InvalidateMeasure();
    }

    private static LayoutState GetState(VirtualizingLayoutContext context)
    {
        if (context.LayoutState is LayoutState state)
        {
            return state;
        }

        state = new LayoutState();
        context.LayoutState = state;
        return state;
    }

    private static double NormalizeWidth(double width, VirtualizingLayoutContext context)
    {
        if (double.IsFinite(width) && width > 0)
        {
            return width;
        }

        Rect visible = context.VisibleRect;
        if (double.IsFinite(visible.Width) && visible.Width > 0)
        {
            return visible.Width;
        }

        return Math.Max(0, context.RealizationRect.Width);
    }

    private static Rect GetViewport(VirtualizingLayoutContext context, double width, double availableHeight)
    {
        Rect viewport = context.RealizationRect;
        if (viewport.Height <= 0 || viewport.Width <= 0)
        {
            Rect visible = context.VisibleRect;
            if (visible.Height > 0 && visible.Width > 0)
            {
                viewport = visible;
            }
        }

        if (viewport.Height <= 0)
        {
            double height = double.IsFinite(availableHeight) && availableHeight > 0
                ? availableHeight
                : 1;
            viewport = new Rect(0, viewport.Top, width, height);
        }

        return viewport;
    }

    private static (int First, int Last) GetRealizedRange(
        LayoutState state,
        Rect viewport,
        int itemCount)
    {
        if (itemCount <= 0)
        {
            return (0, -1);
        }

        int first = state.IndexAt(Math.Max(0, viewport.Top));
        int last = state.IndexAt(Math.Max(0, viewport.Bottom - HeightEpsilon));

        // 多留一行给边界：行刚好跨过视口上/下沿时，下一拍不用重新换容器。
        first = Math.Max(0, first - 1);
        last = Math.Min(itemCount - 1, last + 1);

        // 兜底：正常 RealizationRect 只覆盖视口 + 缓存；万一宿主给了整段 extent，
        // 也不能一口气把几千行全 realize 掉。
        const int MaxRealizedPerPass = 512;
        if (last - first + 1 > MaxRealizedPerPass)
        {
            last = first + MaxRealizedPerPass - 1;
        }

        return (first, last);
    }

    private static void InsertHeights(LayoutState state, int index, int count)
    {
        if (count <= 0)
        {
            return;
        }

        index = Math.Clamp(index, 0, state.Heights.Count);
        double estimate = state.EstimatedHeight;
        double[] heights = new double[count];
        Array.Fill(heights, double.NaN);
        state.Heights.InsertRange(index, heights);

        double[] estimates = new double[count];
        Array.Fill(estimates, estimate);
        state.Estimates.InsertRange(index, estimates);

        state.PrefixDirty = true;
    }
}
