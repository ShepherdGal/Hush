using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Hush;

// The Follow bar (Round 3, owner's pick "Follow", December 14, 2026) for Tools and Tweaks: ONE glass container that holds two levels. Level one looks like
// the header's tab bar: each tab is exactly as wide as its icon and name plus equal padding (StretchTabs), the chosen one sits on a pill with an accent
// underline. Level two is a slimmer, lighter row with the chosen tab's tools (or its plain line); it sits right under the chosen tab and slides along with it.
// FollowBar lays out the two levels (child 0 = level one, child 1 = level two). The row is arranged at its own width and moved only by a TranslateTransform
// on the shared selection spring (Motion.Spring): no layout while it moves, no clip, mask or effect.
public sealed class FollowBar : Panel
{
    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(nameof(Gap), typeof(double), typeof(FollowBar),
        new FrameworkPropertyMetadata(8.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty RowHeightProperty = DependencyProperty.Register(nameof(RowHeight), typeof(double), typeof(FollowBar),
        new FrameworkPropertyMetadata(28.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double Gap { get => (double)GetValue(GapProperty); set => SetValue(GapProperty, value); }
    public double RowHeight { get => (double)GetValue(RowHeightProperty); set => SetValue(RowHeightProperty, value); }

    private readonly TranslateTransform slide = new();
    private double rowTarget = double.NaN;
    private bool slideNext;

    // Test and preview seam: where the row rests (or is heading) and where it is drawn right now.
    internal double RowTarget => rowTarget;
    internal double RowOffset => slide.X;

    private UIElement? Tabs => InternalChildren.Count > 0 ? InternalChildren[0] : null;
    private UIElement? Row => InternalChildren.Count > 1 ? InternalChildren[1] : null;

    // Called by level one when someone picks a tab: the next layout pass (which also brings the new tab's tools) slides the row there.
    internal void Follow() { slideNext = true; InvalidateArrange(); }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Tabs is not UIElement tabs) return default;
        tabs.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        double width = tabs.DesiredSize.Width;
        Row?.Measure(new Size(width, RowHeight));   // the row never widens the bar: level one sets the width (a long row squeezes its padding)
        return new Size(width, tabs.DesiredSize.Height + (Row == null ? 0 : Gap + RowHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Tabs is not UIElement tabs) return finalSize;
        double tabsHeight = tabs.DesiredSize.Height;
        tabs.Arrange(new Rect(0, 0, finalSize.Width, tabsHeight));
        if (Row is not UIElement row) return finalSize;
        double rowWidth = Math.Min(row.DesiredSize.Width, finalSize.Width);
        if (!ReferenceEquals(row.RenderTransform, slide)) row.RenderTransform = slide;
        row.Arrange(new Rect(0, tabsHeight + Gap, rowWidth, RowHeight));

        // Centred under the chosen tab, kept inside the bar.
        double centre = finalSize.Width / 2;
        if (StretchTabs.Within(tabs) is StretchTabs strip && strip.SelectedSlot is Rect slot)
            centre = strip.TransformToAncestor(this).Transform(new Point(slot.X + slot.Width / 2, 0)).X;
        double to = Math.Max(0, Math.Min(finalSize.Width - rowWidth, centre - rowWidth / 2));
        bool slideNow = slideNext && !double.IsNaN(rowTarget) && IsLoaded && IsVisible && Motion.Animates;
        slideNext = false;
        bool same = Math.Abs(to - rowTarget) <= 0.01;
        if (slideNow && !same)
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(Motion.SpringMilliseconds))) { EasingFunction = Motion.Spring });
        else if (!(same && slide.HasAnimatedProperties))   // a layout pass while the spring runs toward the same place keeps it springing
        {
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            slide.X = to;
        }
        rowTarget = to;
        return finalSize;
    }
}

