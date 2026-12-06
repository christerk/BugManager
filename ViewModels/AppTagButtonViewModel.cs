using System.Globalization;
using BugManager.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BugManager.ViewModels;

/// <summary>
/// One quick-filter button in the top bar: an <c>App / *</c> tag, or the special button for reports
/// that carry no app tag at all. The button's state lives here so the XAML is a plain toggle button
/// bound two ways to <see cref="IsSelected"/>, with the main view model deciding what a press means.
/// </summary>
/// <remarks>
/// Matching is done against the search rows already in memory: <c>POST search</c> accepts a
/// <c>tag</c> field but ignores it, so asking the server for one tag returns the whole open list.
/// </remarks>
public sealed partial class AppTagButtonViewModel : ObservableObject
{
    /// <summary>Prefix marking the app-level tags the top bar offers. The rest of the vocabulary is noise here.</summary>
    public const string AppTagPrefix = "App / ";

    /// <summary>Text for the button that shows reports with no app tag.</summary>
    public const string UncategorizedLabel = "Uncategorized";

    private readonly Action<AppTagButtonViewModel, bool> _onToggled;

    /// <summary>How many loaded reports this button would show, over the whole unfiltered result.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private int _count;

    /// <summary>Pressed state, bound to the toggle button.</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <param name="tagName">Full tag label to match, or null for the uncategorized button.</param>
    /// <param name="onToggled">Called when the pressed state changes, from code or from the toggle.</param>
    public AppTagButtonViewModel(string? tagName, Action<AppTagButtonViewModel, bool> onToggled)
    {
        TagName = tagName;
        _onToggled = onToggled;
    }

    /// <summary>Full tag label, e.g. <c>App / FFB</c>. Null for the uncategorized button.</summary>
    public string? TagName { get; }

    public bool IsUncategorized => TagName is null;

    /// <summary>Chip text — the tag without its <c>App / </c> prefix, since every chip shares it.</summary>
    public string Label => TagName is null ? UncategorizedLabel : DisplayName(TagName);

    /// <summary>The count as text, so the chip can bind to it directly.</summary>
    public string CountText => Count.ToString(CultureInfo.InvariantCulture);

    /// <summary>Strips the shared prefix for display: <c>App / FFBStats</c> becomes <c>FFBStats</c>.</summary>
    public static string DisplayName(string tagName) =>
        tagName.StartsWith(AppTagPrefix, StringComparison.OrdinalIgnoreCase)
            ? tagName[AppTagPrefix.Length..].Trim()
            : tagName;

    /// <summary>True when this button's filter describes the report.</summary>
    public bool Matches(BugSummary bug) => IsUncategorized
        ? !HasAppTag(bug)
        : bug.Tags?.Any(tag => string.Equals(tag.Label, TagName, StringComparison.OrdinalIgnoreCase)) ?? false;

    /// <summary>True when the report carries any <c>App / *</c> tag.</summary>
    public static bool HasAppTag(BugSummary bug) =>
        bug.Tags?.Any(tag => tag.Label.StartsWith(AppTagPrefix, StringComparison.OrdinalIgnoreCase)) ?? false;

    partial void OnIsSelectedChanged(bool value) => _onToggled(this, value);
}
