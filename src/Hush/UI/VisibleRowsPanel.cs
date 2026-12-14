using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Hush;

// A list that builds only the rows the person can see (Phase 7, December 14, 2026). Hush's long lists (Programs, Removed programs, Store apps, Software
// Updates, Changes and Undo, Cleaning History) sit inside their page's scroller with headers and buttons around them, so WPF's own virtualizing panel, which
// only virtualizes when it is the scroller itself, built every row: 300 programs cost a 270 ms frame each time the list arrived, was sorted or searched.
// This panel stays a plain vertical stack to the eye (same rows, same order, same spacing, the page scrolls as before through SmoothScroll), but it asks the
// page's scroller what part of it is on screen and builds only those rows plus a cushion of about a screen above and below. Rows it has measured keep their
// height (by item, so a re-sort keeps them); rows not yet seen count as the average height, so the page has its full length from the start.
public sealed class VisibleRowsPanel : VirtualizingPanel
{
    private const double FirstGuess = 64;
    private ScrollViewer? scroller;
    private readonly Dictionary<object, double> heights = new(ReferenceEqualityComparer.Instance);
    private double average = FirstGuess;
    private int firstBuilt, builtCount;
    private double firstTop;

    // Test seam (perf runs): rows built and measure passes in this process.
    internal static int RowsCreated, Measures;

    public VisibleRowsPanel()
    {
        Loaded += (_, _) => Attach();
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) InvalidateMeasure(); };
        Unloaded += (_, _) => Detach();
    }

    private void Attach()
    {
        Detach();
        for (DependencyObject? up = VisualTreeHelper.GetParent(this); up != null; up = VisualTreeHelper.GetParent(up))
            if (up is ScrollViewer viewer) { scroller = viewer; break; }
        if (scroller != null) scroller.ScrollChanged += ScrollerMoved;
        InvalidateMeasure();
    }

    private void Detach()
    {
        if (scroller != null) scroller.ScrollChanged -= ScrollerMoved;
        scroller = null;
    }

    // Only a move or a new window size can bring other rows into view; the page growing because rows here were measured cannot. A hidden list (another
    // tool's) does nothing; it measures again when it is shown. Rows are built again only when the window reaches past the built ones, and let go only when
    // more than two screens of them lie outside it, so a glide costs a measure now and then, not one every frame.
    private void ScrollerMoved(object sender, ScrollChangedEventArgs e)
    {
        if ((e.VerticalChange == 0 && e.ViewportHeightChange == 0) || !IsVisible || scroller == null) return;
        var (want, wantEnd) = Window();
        double builtBottom = firstTop;
        for (int index = firstBuilt; index < firstBuilt + builtCount; index++) builtBottom += HeightAt(index);
        bool missing = builtCount == 0 ? Items.Count > 0 : (want < firstTop && firstBuilt > 0) || (wantEnd > builtBottom && firstBuilt + builtCount < Items.Count);
        bool extra = builtBottom - firstTop > wantEnd - want + 2 * Math.Max(200, scroller.ViewportHeight);
        if (missing || extra) InvalidateMeasure();
    }

    private IReadOnlyList<object> Items => (ItemContainerGenerator as ItemContainerGenerator)?.Items ?? (IReadOnlyList<object>)[];
    private double HeightAt(int index) => index < Items.Count && heights.TryGetValue(Items[index], out double height) ? height : average;

    // The part of this panel to build, in its own coordinates: what is on screen, a screen below and half a screen above (the wheel's glide reaches there first).
    private (double Top, double Bottom) Window()
    {
        if (scroller == null || !scroller.IsVisible || !IsVisible || PresentationSource.FromVisual(this) == null) return (0, 900);
        double viewport = Math.Max(200, scroller.ViewportHeight);
        double offset;
        try { offset = -TransformToAncestor(scroller).Transform(new Point()).Y; }
        catch (InvalidOperationException) { return (0, 900); }
        return (offset - viewport * 0.5, offset + viewport * 2);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Measures++;
        if (scroller == null && IsLoaded) Attach();
        var items = Items;
        var generator = ItemContainerGenerator;
        double width = availableSize.Width;
        var (top, bottom) = Window();
        int count = items.Count;
        // Which rows fall in the window, from the heights known so far.
        int first = 0; double y = 0;
        while (first < count && y + HeightAt(first) <= top) { y += HeightAt(first); first++; }
        double firstY = y;
        int end = first;
        while (end < count && y < bottom) { y += HeightAt(end); end++; }
        if (end == first && first < count) end = first + 1;
        // Let go of rows outside the window (their heights are kept).
        for (int child = InternalChildren.Count - 1; child >= 0; child--)
        {
            var position = new GeneratorPosition(child, 0);
            int index = generator.IndexFromGeneratorPosition(position);
            if (index >= first && index < end) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(child, 1);
        }
        // Build and measure the rows in it.
        double maxWidth = 0;
        if (end > first)
        {
            var start = generator.GeneratorPositionFromIndex(first);
            int childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
            using (generator.StartAt(start, GeneratorDirection.Forward, true))
            {
                for (int index = first; index < end; index++, childIndex++)
                {
                    var row = (UIElement)generator.GenerateNext(out bool isNew);
                    if (isNew)
                    {
                        RowsCreated++;
                        if (childIndex >= InternalChildren.Count) AddInternalChild(row); else InsertInternalChild(childIndex, row);
                        generator.PrepareItemContainer(row);
                    }
                    row.Measure(new Size(width, double.PositiveInfinity));
                    heights[items[index]] = row.DesiredSize.Height;
                    maxWidth = Math.Max(maxWidth, row.DesiredSize.Width);
                }
            }
        }
        firstBuilt = first; builtCount = end - first; firstTop = 0;
        // The average of what has been measured stands in for rows never seen; forget heights of items that are no longer listed now and then.
        if (heights.Count > 4 * Math.Max(16, count)) { var keep = items.ToHashSet(ReferenceEqualityComparer.Instance); foreach (var gone in heights.Keys.Where(item => !keep.Contains(item)).ToList()) heights.Remove(gone); }
        if (heights.Count > 0) average = heights.Values.Average();
        double total = 0;
        for (int index = 0; index < count; index++) { if (index == first) firstTop = total; total += HeightAt(index); }
        return new Size(double.IsInfinity(width) ? maxWidth : width, total);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = firstTop;
        var generator = ItemContainerGenerator;
        for (int child = 0; child < InternalChildren.Count; child++)
        {
            var row = InternalChildren[child];
            int index = generator.IndexFromGeneratorPosition(new GeneratorPosition(child, 0));
            double height = index >= 0 ? HeightAt(index) : row.DesiredSize.Height;
            row.Arrange(new Rect(0, y, finalSize.Width, height));
            y += height;
        }
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
                break;
            case NotifyCollectionChangedAction.Reset:
                if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
                break;
        }
        base.OnItemsChanged(sender, args);
    }

    // Keyboard focus moving to a row that is not built yet (Tab past the last built row, an automation request): build it by bringing it on screen.
    protected override void BringIndexIntoView(int index)
    {
        if (scroller == null || index < 0 || index >= Items.Count) return;
        double y = 0;
        for (int i = 0; i < index; i++) y += HeightAt(i);
        double panelTop = scroller.VerticalOffset + TransformToAncestor(scroller).Transform(new Point()).Y;
        scroller.ScrollToVerticalOffset(panelTop + y - scroller.ViewportHeight / 3);
        UpdateLayout();
    }
}
