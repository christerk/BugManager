using System.Collections.ObjectModel;
using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// The board's columns: built from the reports on show, one per status or per tag of the chosen
/// category, in the order the user arranged them.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// Rebuilds the board's columns from the rows currently on show. <c>Status</c> gives one column per
    /// status in the order a report walks through them; anything else is a tag category and gives one
    /// column per tag in it, in the vocabulary's order, so columns hold their place as filters change.
    /// Empty columns stay, so every status and tag is somewhere a card can be dragged to; on the tag
    /// axis Ungrouped is always there too, last. Only an empty board has no columns at all.
    /// </summary>
    private void RebuildBoard()
    {
        BoardGroups.Clear();

        var axis = GroupCategory;
        if (string.IsNullOrEmpty(axis))
        {
            return; // no vocabulary and no tags yet — the board stays empty rather than inventing a column
        }

        if (Bugs.Count == 0)
        {
            return; // nothing on show: a row of empty columns would only hide the "nothing here" message
        }

        var columns = string.Equals(axis, StatusAxis, StringComparison.OrdinalIgnoreCase)
            ? StatusColumns()
            : TagColumns(axis);

        foreach (var column in InChosenOrder(axis, columns))
        {
            BoardGroups.Add(column);
        }

        OnPropertyChanged(nameof(HasCustomColumnOrder));
    }

    /// <summary>A column as <see cref="UserSettings.ColumnOrder"/> spells it: its tag or status, or the Ungrouped marker.</summary>
    public static string ColumnKey(BugGroupViewModel column) => column.Key ?? UserSettings.UngroupedColumnKey;

    /// <summary>
    /// The columns in the order chosen for this grouping: the remembered ones first, in their
    /// remembered order, then any the order doesn't mention (a tag added since, say) in their usual
    /// order. Keys that no longer match a column are skipped, not lost: they stay in the setting, so a
    /// tag that comes back later takes its old place.
    /// </summary>
    private IEnumerable<BugGroupViewModel> InChosenOrder(string axis, List<BugGroupViewModel> columns)
    {
        if (!_columnOrders.TryGetValue(axis, out var order) || order.Count == 0)
        {
            return columns;
        }

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < order.Count; i++)
        {
            rank.TryAdd(order[i], i);
        }

        // Stable: equal ranks (the unlisted ones) keep the order they were built in.
        return columns
            .Select((column, index) => (column, index))
            .OrderBy(pair => rank.TryGetValue(ColumnKey(pair.column), out var place) ? place : int.MaxValue)
            .ThenBy(pair => pair.index)
            .Select(pair => pair.column)
            .ToList();
    }

    /// <summary>Whether the current grouping has an order of its own, so the header menu can offer a reset.</summary>
    public bool HasCustomColumnOrder => GroupCategory is { } axis && _columnOrders.ContainsKey(axis);

    /// <summary>
    /// Puts <paramref name="column"/> at <paramref name="index"/> on the board and remembers the new
    /// order for the current grouping. Moved in place rather than rebuilt, so the cards stay put.
    /// </summary>
    public void MoveColumn(BugGroupViewModel column, int index)
    {
        var from = BoardGroups.IndexOf(column);
        if (from < 0 || GroupCategory is not { } axis)
        {
            return;
        }

        index = Math.Clamp(index, 0, BoardGroups.Count - 1);
        if (index == from)
        {
            return;
        }

        BoardGroups.Move(from, index);
        RememberColumnOrder(axis);
    }

    /// <summary>Drag and drop of a column: it takes the place of the column it was dropped on.</summary>
    public void MoveColumnTo(BugGroupViewModel column, BugGroupViewModel target) => MoveColumn(column, BoardGroups.IndexOf(target));

    /// <summary>Forgets the current grouping's order and goes back to the usual one.</summary>
    public void ResetColumnOrder()
    {
        if (GroupCategory is { } axis && _columnOrders.Remove(axis))
        {
            RebuildBoard();
        }
    }

    /// <summary>
    /// Stores the board's current order for <paramref name="axis"/>. Keys from the old order that
    /// aren't on the board now (a tag nothing carries under a filter, an unusual status) keep their
    /// place relative to their neighbours, so a temporary absence doesn't scramble the order.
    /// </summary>
    private void RememberColumnOrder(string axis)
    {
        var shown = BoardGroups.Select(ColumnKey).ToList();
        var merged = new List<string>(shown);

        if (_columnOrders.TryGetValue(axis, out var old))
        {
            for (var i = 0; i < old.Count; i++)
            {
                if (merged.Contains(old[i], StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Put it after whichever earlier key from the old order is still here.
                var after = -1;
                for (var j = i - 1; j >= 0 && after < 0; j--)
                {
                    after = merged.FindIndex(key => string.Equals(key, old[j], StringComparison.OrdinalIgnoreCase));
                }

                merged.Insert(after + 1, old[i]);
            }
        }

        _columnOrders[axis] = merged;
        OnPropertyChanged(nameof(HasCustomColumnOrder));
    }

    /// <summary>
    /// One column per tag in <paramref name="category"/>, in the vocabulary's order. A report carrying
    /// two of those tags appears under both, because both statements are true of it, and reports with
    /// none of them land in a final Ungrouped column.
    /// </summary>
    private List<BugGroupViewModel> TagColumns(string category)
    {
        var columns = new List<BugGroupViewModel>();
        var byTag = new Dictionary<string, BugGroupViewModel>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in CategoryTagNames(category))
        {
            if (byTag.ContainsKey(name))
            {
                continue;
            }

            var focus = FocusFilter.ForTag(name);
            var column = new BugGroupViewModel(name, focus: focus, onFocus: FocusAction(focus));
            byTag[name] = column;
            columns.Add(column);
        }

        BugGroupViewModel? ungrouped = null;

        foreach (var row in Bugs)
        {
            var placed = false;

            // Trimmed, because the column keys come from KnownTagNames, which trims: an untrimmed
            // "Skill / Blitz " would otherwise miss its own column and land in Ungrouped.
            foreach (var label in row.Bug.Tags?.Select(tag => tag.Label.Trim()).Distinct(StringComparer.OrdinalIgnoreCase) ?? Enumerable.Empty<string>())
            {
                if (byTag.TryGetValue(label, out var column))
                {
                    column.Bugs.Add(row);
                    placed = true; // two tags from this category means two cards, and they open the same report
                }
            }

            if (!placed)
            {
                if (ungrouped is null)
                {
                    var none = FocusFilter.ForNoTagIn(category);
                    ungrouped = new BugGroupViewModel(null, focus: none, onFocus: FocusAction(none));
                }

                ungrouped.Bugs.Add(row);
            }
        }

        // Every tag gets its column, empty or not, and Ungrouped is always last: all of them are places
        // a card can be dragged to, and dropping on Ungrouped is how a tag comes off.
        if (ungrouped is null)
        {
            var none = FocusFilter.ForNoTagIn(category);
            ungrouped = new BugGroupViewModel(null, focus: none, onFocus: FocusAction(none));
        }

        columns.Add(ungrouped);
        return columns;
    }

    /// <summary>
    /// One column per status a report can be set to, plus any other status the reports on show have,
    /// in <see cref="StatusOrder"/>. Every
    /// report has exactly one status, so no card appears twice and no report needs an Ungrouped column
    /// — which is the difference worth having next to the tag axis, where the column totals can exceed
    /// the number of reports.
    /// </summary>
    private List<BugGroupViewModel> StatusColumns()
    {
        var present = Bugs
            .Select(row => StatusKey(row.Status))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // The tracker's own order first; a status it has started sending that isn't known here comes
        // after those, alphabetically, so a new state earns a column instead of going missing. A
        // report with no status at all goes last of all: the blank is not a stage of the pipeline but
        // the absence of one, which is the same reason Ungrouped goes last on the tag axis.
        // The statuses a report can be moved to are always there, empty or not, so a card can be
        // dragged into a stage nothing has reached yet.
        var known = StatusOrder.Where(key => present.Contains(key, StringComparer.OrdinalIgnoreCase) || FumbblBugClient.WritableStatuses.Contains(key));

        var unseen = present
            .Where(key => !StatusOrder.Contains(key, StringComparer.OrdinalIgnoreCase) && key.Length > 0)
            .OrderBy(key => key, StringComparer.OrdinalIgnoreCase);

        var blank = present.Any(key => key.Length == 0) ? new[] { string.Empty } : Array.Empty<string>();

        var order = known.Concat(unseen).Concat(blank);

        var columns = new List<BugGroupViewModel>();
        var byKey = new Dictionary<string, BugGroupViewModel>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in order)
        {
            var focus = FocusFilter.ForStatus(key);
            var column = new BugGroupViewModel(key, byStatus: true, focus: focus, onFocus: FocusAction(focus));
            byKey[key] = column;
            columns.Add(column);
        }

        foreach (var row in Bugs)
        {
            byKey[StatusKey(row.Status)].Bugs.Add(row);
        }

        return columns;
    }

    /// <summary>
    /// A status as a column key: trimmed and lower-case, so <c>Retest</c> and <c>retest</c> are one
    /// column. A report with no status still keys to the empty string, whose heading reads "unknown".
    /// </summary>
    private static string StatusKey(string? status) => status?.Trim().ToLowerInvariant() ?? string.Empty;
}
