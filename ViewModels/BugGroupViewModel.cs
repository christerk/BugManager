using System.Collections.ObjectModel;

namespace BugManager.ViewModels;

/// <summary>
/// One column on the board: every visible report carrying one particular tag from the category that
/// is currently on the X axis, or — when the axis is <see cref="MainViewModel.StatusAxis"/> — every
/// report in one particular status, or the reports that carry none of that category's tags.
/// </summary>
/// <remarks>
/// The cards are the same <see cref="BugListItemViewModel"/> objects the flat list holds, so opening
/// a report from one column marks the card in the other column too.
/// </remarks>
public sealed class BugGroupViewModel
{
    /// <summary>Heading for the column of reports that have no tag from the grouped category.</summary>
    public const string UngroupedTitle = "Ungrouped";

    private readonly bool _byStatus;

    /// <param name="key">
    /// What this column collects: a full tag label such as <c>Skill / Blitz</c>, a status word such as
    /// <c>retest</c> when <paramref name="byStatus"/> is set, or null for the ungrouped column.
    /// </param>
    /// <param name="focus">The filter "only this column" stands for, or null when the column can't be focused.</param>
    /// <param name="onFocus">What the column's focus button does; the main view model adds the filter.</param>
    public BugGroupViewModel(string? key, bool byStatus = false, FocusFilter? focus = null, Action<FocusFilter>? onFocus = null)
    {
        Key = key;
        _byStatus = byStatus;
        Focus = focus;
        CanFocus = focus is not null && onFocus is not null;
        FocusCommand = new CommunityToolkit.Mvvm.Input.RelayCommand(() =>
        {
            if (focus is not null)
            {
                onFocus?.Invoke(focus);
            }
        });
    }

    /// <summary>The filter that keeps only this column's reports.</summary>
    public FocusFilter? Focus { get; }

    /// <summary>
    /// Whether the heading offers its focus button. False when there is nothing to add — including
    /// when this very filter is already on, since the board then shows nothing but this column's reports.
    /// </summary>
    public bool CanFocus { get; }

    /// <summary>Narrows the whole board to this column's reports, as a filter that outlives the grouping.</summary>
    public CommunityToolkit.Mvvm.Input.IRelayCommand FocusCommand { get; }

    /// <summary>Tooltip for the focus button, naming what it keeps.</summary>
    public string FocusToolTip => "Show only " + (Focus?.Label ?? Title) + " — keeps when you regroup";

    /// <summary>The column's key: tag label, status word, or null for the ungrouped column.</summary>
    public string? Key { get; }

    public bool IsUngrouped => Key is null;

    /// <summary>
    /// Column heading. A tag column shows the label without the category the whole board is already
    /// split by, since repeating "Skill / " above every column says nothing, and
    /// <c>Fixed In / Version 1.3.4</c> keeps whatever follows the separator for the same reason. A
    /// status column shows the tracker's status spelled the way the cards spell it.
    /// </summary>
    public string Title => Key is null ? UngroupedTitle : _byStatus ? Format.Status(Key) : MainViewModel.WithoutCategory(Key);

    /// <summary>
    /// What the heading stands for — the full tag label, since the heading drops its category. Null
    /// when the heading already says everything, which is the case for a status and for Ungrouped.
    /// </summary>
    public string? ToolTip => _byStatus || IsUngrouped ? null : Key;

    /// <summary>Cards in this column, in the order the search returned them.</summary>
    public ObservableCollection<BugListItemViewModel> Bugs { get; } = new();

    public int Count => Bugs.Count;

    public override string ToString() => Title + " (" + Count + ")";
}
