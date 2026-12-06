using BugManager.Models;
using BugManager.Services;

namespace BugManager.ViewModels;

/// <summary>
/// Virtual tags: categories the app computes from two real ones (see <see cref="VirtualTagDefinition"/>).
/// </summary>
/// <remarks>
/// <para>
/// Each report on the board carries its computed tags in its tag list, marked
/// <see cref="BugTag.IsVirtual"/>, so grouping, column focus, the pane's fields and everything else
/// that reads tags treats them like any other. They are worked out again whenever a report comes in
/// or changes, and for every report whenever the definitions change.
/// </para>
/// <para>
/// They are never written: a virtual column takes no drops, a virtual field has no menu, and the
/// write paths only ever send real tags. Changing an input (say Severity) is what changes them.
/// </para>
/// </remarks>
public sealed partial class MainViewModel
{
    private IReadOnlyList<VirtualTagDefinition> _virtualTags = Array.Empty<VirtualTagDefinition>();

    /// <summary>The definitions in force.</summary>
    public IReadOnlyList<VirtualTagDefinition> VirtualTagDefinitions => _virtualTags;

    /// <summary>The settings page that edits them.</summary>
    public VirtualTagsSettingsViewModel VirtualTagSettings { get; private set; } = null!;

    public bool IsVirtualCategory(string? category) =>
        category is not null && _virtualTags.Any(definition => string.Equals(definition.Name.Trim(), category.Trim(), StringComparison.OrdinalIgnoreCase));

    private VirtualTagDefinition? VirtualDefinition(string category) =>
        _virtualTags.FirstOrDefault(definition => string.Equals(definition.Name.Trim(), category.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>What hovering a virtual field in the pane says.</summary>
    private string? VirtualRecipe(string category) =>
        VirtualDefinition(category) is { } definition
            ? $"Computed from {definition.RowCategory} and {definition.ColumnCategory} (Settings › Virtual tags)"
            : null;

    private BugSummary WithVirtualTags(BugSummary bug) => VirtualTags.Apply(bug, _virtualTags);

    private void InitializeVirtualTags(UserSettings? restore)
    {
        _virtualTags = Sanitize(restore?.VirtualTags ?? Array.Empty<VirtualTagDefinition>());
        VirtualTagSettings = new VirtualTagsSettingsViewModel(() => _virtualTags, SetVirtualTags, RealCategories, RealValuesOf);
    }

    /// <summary>
    /// Real tag categories, the ones a virtual tag can read: from the vocabulary and the reports'
    /// own tags, without the computed ones, alphabetically.
    /// </summary>
    public IReadOnlyList<string> RealCategories() => RealTagNames()
        .Select(CategoryOf)
        .Where(category => category.Length > 0 && !IsVirtualCategory(category))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(category => category, StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>The values a real category has, in the vocabulary's order, without the category.</summary>
    public IReadOnlyList<string> RealValuesOf(string category) => RealTagNames()
        .Where(name => string.Equals(CategoryOf(name), category.Trim(), StringComparison.OrdinalIgnoreCase))
        .Select(WithoutCategory)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private IEnumerable<string> RealTagNames() => _tagNames.Concat(_allBugs
        .SelectMany(row => row.Bug.Tags ?? Array.Empty<BugTag>())
        .Where(tag => !tag.IsVirtual)
        .Select(tag => tag.Label.Trim())
        .Where(label => label.Length > 0)
        .OrderBy(label => label, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Puts new definitions in force: every report's computed tags are worked out again, categories
    /// that went away leave the Group by menu (the board moves to Status if it was on one), and the
    /// board and pane are redrawn.
    /// </summary>
    public void SetVirtualTags(IReadOnlyList<VirtualTagDefinition> definitions)
    {
        var old = _virtualTags;
        _virtualTags = Sanitize(definitions);

        foreach (var gone in old.Select(definition => definition.Name.Trim()).Where(name => !IsVirtualCategory(name)))
        {
            ForgetCategory(gone);
        }

        foreach (var row in _allBugs)
        {
            row.Bug = WithVirtualTags(row.Bug);
        }

        if (_offBoard is { } offBoard)
        {
            offBoard.Bug = WithVirtualTags(offBoard.Bug);
        }

        RefreshGroupCategories();
        ApplyTagFilter(_detailItem?.Id);
        RebuildDetailFields();
    }

    /// <summary>A virtual category that no longer exists: out of the picker, the settings ticks and the focus filters, unless real tags still use the name.</summary>
    private void ForgetCategory(string category)
    {
        if (RealCategories().Contains(category, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.Equals(GroupCategory, category, StringComparison.OrdinalIgnoreCase))
        {
            GroupCategory = StatusAxis;
        }

        foreach (var listed in GroupCategories.Where(name => string.Equals(name, category, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            GroupCategories.Remove(listed);
        }

        foreach (var toggle in CategoryToggles.Where(toggle => string.Equals(toggle.Name, category, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            CategoryToggles.Remove(toggle);
        }

        foreach (var focus in _focusFilters.Where(focus => focus.Kind != FocusKind.Status && string.Equals(focus.Kind == FocusKind.Tag ? CategoryOf(focus.Value) : focus.Value, category, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            RemoveFocus(focus);
        }

        OnPropertyChanged(nameof(HasCategoryToggles));
    }

    /// <summary>Drops definitions that can't work: no name, no values, a missing axis, or a name already taken.</summary>
    private static IReadOnlyList<VirtualTagDefinition> Sanitize(IReadOnlyList<VirtualTagDefinition> definitions)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { StatusAxis };
        return definitions
            .Where(definition => definition.Name.Trim().Length > 0
                                 && !definition.Name.Contains(CategorySeparator, StringComparison.Ordinal)
                                 && definition.Values.Any(value => value.Trim().Length > 0)
                                 && definition.RowCategory.Trim().Length > 0
                                 && definition.ColumnCategory.Trim().Length > 0
                                 && names.Add(definition.Name.Trim()))
            .ToList();
    }
}
