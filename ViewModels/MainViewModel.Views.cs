using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BugManager.ViewModels;

/// <summary>
/// Saved views: the board's filters under a name, to switch between in one click. A view holds the
/// grouping, the pressed app button, the column filters, the search and the Duplicates toggle; it is
/// remembered between runs in the settings file.
/// </summary>
/// <remarks>
/// The view the board is "on" isn't remembered separately: it is whichever saved view the filters in
/// force match. Change a filter and the board is on no view until it matches one again, so the header
/// never names a view the board isn't showing.
/// </remarks>
public sealed partial class MainViewModel
{
    /// <summary>Saved views, in the order they were first saved.</summary>
    private readonly List<SavedView> _views = new();

    /// <summary>True while a view is being applied, so the redraws on the way don't settle the current view early.</summary>
    private bool _applyingView;

    /// <summary>The saved views, in the order they were first saved.</summary>
    public IReadOnlyList<SavedView> SavedViews => _views;

    public bool HasSavedViews => _views.Count > 0;

    /// <summary>The saved view the filters in force match; null when they match none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewsLabel))]
    private SavedView? _currentView;

    /// <summary>What the Views button says: the view the board is on, or just "Views".</summary>
    public string ViewsLabel => CurrentView?.Name ?? "Views";

    /// <summary>Takes the remembered views, dropping nameless ones and any second view of the same name.</summary>
    private void InitializeViews(UserSettings? restore)
    {
        foreach (var view in restore?.Views ?? Array.Empty<SavedView>())
        {
            var name = view?.Name?.Trim();
            if (!string.IsNullOrEmpty(name) && FindView(name) is null)
            {
                _views.Add(view! with { Name = name });
            }
        }
    }

    /// <summary>The saved view with this name, whatever its case; null when there is none.</summary>
    public SavedView? FindView(string name) =>
        _views.FirstOrDefault(view => string.Equals(view.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Saves the filters in force under <paramref name="name"/>. A view of that name already saved is
    /// replaced, keeping its place in the list. False for a blank name.
    /// </summary>
    public bool SaveView(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return false;
        }

        var view = Snapshot(name);
        var index = _views.FindIndex(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            _views[index] = view;
        }
        else
        {
            _views.Add(view);
        }

        OnViewsChanged();
        return true;
    }

    public void DeleteView(SavedView view)
    {
        if (_views.Remove(view))
        {
            OnViewsChanged();
        }
    }

    /// <summary>
    /// Puts the board on a saved view: its grouping, app button, column filters, search and Duplicates
    /// toggle replace the ones in force. A grouping that has since been hidden from Group by is shown
    /// again, since the view asks for it; one the tracker no longer has leaves the grouping as it is.
    /// </summary>
    public void ApplyView(SavedView view)
    {
        _applyingView = true;
        try
        {
            _focusFilters.Clear();
            foreach (var focus in (view.Focus ?? Array.Empty<string>()).Select(FocusFilter.Parse).OfType<FocusFilter>())
            {
                if (!_focusFilters.Any(existing => existing.SameAs(focus)))
                {
                    _focusFilters.Add(focus);
                }
            }

            SearchText = view.Search?.Trim() ?? string.Empty;
            _searchTerms = FuzzySearch.Terms(SearchText);
            PressAppFilter(view.AppFilter);
            ShowDuplicates = view.ShowDuplicates ?? false;

            if (view.GroupBy?.Trim() is { Length: > 0 } axis)
            {
                SetCategoryHidden(axis, false);
                if (GroupCategories.FirstOrDefault(category => string.Equals(category, axis, StringComparison.OrdinalIgnoreCase)) is { } listed)
                {
                    GroupCategory = listed;
                }
            }
        }
        finally
        {
            _applyingView = false;
        }

        ApplyTagFilter();
    }

    /// <summary>The filters in force, as a view called <paramref name="name"/>.</summary>
    private SavedView Snapshot(string name) => new()
    {
        Name = name,
        GroupBy = GroupCategory,
        AppFilter = CurrentAppFilter(),
        Focus = _focusFilters.Count == 0 ? null : _focusFilters.Select(focus => focus.Serialize()).ToList(),
        Search = _searchTerms.Count == 0 ? null : SearchText.Trim(),
        ShowDuplicates = ShowDuplicates ? true : null,
    };

    /// <summary>Whether two views show the same reports the same way; their names don't count.</summary>
    private static bool SameFilters(SavedView a, SavedView b)
    {
        static IReadOnlyList<FocusFilter> Focus(SavedView view) =>
            (view.Focus ?? Array.Empty<string>()).Select(FocusFilter.Parse).OfType<FocusFilter>().ToList();

        var focusA = Focus(a);
        var focusB = Focus(b);

        return string.Equals(a.GroupBy?.Trim(), b.GroupBy?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.AppFilter?.Trim(), b.AppFilter?.Trim(), StringComparison.OrdinalIgnoreCase)
            && (a.ShowDuplicates ?? false) == (b.ShowDuplicates ?? false)
            && FuzzySearch.Terms(a.Search ?? string.Empty).SequenceEqual(FuzzySearch.Terms(b.Search ?? string.Empty))
            && focusA.Count == focusB.Count
            && focusA.All(focus => focusB.Any(other => other.SameAs(focus)));
    }

    /// <summary>Finds the saved view the board is on now. Called after every redraw and regrouping.</summary>
    private void RefreshCurrentView()
    {
        if (_applyingView)
        {
            return;
        }

        var now = Snapshot(string.Empty);
        CurrentView = _views.FirstOrDefault(view => SameFilters(view, now));
    }

    private void OnViewsChanged()
    {
        OnPropertyChanged(nameof(SavedViews));
        OnPropertyChanged(nameof(HasSavedViews));
        RefreshCurrentView();
    }
}
