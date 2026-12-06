using BugManager.Helpers;
using BugManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace BugManager.Views;

/// <summary>
/// The board: one column per tag or status, each scrolling its own cards. This file has the parts
/// the window asks of it (keeping a column in view beside the pane, and making room for the pane);
/// dragging cards and columns is in <c>BoardView.DragDrop.cs</c>.
/// </summary>
public sealed partial class BoardView : UserControl
{
    public BoardView() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    /// <summary>
    /// Ends the board's scroll viewer this far from the right edge, where the pane begins. Its viewport
    /// is then the strip that is really visible, so the scroll can reach every column, and its
    /// horizontal scrollbar sits entirely in that strip instead of running on underneath the pane.
    /// (Padding the content instead gave the travel but left the bar's right end, and its thumb at the
    /// far end, hidden behind the sheet.)
    /// </summary>
    public void SetRightInset(double right)
    {
        var margin = BoardScroll.Margin;
        if (Math.Abs(margin.Right - right) < 0.5)
        {
            return;
        }

        BoardScroll.Margin = new Thickness(margin.Left, margin.Top, right, margin.Bottom);

        // Measure now, so ScrollableWidth already reflects the narrower viewport when the scroll is
        // asked for — ChangeView clamps to the extent it knows at the time of the call.
        BoardScroll.UpdateLayout();
    }

    /// <summary>
    /// Scrolls the board so the column a card sits in stays in the strip the pane leaves on the left.
    /// The pane is an overlay, so the scroll has to be asked for by name rather than left to
    /// <see cref="UIElement.BringIntoView"/>.
    /// </summary>
    public void ScrollToColumnOf(BugListItemViewModel card)
    {
        var group = ViewModel.BoardGroups.FirstOrDefault(column => column.Bugs.Contains(card));
        if (group is null || Board.ContainerFromItem(group) is not FrameworkElement column)
        {
            return;
        }

        // Where the column's left edge is on screen, in the scroll viewer's own coordinates. The rules
        // for what to do with it live in BoardStrip, which tools/verify checks without a XAML runtime.
        var edge = column.TransformToVisual(BoardScroll).TransformPoint(new Point(0, 0));
        var current = BoardScroll.HorizontalOffset;
        var target = BoardStrip.OffsetToReveal(
            current,
            edge.X,
            column.ActualWidth,
            BoardScroll.ActualWidth,
            0, // the viewport already stops at the pane's edge; see SetRightInset
            BoardScroll.Padding.Left);

        if (Math.Abs(target - current) > 0.5)
        {
            BoardScroll.ChangeView(target, null, null);
        }
    }

    /// <summary>
    /// A click on an empty part of the board — between columns, under the last card, on a column's
    /// heading — slides the report pane away, the board staying as it was. A click on a card, a
    /// button or a scrollbar does what it always did: cards and buttons take their own clicks, and
    /// anything inside one is let through here too, in case a template doesn't.
    /// </summary>
    private void OnBoardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (!ViewModel.IsDetailOpen)
        {
            return;
        }

        for (var element = e.OriginalSource as DependencyObject; element is not null && !ReferenceEquals(element, BoardScroll); element = VisualTreeHelper.GetParent(element))
        {
            if (element is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase or Microsoft.UI.Xaml.Controls.Primitives.ScrollBar or TextBox)
            {
                return;
            }
        }

        ViewModel.CloseDetailCommand.Execute(null);
    }

    /// <summary>The heading's menu: move one step either way, or put the grouping's columns back in their usual order.</summary>
    private void OnColumnHeaderRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BugGroupViewModel column } header)
        {
            return;
        }

        var columns = ViewModel.BoardGroups;
        var index = columns.IndexOf(column);
        var menu = new MenuFlyout();

        var left = new MenuFlyoutItem { Text = "Move left", Icon = new FontIcon { Glyph = "" }, IsEnabled = index > 0 };
        left.Click += (_, _) => ViewModel.MoveColumn(column, columns.IndexOf(column) - 1);
        menu.Items.Add(left);

        var right = new MenuFlyoutItem { Text = "Move right", Icon = new FontIcon { Glyph = "" }, IsEnabled = index >= 0 && index < columns.Count - 1 };
        right.Click += (_, _) => ViewModel.MoveColumn(column, columns.IndexOf(column) + 1);
        menu.Items.Add(right);

        menu.Items.Add(new MenuFlyoutSeparator());
        var reset = new MenuFlyoutItem { Text = "Reset column order", IsEnabled = ViewModel.HasCustomColumnOrder };
        reset.Click += (_, _) => ViewModel.ResetColumnOrder();
        menu.Items.Add(reset);

        menu.ShowAt(header, e.GetPosition(header));
        e.Handled = true;
    }
}
