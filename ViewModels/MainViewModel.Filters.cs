using System.Collections.ObjectModel;
using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// The filters on the board: the column focus filters, the search, and the app quick-filter
/// buttons, and the counts and status line they produce.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The focus filters in force, oldest first.</summary>
    public IReadOnlyList<FocusFilter> FocusFilters => _focusFilters;

    /// <summary>Adds a column's filter (unless the same one is already on) and redraws.</summary>
    public void AddFocus(FocusFilter focus)
    {
        if (_focusFilters.Any(existing => existing.SameAs(focus)))
        {
            return;
        }

        _focusFilters.Add(focus);
        ApplyTagFilter();
    }

    public void RemoveFocus(FocusFilter focus)
    {
        if (_focusFilters.RemoveAll(existing => existing.SameAs(focus)) > 0)
        {
            ApplyTagFilter();
        }
    }

    /// <summary>Drops every focus filter and the search text; the pressed app button stays, being shown by its own row.</summary>
    [RelayCommand]
    private void ClearFilters()
    {
        _focusFilters.Clear();
        ClearTextFilter();
    }

    /// <summary>The search pill's X: back to no search text, then redraw.</summary>
    private void ClearTextFilter()
    {
        SearchText = string.Empty;
        _searchTerms = Array.Empty<string>();
        ApplyTagFilter();
    }

    /// <summary>
    /// Takes the box's current text as the search and redraws, unless the words haven't changed (a
    /// space typed, a letter's case). Cheap enough to run on every keystroke.
    /// </summary>
    public void ApplySearch()
    {
        var terms = FuzzySearch.Terms(SearchText);
        if (terms.SequenceEqual(_searchTerms))
        {
            return;
        }

        _searchTerms = terms;
        ApplyTagFilter();
    }

    /// <summary>The column's focus callback, or null when that filter is already on and the button would do nothing.</summary>
    private Action<FocusFilter>? FocusAction(FocusFilter focus) =>
        _focusFilters.Any(existing => existing.SameAs(focus)) ? null : AddFocus;

    private void RebuildFilterPills()
    {
        ActiveFilters.Clear();

        foreach (var focus in _focusFilters)
        {
            ActiveFilters.Add(new FilterPillViewModel(focus.Label, "Remove this filter", () => RemoveFocus(focus)));
        }

        if (_searchTerms.Count > 0)
        {
            ActiveFilters.Add(new FilterPillViewModel("Search: " + string.Join(" ", _searchTerms), "Clear the search", ClearTextFilter));
        }
    }

    /// <summary>
    /// Rebuilds the buttons, keeping the pressed one if its tag survived. Fresh buttons start
    /// unpressed, so building the row can't be mistaken for a click; only the restore can, and that
    /// is meant to read as one.
    /// </summary>
    private void SetAppTagButtons(IReadOnlyList<string> tagNames)
    {
        var pressedName = _activeTagButton?.TagName;
        var pressedUncategorized = _activeTagButton?.IsUncategorized ?? false;

        AppTagButtons.Clear();
        foreach (var name in tagNames)
        {
            AppTagButtons.Add(new AppTagButtonViewModel(name, OnAppTagButtonToggled));
        }

        AppTagButtons.Add(new AppTagButtonViewModel(null, OnAppTagButtonToggled));

        var restore = AppTagButtons.FirstOrDefault(button => button.IsUncategorized
            ? pressedUncategorized
            : string.Equals(button.TagName, pressedName, StringComparison.OrdinalIgnoreCase));

        if (restore is not null)
        {
            restore.IsSelected = true; // presses it, which sets the filter and rebuilds the list
            return;
        }

        // The pressed filter has no button any more (or never had one: a remembered filter whose tag
        // the vocabulary didn't deliver). Nothing on screen would show it as pressed, so it is dropped
        // rather than left narrowing the board invisibly.
        _activeTagButton = null;

        ApplyTagFilter();
    }

    /// <summary>The pressed app button as the settings spell it: a full tag, <see cref="UserSettings.UncategorizedFilter"/>, or null.</summary>
    private string? CurrentAppFilter() => _activeTagButton switch
    {
        null => null,
        { IsUncategorized: true } => UserSettings.UncategorizedFilter,
        var button => button.TagName,
    };

    /// <summary>
    /// A button standing in for a remembered filter until the vocabulary brings the real buttons, which
    /// then press its twin (<see cref="SetAppTagButtons"/>). Null for no filter.
    /// </summary>
    private AppTagButtonViewModel? StandInButton(string? filter)
    {
        filter = filter?.Trim();
        return string.IsNullOrEmpty(filter) ? null
            : string.Equals(filter, UserSettings.UncategorizedFilter, StringComparison.Ordinal) ? new AppTagButtonViewModel(null, OnAppTagButtonToggled)
            : new AppTagButtonViewModel(filter, OnAppTagButtonToggled);
    }

    /// <summary>
    /// Presses the button for <paramref name="filter"/> (settings spelling) and releases the rest, without
    /// redrawing; null releases them all. Before the buttons exist the filter waits in a stand-in.
    /// </summary>
    private void PressAppFilter(string? filter)
    {
        if (AppTagButtons.Count == 0)
        {
            _activeTagButton = StandInButton(filter);
            return;
        }

        filter = filter?.Trim();
        var match = string.IsNullOrEmpty(filter) ? null : AppTagButtons.FirstOrDefault(button =>
            button.IsUncategorized
                ? string.Equals(filter, UserSettings.UncategorizedFilter, StringComparison.Ordinal)
                : string.Equals(button.TagName, filter, StringComparison.OrdinalIgnoreCase));

        _syncingButtons = true;
        foreach (var button in AppTagButtons)
        {
            button.IsSelected = ReferenceEquals(button, match);
        }

        _syncingButtons = false;
        _activeTagButton = match;
    }

    /// <summary>
    /// Handles a press. One button at a time, and pressing the one already down releases it. The
    /// search box is a separate filter and keeps its text either way.
    /// </summary>
    private void OnAppTagButtonToggled(AppTagButtonViewModel button, bool isSelected)
    {
        if (_syncingButtons)
        {
            return; // a change the view model made itself
        }

        if (isSelected)
        {
            // Drop the marker before releasing the siblings, so their deselection isn't read as
            // someone clearing the filter that was just set.
            _syncingButtons = true;
            foreach (var other in AppTagButtons.Where(other => !ReferenceEquals(other, button)))
            {
                other.IsSelected = false;
            }

            _syncingButtons = false;

            _activeTagButton = button;
            ApplyTagFilter();
            return;
        }

        if (ReferenceEquals(_activeTagButton, button))
        {
            _activeTagButton = null;
            ApplyTagFilter();
        }
    }

    /// <summary>
    /// Rebuilds the visible rows and the board columns from what the last search returned, applying
    /// the pressed button, the search and the focus filters, and refreshes the counts so each button says what clicking
    /// it would give.
    /// </summary>
    private void ApplyTagFilter(string? preserveId = null)
    {
        var keepId = preserveId ?? SelectedBug?.Id;
        _searchScores.Clear();
        var visible = _allBugs.Where(row => MatchesFilter(row) && !IsFolded(row)).ToList();

        // While searching, the best matches go first, which puts them at the top of their columns;
        // ties keep the server's order. Without a search the order is the server's.
        if (_searchTerms.Count > 0)
        {
            visible = visible.OrderByDescending(row => _searchScores[row]).ToList();
        }

        Bugs.Clear();
        foreach (var row in visible)
        {
            Bugs.Add(row);
        }

        RecomputeCounts();
        RebuildFilterPills();
        RefreshGroupCategories();
        UpdateDuplicateBadges();
        RebuildBoard();
        StatusText = BuildStatusText(visible.Count, _allBugs.Count);

        // With the pane shut there is nothing for a selection to show, and making one would fire two
        // requests for a report nobody asked to read. With it open, the same report stays open if it
        // is still on the board, and otherwise the pane follows the first card that is.
        // A report opened from a link and not on the board stays open: the board changing doesn't
        // change which report the link led to.
        // So does a duplicate opened from its original's list, which is folded off the board.
        var offBoard = SelectedBug is { } open && (ReferenceEquals(open, _offBoard) || (open.Id == keepId && IsFolded(open))) ? open : null;
        SelectedBug = IsDetailOpen
            ? visible.FirstOrDefault(row => string.Equals(row.Id, keepId, StringComparison.Ordinal)) ?? offBoard ?? visible.FirstOrDefault()
            : null;

        // Nothing left on the board to show: shut the pane rather than leave an empty sheet open.
        if (SelectedBug is null)
        {
            IsDetailOpen = false;
        }

        RefreshDuplicatePane();
        RefreshCurrentView();
    }

    /// <summary>Every focus filter holds.</summary>
    private bool MatchesFocus(BugListItemViewModel row) => _focusFilters.All(focus => focus.Matches(row.Bug));

    private bool MatchesFilter(BugListItemViewModel row) =>
        MatchesFocus(row) && (_activeTagButton?.Matches(row.Bug) ?? true) && MatchesSearch(row);

    /// <summary>Every search word is found somewhere in the report; the score is kept for ordering.</summary>
    private bool MatchesSearch(BugListItemViewModel row)
    {
        if (_searchTerms.Count == 0)
        {
            return true;
        }

        if (FuzzySearch.Score(row.Bug, _searchTerms, PostersOf(row.Id)) is not { } score)
        {
            return false;
        }

        _searchScores[row] = score;
        return true;
    }

    /// <summary>
    /// Counts describe the loaded result within the focus filters and the search, ignoring which app
    /// button is down:
    /// each says what pressing it would show from here, and pressing one never empties the others.
    /// </summary>
    private void RecomputeCounts()
    {
        var inFocus = _allBugs.Where(row => MatchesFocus(row) && MatchesSearch(row) && !IsFolded(row)).ToList();

        foreach (var button in AppTagButtons)
        {
            button.Count = inFocus.Count(row => button.Matches(row.Bug));
        }
    }

    private string BuildStatusText(int shown, int total)
    {
        var noun = total == 1 ? "report" : "reports";
        var folded = FoldedCount is > 0 and var count ? $" · {count} folded under {(count == 1 ? "its original" : "their originals")}" : string.Empty;
        return BuildStatusTextCore(shown, total, noun) + folded;
    }

    private string BuildStatusTextCore(int shown, int total, string noun)
    {

        if (_activeTagButton is { } button)
        {
            var scope = button.IsUncategorized ? "no app tag" : button.TagName;
            return $"{shown} of {total} open {noun} — {scope}";
        }

        // Search and focus filters: the pills say which, the count says how much is left. A search
        // made while the threads are still being read may find more once they are.
        var reading = _searchTerms.Count > 0 && IsReadingPosters ? " — still reading who posted where…" : string.Empty;
        return _focusFilters.Count > 0 || _searchTerms.Count > 0 ? $"{shown} of {total} open {noun}{reading}" : $"{total} open {noun}";
    }
}