// A row of tabs, each exactly as wide as what it shows plus equal padding on both sides (the Follow bar's two levels). The chosen tab sits on ONE pill
// made of three ready-made pieces (a round left end, a middle that stretches, a round right end) and, with MarkBrush, a thin underline under it. A new pick
// moves and stretches the pieces with the shared spring (Motion.Spring) through transforms only: no layout animation, no geometry rebuilt per frame, no
// timer, no clip, mask or effect. The pill's colours are opaque so the overlapping pieces show no seam. When the row is wider than the room it has, the
// padding shrinks evenly (never below MinPadding). The child marked SegmentPanel.IsSelected (IconTabContainer binds it to the entry's Open) is the chosen one.
public sealed class StretchTabs : Panel
{
    public static readonly DependencyProperty PillBrushProperty = DependencyProperty.Register(nameof(PillBrush), typeof(Brush), typeof(StretchTabs),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty PillEdgeProperty = DependencyProperty.Register(nameof(PillEdge), typeof(Brush), typeof(StretchTabs),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MarkBrushProperty = DependencyProperty.Register(nameof(MarkBrush), typeof(Brush), typeof(StretchTabs),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ItemPaddingProperty = DependencyProperty.Register(nameof(ItemPadding), typeof(double), typeof(StretchTabs),
        new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public Brush? PillBrush { get => (Brush?)GetValue(PillBrushProperty); set => SetValue(PillBrushProperty, value); }
    public Brush? PillEdge { get => (Brush?)GetValue(PillEdgeProperty); set => SetValue(PillEdgeProperty, value); }
    public Brush? MarkBrush { get => (Brush?)GetValue(MarkBrushProperty); set => SetValue(MarkBrushProperty, value); }
    public double ItemPadding { get => (double)GetValue(ItemPaddingProperty); set => SetValue(ItemPaddingProperty, value); }

    private const double MinPadding = 6, MarkInset = 14, MarkGap = 3, MarkHeight = 2;
    private readonly TranslateTransform leftAt = new(), middleAt = new(), rightAt = new(), markAt = new(), markDrop = new();
    private readonly ScaleTransform middleStretch = new(), markStretch = new(1, MarkHeight);
    private Geometry? leftFill, leftEdge, rightFill, rightEdge, middleEdge;
    private static readonly Geometry Unit = Frozen(new RectangleGeometry(new Rect(0, 0, 1, 1)));
    private Size pieceSize;
    private double padding;
    private Rect? target;
    private int selectedIndex = -1;
    private UIElement? selectedElement;

    // Test and preview seam: the chosen tab, its slot, the padding in use and where the pill and underline are drawn right now.
    internal int SelectedIndex => selectedIndex;
    internal Rect? SelectedSlot => target;
    internal double UsedPadding => padding;
    internal double PillLeft => leftAt.X;
    internal double PillRight => rightAt.X + pieceSize.Width;
    internal double MarkLeft => markAt.X;
    internal double MarkWidth => markStretch.ScaleX;
    internal bool IsSpringing => leftAt.HasAnimatedProperties;

    internal static StretchTabs? Within(DependencyObject from)
    {
        if (from is StretchTabs tabs) return tabs;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(from); i++) if (Within(VisualTreeHelper.GetChild(from, i)) is StretchTabs found) return found;
        return null;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double content = 0, height = 0;
        int shown = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            if (child.Visibility == Visibility.Collapsed) continue;
            content += child.DesiredSize.Width; height = Math.Max(height, child.DesiredSize.Height); shown++;
        }
        padding = ItemPadding;
        if (shown > 0 && !double.IsInfinity(availableSize.Width) && content + 2 * padding * shown > availableSize.Width)
            padding = Math.Max(MinPadding, (availableSize.Width - content) / (2 * shown));
        return new Size(content + 2 * padding * shown, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed) { child.Arrange(default); continue; }
            double width = child.DesiredSize.Width + 2 * padding;
            child.Arrange(new Rect(x, 0, width, finalSize.Height)); x += width;
        }
        if (finalSize.Height != pieceSize.Height) BuildPieces(finalSize.Height);
        // A layout pass while the spring runs toward the same tab keeps it springing; a resize or the first pick snaps it in place.
        bool keep = IsSpringing && selectedElement != null && SegmentPanel.GetIsSelected(selectedElement);
        Retarget(animate: keep, preferred: keep ? selectedElement : null);
        return finalSize;
    }

    // Moves the pill (and the underline) to the chosen tab: with the spring when someone picked, in place otherwise.
    internal void Retarget(bool animate, UIElement? preferred = null)
    {
        UIElement? picked = preferred != null && InternalChildren.Contains(preferred) && preferred.Visibility != Visibility.Collapsed && SegmentPanel.GetIsSelected(preferred) ? preferred : null;
        if (picked == null)
            foreach (UIElement child in InternalChildren)
                if (child.Visibility != Visibility.Collapsed && SegmentPanel.GetIsSelected(child)) { picked = child; break; }
        int index = picked == null ? -1 : InternalChildren.IndexOf(picked);
        bool moved = index != selectedIndex, wasShown = target is Rect;
        selectedIndex = index;
        selectedElement = picked;
        Rect place = picked is FrameworkElement shown ? LayoutInformation.GetLayoutSlot(shown) : Rect.Empty;
        if (picked == null || place.IsEmpty || place.Width <= 0) { if (target != null) { target = null; InvalidateVisual(); } return; }
        if (moved && wasShown && animate) FollowBarAbove()?.Follow();
        if (target == place) return;   // already there, or the spring is on its way there
        target = place;
        double radius = pieceSize.Width;
        bool spring = animate && wasShown && IsLoaded && IsVisible && Motion.Animates;
        Move(leftAt, TranslateTransform.XProperty, place.X, spring);
        Move(middleAt, TranslateTransform.XProperty, place.X + radius - 1, spring);
        Move(middleStretch, ScaleTransform.ScaleXProperty, Math.Max(0, place.Width - 2 * radius + 2), spring);
        Move(rightAt, TranslateTransform.XProperty, place.Right - radius, spring);
        Move(markAt, TranslateTransform.XProperty, place.X + MarkInset, spring);
        Move(markStretch, ScaleTransform.ScaleXProperty, Math.Max(0, place.Width - 2 * MarkInset), spring);
        InvalidateVisual();
    }

    private static void Move(Animatable transform, DependencyProperty property, double to, bool spring)
    {
        if (spring) { transform.BeginAnimation(property, new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(Motion.SpringMilliseconds))) { EasingFunction = Motion.Spring }); return; }
        transform.BeginAnimation(property, null);
        transform.SetValue(property, to);
    }

    private FollowBar? FollowBarAbove()
    {
        for (var parent = VisualTreeHelper.GetParent(this); parent != null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is FollowBar bar) return bar;
        return null;
    }

    // The pieces, built once per height: a round left end and a round right end (radius = half the height; the edge is a thin ring on their three outer
    // sides) and the middle's top and bottom edge lines, one unit wide so a ScaleTransform stretches them.
    private void BuildPieces(double height)
    {
        double r = height / 2;
        pieceSize = new Size(r, height);
        leftFill = Frozen(End(0, 0, r, height, left: true));
        rightFill = Frozen(End(0, 0, r, height, left: false));
        leftEdge = Frozen(new CombinedGeometry(GeometryCombineMode.Exclude, leftFill, End(1, 1, r, height - 2, left: true, extra: 1)));
        rightEdge = Frozen(new CombinedGeometry(GeometryCombineMode.Exclude, rightFill, End(-1, 1, r, height - 2, left: false, extra: 1)));
        var lines = new GeometryGroup();
        lines.Children.Add(new RectangleGeometry(new Rect(0, 0, 1, 1)));
        lines.Children.Add(new RectangleGeometry(new Rect(0, height - 1, 1, 1)));
        middleEdge = Frozen(lines);
        markDrop.Y = height + MarkGap;
    }

    // One round end: a half circle of the given height on its outer side, flat on its inner side (widened by extra so an inset ring has no inner edge).
    private static StreamGeometry End(double x, double y, double width, double height, bool left, double extra = 0)
    {
        double r = height / 2;
        var shape = new StreamGeometry();
        using (var draw = shape.Open())
        {
            double inner = left ? x + width + extra : x - extra, round = left ? x + r : x + width - r;
            draw.BeginFigure(new Point(inner, y), true, true);
            draw.LineTo(new Point(round, y), true, false);
            draw.ArcTo(new Point(round, y + height), new Size(r, r), 0, false, left ? SweepDirection.Counterclockwise : SweepDirection.Clockwise, true, false);
            draw.LineTo(new Point(inner, y + height), true, false);
        }
        return shape;
    }

    private static T Frozen<T>(T geometry) where T : Geometry { geometry.Freeze(); return geometry; }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (target is null || leftFill == null) return;
        if (PillBrush is Brush fill)
        {
            Brush? edge = PillEdge;
            drawing.PushTransform(middleAt); drawing.PushTransform(middleStretch);
            drawing.DrawRectangle(fill, null, new Rect(0, 0, 1, pieceSize.Height));
            if (edge != null) drawing.DrawGeometry(edge, null, middleEdge);
            drawing.Pop(); drawing.Pop();
            drawing.PushTransform(leftAt);
            drawing.DrawGeometry(fill, null, leftFill);
            if (edge != null) drawing.DrawGeometry(edge, null, leftEdge);
            drawing.Pop();
            drawing.PushTransform(rightAt);
            drawing.DrawGeometry(fill, null, rightFill);
            if (edge != null) drawing.DrawGeometry(edge, null, rightEdge);
            drawing.Pop();
        }
        if (MarkBrush is Brush mark)
        {
            drawing.PushTransform(markDrop); drawing.PushTransform(markAt); drawing.PushTransform(markStretch);
            drawing.DrawGeometry(mark, null, Unit);
            drawing.Pop(); drawing.Pop(); drawing.Pop();
        }
    }
}
