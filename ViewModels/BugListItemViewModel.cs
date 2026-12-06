using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// One card on the board. Wraps the raw <see cref="Models.BugSummary"/> and adds the display strings
/// the card template binds to, so the template stays free of formatting logic.
/// </summary>
/// <remarks>
/// <para>
/// The report's text is deliberately not surfaced here: a card carries status, score, date, comment
/// count and title, and the body is what the slide-in pane is for.
/// </para>
/// <para>
/// Everything except <see cref="IsSelected"/> is fixed after construction — search results are
/// replaced wholesale on every refresh, so rows never need to re-raise their labels.
/// </para>
/// </remarks>
public sealed partial class BugListItemViewModel : ObservableObject
{
    private readonly Action<BugListItemViewModel>? _onSelect;

    /// <param name="bug">The API record this card shows.</param>
    /// <param name="onSelect">
    /// Invoked when the card is clicked. The callback lives here rather than as a command on the main
    /// view model because WinUI 3 bindings have no <c>FindAncestor</c>, so a template can only reach
    /// the window's view model through an <c>ElementName</c> — and a template inside a template makes
    /// that fragile. Handing the card its own command keeps the XAML dumb.
    /// </param>
    public BugListItemViewModel(BugSummary bug, Action<BugListItemViewModel>? onSelect = null)
    {
        _bug = bug;
        _onSelect = onSelect;
    }

    /// <summary>The unformatted API record, for the detail pane and for matching on tags.</summary>
    /// <summary>
    /// The report as last known. Replaced when the app itself changes the report's status or tags,
    /// so the card shows the change without waiting for the next search.
    /// </summary>
    public BugSummary Bug
    {
        get => _bug;
        set
        {
            if (SetProperty(ref _bug, value))
            {
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(ScoreLabel));
                OnPropertyChanged(nameof(PostsLabel));
                OnPropertyChanged(nameof(ReportedLabel));
                OnPropertyChanged(nameof(TagsText));
                OnPropertyChanged(nameof(ReferenceLabel));
            }
        }
    }

    private BugSummary _bug;

    public string Id => Bug.Id;

    public string Title => Format.Title(Bug.Title);

    /// <summary>Raw status, bound by the colour converter.</summary>
    public string Status => Bug.Status ?? string.Empty;

    public string StatusLabel => Format.Status(Bug.Status);

    public string ScoreLabel => Format.Score(Bug.Score);

    public string PostsLabel => Format.Posts(Bug.NumPosts);

    public string ReportedLabel => Format.Date(Bug.ReportDate);

    public string TagsText => Format.Tags(Bug.Tags);

    public string ReferenceLabel => string.IsNullOrWhiteSpace(Bug.Ref) ? string.Empty : "ref " + Bug.Ref;

    public string WebUrl => FumbblBugClient.BugPageUrl(Bug.Id);

    /// <summary>
    /// True for the card whose report is open in the detail pane, which is what the accent ring in
    /// the card template keys off. A report that carries two tags from the grouped category appears
    /// as a card in two columns, and both of them light up — the same report is open in both.
    /// </summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>How many open reports are marked as duplicates of this one; set as the board is built.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DuplicatesLabel), nameof(HasDuplicates))]
    private int _duplicateCount;

    public bool HasDuplicates => DuplicateCount > 0;

    /// <summary>"+2 dup", on the original's card.</summary>
    public string DuplicatesLabel => DuplicateCount > 0 ? "+" + DuplicateCount + " dup" : string.Empty;

    /// <summary>
    /// On a duplicate's card when it shows on the board: "Duplicate of #4692", or, when that report
    /// is no longer open, "Original #4692 closed" (<see cref="IsOrphanedDuplicate"/>). Empty otherwise.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlainDuplicateNote))]
    private string _duplicateNote = string.Empty;

    /// <summary>A duplicate whose original is closed or gone: it shows on the board, amber, so it isn't left open by accident.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlainDuplicateNote))]
    private bool _isOrphanedDuplicate;

    /// <summary>The note when it's the quiet kind ("Duplicate of #4692"); empty when there's none or it's the amber one.</summary>
    public string PlainDuplicateNote => IsOrphanedDuplicate ? string.Empty : DuplicateNote;

    /// <summary>What clicking the card does: opens the slide-in pane on this report.</summary>
    [RelayCommand]
    private void Select() => _onSelect?.Invoke(this);

    public override string ToString() => "#" + Id + " " + Title;
}
