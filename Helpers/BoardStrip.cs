namespace BugManager.Helpers;

/// <summary>
/// Where the board's one horizontal scroll has to be for a column to fit in the strip of window that
/// the open detail pane leaves on the left — the arithmetic of it, with no visual tree in sight.
/// </summary>
/// <remarks>
/// The pane is an overlay, so it never shrinks the board's viewport: nothing in XAML notices that the
/// right-hand columns are now hidden, and <see cref="Microsoft.UI.Xaml.UIElement.BringIntoView"/> has
/// no smaller viewport to bring anything into. The window has to ask for the scroll itself, and the
/// rules live here so they can be checked without a XAML runtime — see <c>tools/verify</c>.
/// </remarks>
public static class BoardStrip
{
    /// <summary>
    /// Air kept between a column and the pane's edge, so a card does not sit against the pane's
    /// border. The board's own columns are 12 apart, so this is the same gap the board uses.
    /// </summary>
    public const double DefaultGap = 12;

    /// <summary>
    /// The least scroll offset that puts a whole column to the left of the pane.
    /// </summary>
    /// <param name="current">
    /// The scroll's current <c>HorizontalOffset</c>, which is what the answer is measured from.
    /// </param>
    /// <param name="left">
    /// Where the column's left edge is on screen, in the scroll viewer's own coordinates — what
    /// <c>TransformToVisual</c> answers, so it already includes the padding and already reflects
    /// <paramref name="current"/>. A negative value means the column hangs off the left edge.
    /// </param>
    /// <param name="width">The column's width.</param>
    /// <param name="viewport">How wide the scroll viewer is, pane notwithstanding.</param>
    /// <param name="pane">How wide the open pane is; everything at or right of its edge is covered.</param>
    /// <param name="inset">The scroll viewer's left padding, where content is meant to begin.</param>
    /// <param name="gap">Air to keep between the column and the pane.</param>
    /// <returns>
    /// The new <c>HorizontalOffset</c>. It never moves further than the column needs, because a click
    /// that reveals nothing new should not shift the board at all — and it never goes below zero,
    /// where the scroll itself cannot go. A column with no room beside the pane goes to the left edge,
    /// which is where the most of it, and its titles, stay readable.
    /// </returns>
    public static double OffsetToReveal(
        double current,
        double left,
        double width,
        double viewport,
        double pane,
        double inset,
        double gap = DefaultGap)
    {
        // The pane's left edge, in the same coordinates as `left`.
        var strip = Math.Max(0, viewport - pane);

        if (width + gap > strip - inset)
        {
            // Too narrow a strip for the column, so no offset shows all of it. Left-aligning beats
            // any amount of centring: the title is on the left, and the strip can at least fill up.
            return Math.Max(0, current + left - inset);
        }

        var overlap = left + width - (strip - gap); // past the pane's edge, this much is hidden
        var shortfall = left - inset;               // short of where content begins, this much

        var delta = overlap > 0
            ? overlap // it hides behind the pane: scroll right by exactly that
            : shortfall > 0 ? 0 : shortfall; // fully clear; otherwise it hung off the left: scroll back

        return Math.Max(0, current + delta);
    }
}
