using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Hush;

// One small "Show" or "Sort" menu (Phase 11, owner's pick, December 14, 2026: views inside a tool are menus, so at most two levels of selection show at once).
// The button reads "Show: Installed (12)" or "Sort: Size" and opens ONE menu, built when it is first shown (the popup lives in the style in MainWindow.xaml).
// Its choices are either buttons written inside it (a sort: each keeps its own name, Tag and Click, and SegmentPanel.IsSelected marks the picked one, exactly
// as when they sat in a pill bar) or entries from ItemsSource (a view list of TweaksTab: Open marks the picked one; a pick raises Picked with the pressed
// button as sender, its Tag the entry). Picking closes the menu; Escape closes it and gives focus back to the button.
public sealed class ChoiceMenu : ItemsControl
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(ChoiceMenu), new PropertyMetadata("Show"));
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(nameof(IsOpen), typeof(bool), typeof(ChoiceMenu),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OpenChanged));
    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }

    private static readonly DependencyPropertyKey ValueKey = DependencyProperty.RegisterReadOnly(nameof(Value), typeof(string), typeof(ChoiceMenu), new PropertyMetadata(""));
    public static readonly DependencyProperty ValueProperty = ValueKey.DependencyProperty;
    public string Value => (string)GetValue(ValueProperty);

    // A view entry was picked (sender: the pressed button, Tag = the entry).
    public event RoutedEventHandler? Picked;

    private readonly List<INotifyPropertyChanged> watched = [];

    public ChoiceMenu()
    {
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(ItemClicked), handledEventsToo: true);
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler(KeyPressed));
    }

    protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(e);
        foreach (var entry in watched) entry.PropertyChanged -= EntryChanged;
        watched.Clear();
        foreach (var entry in Items.OfType<INotifyPropertyChanged>()) { entry.PropertyChanged += EntryChanged; watched.Add(entry); }
        Refresh();
    }

    private void EntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TweaksTab.Open) or nameof(TweaksTab.Count) or null or "") Refresh();
    }

    // What the button says after the label: the picked choice (a view's count in brackets).
    internal void Refresh()
    {
        string shown = "";
        foreach (var item in Items)
        {
            if (item is TweaksTab entry && entry.Open) { shown = entry.Label + (entry.Count.Length > 0 ? $" ({entry.Count})" : ""); break; }
            if (item is ContentControl choice && SegmentPanel.GetIsSelected(choice)) { shown = choice.Content as string ?? ""; break; }
        }
        // A sort nobody picked yet shows its first choice, which is the order the list starts in.
        if (shown.Length == 0 && Items.Count > 0 && Items[0] is ContentControl first) shown = first.Content as string ?? "";
        SetValue(ValueKey, shown);
    }

    private static void OpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ChoiceMenu menu || !(bool)e.NewValue) return;
        // The picked choice takes the focus once the menu is on screen, so the arrow keys start there.
        menu.Dispatcher.BeginInvoke(() =>
        {
            foreach (var item in menu.Items)
            {
                bool picked = item is TweaksTab entry ? entry.Open : item is UIElement own && SegmentPanel.GetIsSelected(own);
                if (!picked) continue;
                var element = item as UIElement ?? menu.ItemContainerGenerator.ContainerFromItem(item) as UIElement;
                if (element is { Focusable: true }) element.Focus();
                else element?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                return;
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void ItemClicked(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not ButtonBase pressed || ReferenceEquals(pressed.TemplatedParent, this)) return;   // the menu's own button (template) opens it
        IsOpen = false;
        if (pressed.Tag is { } entry && !Items.Contains(pressed) && Items.Contains(entry)) Picked?.Invoke(pressed, e);
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !IsOpen) return;
        IsOpen = false;
        (GetTemplateChild("PART_Button") as UIElement)?.Focus();
        e.Handled = true;
    }

    // Test seam: what a click on a choice does, without opening the menu.
    internal void Pick(object key)
    {
        foreach (var item in Items)
        {
            if (item is ButtonBase own && Equals(own.Tag, key)) { own.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, own)); return; }
            if (item is TweaksTab entry && Equals(entry.Key, key)) { var stand = new Button { Tag = entry }; Picked?.Invoke(stand, new RoutedEventArgs(ButtonBase.ClickEvent, stand)); return; }
        }
    }
}
