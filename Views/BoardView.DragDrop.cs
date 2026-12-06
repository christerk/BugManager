using BugManager.Helpers;
using BugManager.Services;
using BugManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;
using Windows.Foundation;

namespace BugManager.Views;

/// <summary>
/// Dragging on the board. A card dropped on a column moves there (a status or tag change); dropped
/// on another card with Ctrl held it becomes that card's duplicate. A column heading dropped on
/// another column moves the column.
/// </summary>
public sealed partial class BoardView
{
    /// <summary>How far, in view pixels, a pressed card has to move before it becomes a drag rather than a click.</summary>
    private const double DragThreshold = 6;

    /// <summary>Where the left button went down on a card, while it is held; null otherwise.</summary>
    private Point? _cardPressedAt;

    private PointerEventHandler? _cardPressedHandler;
    private PointerEventHandler? _cardMovedHandler;
    private PointerEventHandler? _cardReleasedHandler;

    /// <summary>The card being dragged and the column it was picked up from; null between drags.</summary>
    private BugListItemViewModel? _dragItem;

    private BugGroupViewModel? _dragFrom;

    /// <summary>The column whose heading is being dragged; null between drags.</summary>
    private BugGroupViewModel? _dragColumn;

    /// <summary>Checks Ctrl while a card is dragged; see <see cref="WatchCtrlDuringDrag"/>.</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _ctrlWatch;

    private bool _ctrlWasHeld;

    // ------------------------------------------------------------------ starting a card drag

