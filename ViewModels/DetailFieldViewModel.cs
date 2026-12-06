namespace BugManager.ViewModels;

/// <summary>One choice in a detail field's menu: a status, or a tag of the field's category.</summary>
/// <param name="Key">The status key (<c>needinfo</c>) or full tag label (<c>App / FFB</c>) to apply.</param>
/// <param name="Label">What the menu shows: the status spelled out, or the tag without its category.</param>
/// <param name="IsCurrent">Whether the report has it now; shown ticked.</param>
public sealed record DetailOption(string Key, string Label, bool IsCurrent);

/// <summary>
/// One row of the report pane's classification list: Status, or a tag category such as App, with what
/// the report has now and a menu to change it.
/// </summary>
/// <remarks>
/// Rebuilt whenever the report or the account changes, so it is a plain snapshot rather than an
/// observable object. The menu itself is built in code-behind from <see cref="Options"/>, since a
/// <c>MenuFlyout</c>'s items can't be bound.
/// </remarks>
public sealed class DetailFieldViewModel
{
    public DetailFieldViewModel(string title, string? category, IReadOnlyList<DetailOption> options, bool canEdit, string? toolTip = null)
    {
        _toolTip = toolTip;
        Title = title;
        Category = category;
        Options = options;
        CanEdit = canEdit;

        var current = options.Where(option => option.IsCurrent).Select(option => option.Label).ToList();
        ValueText = current.Count == 0 ? "None" : string.Join(", ", current);
        HasValue = current.Count > 0;
    }

    /// <summary>"Status", or the category's name.</summary>
    public string Title { get; }

    /// <summary>The tag category this row edits; null for the Status row.</summary>
    public string? Category { get; }

    public bool IsStatus => Category is null;

    public IReadOnlyList<DetailOption> Options { get; }

    /// <summary>What the report has now: "Accepted", "FFB", "Dodge, Blitz", or "None".</summary>
    public string ValueText { get; }

    public bool HasValue { get; }

    /// <summary>A tag row with a tag in it offers "Remove"; a status can only be changed, not removed.</summary>
    public bool CanRemove => !IsStatus && HasValue;

    /// <summary>False when not signed in: the row still shows the value but its menu doesn't open.</summary>
    public bool CanEdit { get; }

    private readonly string? _toolTip;

    /// <summary>What hovering says: the given text (a virtual tag's recipe), else whether it can be changed.</summary>
    public string ToolTip => _toolTip ?? (CanEdit ? "Change " + Title : "Sign in under Settings › Account to change this");

    public override string ToString() => Title + ": " + ValueText;
}
