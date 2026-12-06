using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace BugManager.Helpers;

/// <summary>
/// Hands a horizontal mouse wheel (tilt wheel, or a mouse's side wheel) on to the nearest scroll
/// viewer above that can actually scroll sideways, instead of letting a vertical-only one take it.
/// </summary>
/// <remarks>
/// <para>
/// A column's own <see cref="ScrollViewer"/> scrolls only vertically, but it still claims every wheel
/// event under it — horizontal ones included — and turns them into vertical scrolling. So sweeping
/// the board sideways stops dead, and starts scrolling a column's cards, as soon as the pointer
/// crosses a column tall enough to need a scrollbar.
/// </para>
/// <para>
/// The viewer processes the wheel in its own class handler, which runs only after its children have
/// seen the event and only if none of them marked it handled. So the hook goes on the viewer's
/// template root — its first visual child, which every part of the viewer (content, scrollbars)
/// sits inside — where it can take the horizontal wheel first and leave the vertical one alone.
/// </para>
/// </remarks>
public static class HorizontalWheel
{
    /// <summary>Set on a vertical-only <see cref="ScrollViewer"/> to pass horizontal wheel input to its parent.</summary>
    public static readonly DependencyProperty PassToParentProperty = DependencyProperty.RegisterAttached(
        "PassToParent",
        typeof(bool),
        typeof(HorizontalWheel),
        new PropertyMetadata(false, OnPassToParentChanged));

    /// <summary>Marks a template root already hooked, so a viewer loaded twice isn't handled twice.</summary>
    private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
        "Hooked",
        typeof(bool),
        typeof(HorizontalWheel),
        new PropertyMetadata(false));

    private static readonly PointerEventHandler WheelHandler = OnWheel;

    public static bool GetPassToParent(DependencyObject element) => (bool)element.GetValue(PassToParentProperty);

    public static void SetPassToParent(DependencyObject element, bool value) => element.SetValue(PassToParentProperty, value);

    private static void OnPassToParentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer viewer || e.NewValue is not true)
        {
            return;
        }

        viewer.Loaded -= OnViewerLoaded;
        viewer.Loaded += OnViewerLoaded;

        if (viewer.IsLoaded)
        {
            Hook(viewer);
        }
    }

    private static void OnViewerLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer viewer)
        {
            Hook(viewer);
        }
    }

    private static void Hook(ScrollViewer viewer)
    {
        if (VisualTreeHelper.GetChildrenCount(viewer) == 0 ||
            VisualTreeHelper.GetChild(viewer, 0) is not UIElement root ||
            (bool)root.GetValue(HookedProperty))
        {
            return;
        }

        root.SetValue(HookedProperty, true);
        root.AddHandler(UIElement.PointerWheelChangedEvent, WheelHandler, false);
    }

    private static void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not UIElement root)
        {
            return;
        }

        var properties = e.GetCurrentPoint(root).Properties;
        if (!properties.IsHorizontalMouseWheel)
        {
            return; // vertical wheel: the column's own business
        }

        // Taken either way, so the column never turns it into vertical scrolling — even when the
        // board has nothing left to scroll in that direction.
        e.Handled = true;

        if (FindHorizontalScroller(root) is not { } board)
        {
            return;
        }

        // Positive is a tilt to the right. Unanimated, so a quick run of notches adds up from the
        // real offset instead of from one an animation hasn't reached yet.
        var target = Math.Clamp(board.HorizontalOffset + properties.MouseWheelDelta, 0, board.ScrollableWidth);
        board.ChangeView(target, null, null, disableAnimation: true);
    }

    /// <summary>The nearest ancestor scroll viewer that scrolls sideways, skipping the column's own.</summary>
    private static ScrollViewer? FindHorizontalScroller(DependencyObject start)
    {
        for (var current = VisualTreeHelper.GetParent(start); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollViewer viewer && viewer.HorizontalScrollMode != ScrollMode.Disabled && viewer.ScrollableWidth > 0)
            {
                return viewer;
            }
        }

        return null;
    }
}