    /// <summary>
    /// Cards are Buttons, and a Button captures the pointer on press, which keeps WinUI's own drag
    /// detection (<c>CanDrag</c>) from ever seeing the movement. So each card listens for its own
    /// press and moves — including ones the Button has already handled — and starts the drag itself
    /// once the pointer has travelled <see cref="DragThreshold"/> with the left button down.
    /// </summary>
    private void OnCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not UIElement card)
        {
            return;
        }

        _cardPressedHandler ??= OnCardPointerPressed;
        _cardMovedHandler ??= OnCardPointerMoved;
        _cardReleasedHandler ??= OnCardPointerReleased;

        // Loaded can fire again when a card is recycled; remove first so a card never listens twice.
        card.RemoveHandler(PointerPressedEvent, _cardPressedHandler);
        card.RemoveHandler(PointerMovedEvent, _cardMovedHandler);
        card.RemoveHandler(PointerReleasedEvent, _cardReleasedHandler);
        card.AddHandler(PointerPressedEvent, _cardPressedHandler, handledEventsToo: true);
        card.AddHandler(PointerMovedEvent, _cardMovedHandler, handledEventsToo: true);
        card.AddHandler(PointerReleasedEvent, _cardReleasedHandler, handledEventsToo: true);
    }

    private void OnCardPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(sender as UIElement);
        _cardPressedAt = point.Properties.IsLeftButtonPressed && ViewModel.CanEdit ? point.Position : null;
    }

    private void OnCardPointerReleased(object sender, PointerRoutedEventArgs e) => _cardPressedAt = null;

    private async void OnCardPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_cardPressedAt is not { } start || sender is not UIElement card)
        {
            return;
        }

        var point = e.GetCurrentPoint(card);
        if (!point.Properties.IsLeftButtonPressed)
        {
            _cardPressedAt = null;
            return;
        }

        if (Math.Abs(point.Position.X - start.X) < DragThreshold && Math.Abs(point.Position.Y - start.Y) < DragThreshold)
        {
            return;
        }

        _cardPressedAt = null;
        try
        {
            await card.StartDragAsync(point); // raises DragStarting, which decides whether it goes ahead
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // A drag that can't start is just a click that wandered; nothing to report.
        }
    }

    /// <summary>
    /// A card starts moving. Only when signed in: signed out the drag is cancelled at once, so
    /// nothing suggests a change that can't be made.
    /// </summary>
    private void OnCardDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (!ViewModel.CanEdit || sender is not FrameworkElement { DataContext: BugListItemViewModel item } card || ColumnOf(card) is not { } from)
        {
            args.Cancel = true;
            return;
        }

        _dragItem = item;
        _dragFrom = from;
        args.Data.RequestedOperation = DataPackageOperation.Move;
        args.Data.SetText(FumbblBugClient.BugPageUrl(item.Id)); // something useful if it lands outside the app
        WatchCtrlDuringDrag();
    }

    private void OnCardDropCompleted(UIElement sender, DropCompletedEventArgs args) => EndCardDrag();

    private void EndCardDrag()
    {
        _dragItem = null;
        _dragFrom = null;
        _ctrlWatch?.Stop();
    }

    /// <summary>
    /// The drag only asks its targets again (DragOver) when the pointer moves, so pressing or
    /// letting go of Ctrl over a card would leave the caption saying the other thing until the
    /// mouse is nudged. This watches the key for the length of the drag and, when it changes,
    /// moves the pointer one pixel and straight back: the drag asks again, and the caption
    /// follows the key. It stops when the drag ends, or when the button is found up.
    /// </summary>
    private void WatchCtrlDuringDrag()
    {
        if (_ctrlWatch is null)
        {
            _ctrlWatch = DispatcherQueue.CreateTimer();
            _ctrlWatch.Interval = TimeSpan.FromMilliseconds(40);
            _ctrlWatch.Tick += (timer, _) =>
            {
                if (_dragItem is null || !NativeInput.IsLeftButtonDown)
                {
                    timer.Stop();
                    return;
                }

                if (NativeInput.IsCtrlDown != _ctrlWasHeld)
                {
                    _ctrlWasHeld = !_ctrlWasHeld;
                    NativeInput.NudgePointer();
                }
            };
        }

        _ctrlWasHeld = NativeInput.IsCtrlDown;
        _ctrlWatch.Start();
    }

    /// <summary>
    /// Whether Ctrl is down now. The drag's own modifiers can lag a key pressed without moving the
    /// mouse, so the keyboard is asked as well.
    /// </summary>
    private static bool IsCtrlHeld(DragEventArgs e) =>
        e.Modifiers.HasFlag(DragDropModifiers.Control) || NativeInput.IsCtrlDown;

    // ------------------------------------------------------------------ a card over a card

    /// <summary>
    /// A card dragged over another card. Held Ctrl makes the drop mark it as that card's duplicate;
    /// without it the drop moves the card to the column, as anywhere else on the board. Which one is
    /// decided by the key at the moment of release, and the caption follows the key as it changes,
    /// since this runs again and again while the drag hovers. When the card can't be marked (the same
    /// card, not signed in, a mark the other way round) the column handles the drag on its own.
    /// </summary>
    private void OnCardDragOver(object sender, DragEventArgs e)
    {
        if (DuplicateDropCaption(sender) is not { } duplicateCaption || sender is not Button card || _dragItem is not { } dragged)
        {
            ClearCardHighlight(sender);
            return; // the column's DragOver takes it
        }

        // Move, never Link: the drag offers only Move, and an operation it doesn't offer makes
        // Windows refuse the drop without a word.
        e.Handled = true; // the caption is this card's to write, either way
        var column = ColumnBorderOf(card);
        if (IsCtrlHeld(e))
        {
            Accept(e, duplicateCaption);
            card.BorderBrush = AccentBrush;
            Highlight(column, false);
            return;
        }

        // No Ctrl: exactly what the column would do and say. Where it would do nothing (the card's
        // own column) the drop is refused, as there; pressing Ctrl turns it back on at the next pass.
        ClearCardHighlight(card);
        var move = _dragFrom is { } from && column?.DataContext is BugGroupViewModel target ? ViewModel.DescribeMove(dragged, from, target) : null;
        Accept(e, move);
        Highlight(column, move is not null);
    }

    private void OnCardDragLeave(object sender, DragEventArgs e) => ClearCardHighlight(sender);

    /// <summary>Ctrl at release marks a duplicate; otherwise the event goes on to the column, which moves the card.</summary>
    private void OnCardDrop(object sender, DragEventArgs e)
    {
        ClearCardHighlight(sender);
        if (sender is FrameworkElement element)
        {
            Highlight(ColumnBorderOf(element), false);
        }

        if (!IsCtrlHeld(e) || DuplicateDropCaption(sender) is null || _dragItem is not { } dragged || sender is not FrameworkElement { DataContext: BugListItemViewModel target })
        {
            return; // the column's Drop handles it
        }

        e.Handled = true;
        EndCardDrag();
        ViewModel.ConfirmMarkDuplicate(dragged, target);
    }

    /// <summary>"Set as duplicate of #A" when the dragged card can be marked as this card's duplicate; null when not.</summary>
    private string? DuplicateDropCaption(object sender) =>
        _dragItem is { } dragged && sender is FrameworkElement { DataContext: BugListItemViewModel target }
            ? ViewModel.DescribeDuplicateDrop(dragged, target)
            : null;

    private static void ClearCardHighlight(object sender)
    {
        if (sender is Button card)
        {
            card.ClearValue(Control.BorderBrushProperty);
        }
    }

    // ------------------------------------------------------------------ columns

    private void OnColumnHeaderDragStarting(UIElement sender, DragStartingEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: BugGroupViewModel column })
        {
            args.Cancel = true;
            return;
        }

        _dragColumn = column;
        args.Data.RequestedOperation = DataPackageOperation.Move;
        args.Data.SetText(column.Title);
    }

    private void OnColumnHeaderDropCompleted(UIElement sender, DropCompletedEventArgs args) => _dragColumn = null;

    /// <summary>
    /// A dragged heading moves its column here; a dragged card is accepted if the drop would change
    /// something, and the drag's caption says what.
    /// </summary>
    private void OnColumnDragOver(object sender, DragEventArgs e)
    {
        var target = (sender as FrameworkElement)?.DataContext as BugGroupViewModel;

        string? caption;
        if (_dragColumn is { } moving)
        {
            caption = target is not null && !ReferenceEquals(target, moving) ? "Move " + moving.Title + " here" : null;
        }
        else
        {
            // Ctrl means "mark as a duplicate", which only a card takes: between cards the drag stays
            // as it was rather than flicking over to a column move and back.
            caption = _dragItem is { } item && _dragFrom is { } from && target is not null && !IsCtrlHeld(e)
                ? ViewModel.DescribeMove(item, from, target)
                : null;
        }

        Accept(e, caption);
        Highlight(sender as Border, caption is not null);
    }

    private void OnColumnDragLeave(object sender, DragEventArgs e) => Highlight(sender as Border, false);

    private async void OnColumnDrop(object sender, DragEventArgs e)
    {
        Highlight(sender as Border, false);
        var place = (sender as FrameworkElement)?.DataContext as BugGroupViewModel;

        if (_dragColumn is { } moving)
        {
            _dragColumn = null;
            if (place is not null)
            {
                ViewModel.MoveColumnTo(moving, place);
            }

            return;
        }

        var item = _dragItem;
        var from = _dragFrom;
        EndCardDrag();

        if (item is not null && from is not null && place is not null && !IsCtrlHeld(e))
        {
            await ViewModel.MoveCardAsync(item, from, place); // reports its own failures in the error line
        }
    }

    // ------------------------------------------------------------------ helpers

    private static Brush AccentBrush => (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];

    /// <summary>Takes the drop and shows <paramref name="caption"/>, or refuses it when there is nothing to say.</summary>
    private static void Accept(DragEventArgs e, string? caption)
    {
        e.AcceptedOperation = caption is null ? DataPackageOperation.None : DataPackageOperation.Move;
        e.DragUIOverride.IsCaptionVisible = caption is not null;
        e.DragUIOverride.IsGlyphVisible = false;
        if (caption is not null)
        {
            e.DragUIOverride.Caption = caption;
        }
    }

    private static bool IsColumnBorder(Border border) =>
        ReferenceEquals(border.Style, Application.Current.Resources["BoardColumnBorderStyle"]);

    /// <summary>
    /// The column's own border a card sits in, known by its style. Not just any Border on the way
    /// up: AllowDrop and the column's data are inherited, so the borders inside the card list's
    /// templates match those as well, and lighting one of them drew a second outline that stayed.
    /// </summary>
    private static Border? ColumnBorderOf(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is Border column && IsColumnBorder(column))
            {
                return column;
            }
        }

        return null;
    }

    /// <summary>
    /// Outlines a column in the accent colour; off restores the style's colour. Only the colour
    /// changes: the style's border is already as thick as the outline, so the column and its cards
    /// don't shift when it lights up.
    /// </summary>
    private static void Highlight(Border? column, bool on)
    {
        if (column is null || !IsColumnBorder(column))
        {
            return;
        }

        if (on)
        {
            column.BorderBrush = AccentBrush;
        }
        else
        {
            column.ClearValue(Border.BorderBrushProperty);
        }
    }

    /// <summary>The column a card sits in: the nearest ancestor whose data is a column.</summary>
    private static BugGroupViewModel? ColumnOf(DependencyObject element)
    {
        for (var current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { DataContext: BugGroupViewModel column })
            {
                return column;
            }
        }

        return null;
    }
}
