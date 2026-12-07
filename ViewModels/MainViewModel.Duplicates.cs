using System.Collections.ObjectModel;
using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// Duplicate reports: one report marked as a duplicate of another folds away under it, stays
/// readable from it, and is closed along with it.
/// </summary>
/// <remarks>
/// <para>
/// The mark lives on FUMBBL, as a "Duplicate of #1234" comment on the duplicate (see
/// <see cref="Duplicates"/>), and is read back from the threads the app reads anyway. A duplicate
/// leaves the board only while its original is known and still open; until its thread has been read,
/// or once the original is closed, it is on the board like any report — the closed case with an amber
/// badge — so nothing is hidden on a guess and nothing is left open unseen.
/// </para>
/// <para>
/// Closing an original with open duplicates asks first, and can close them in the same go, each with
/// a comment saying why.
/// </para>
/// </remarks>
public sealed partial class MainViewModel
{
    /// <summary>Each report marked as a duplicate, and the report it duplicates, from its thread.</summary>
    private readonly Dictionary<string, string> _duplicateOf = new(StringComparer.Ordinal);

    /// <summary>A mark changed during the background reading; the board is redrawn once at its end.</summary>
    private bool _duplicatesChanged;

    /// <summary>Shows folded duplicates on the board again, badged, instead of only under their originals.</summary>
    [ObservableProperty]
    private bool _showDuplicates;

    partial void OnShowDuplicatesChanged(bool value)
    {
        if (HasSearched)
        {
            ApplyTagFilter(_detailItem?.Id);
        }
        else
        {
            RefreshCurrentView();
        }
    }

    /// <summary>The report <paramref name="bugId"/> is marked as a duplicate of, or null.</summary>
    public string? DuplicateOriginalOf(string bugId) => _duplicateOf.TryGetValue(bugId, out var original) ? original : null;

    /// <summary>The original's card while it's on the board and open; null for none, closed or not loaded.</summary>
    private BugListItemViewModel? OpenOriginalOf(string bugId) =>
        DuplicateOriginalOf(bugId) is { } id
            ? _allBugs.FirstOrDefault(row => row.Id == id && !Format.IsClosed(row.Status))
            : null;

    /// <summary>Whether a card stays off the board, under its original.</summary>
    private bool IsFolded(BugListItemViewModel row) => !ShowDuplicates && OpenOriginalOf(row.Id) is not null;

    /// <summary>Reports on the board marked as duplicates of <paramref name="bugId"/>, open or not, in board order.</summary>
    public IReadOnlyList<BugListItemViewModel> DuplicatesOf(string bugId) =>
        _allBugs.Where(row => row.Id != bugId && DuplicateOriginalOf(row.Id) == bugId).DistinctBy(row => row.Id).ToList();

    private List<BugListItemViewModel> OpenDuplicatesOf(string bugId) =>
        DuplicatesOf(bugId).Where(row => !Format.IsClosed(row.Status)).ToList();

    /// <summary>A thread was read: note what it says about duplicates.</summary>
    private void RememberDuplicate(string bugId, IReadOnlyList<BugComment> comments) =>
        SetDuplicateOf(bugId, Duplicates.OriginalOf(bugId, comments));

    private void SetDuplicateOf(string bugId, string? original)
    {
        if (DuplicateOriginalOf(bugId) == original)
        {
            return;
        }

        if (original is null)
        {
            _duplicateOf.Remove(bugId);
        }
        else
        {
            _duplicateOf[bugId] = original;
        }

        // Dozens of threads come in during the background reading: one redraw at its end does.
        if (IsReadingPosters)
        {
            _duplicatesChanged = true;
        }
        else
        {
            OnDuplicatesChanged();
        }
    }

    private void OnDuplicatesChanged()
    {
        _duplicatesChanged = false;
        if (HasSearched)
        {
            ApplyTagFilter(_detailItem?.Id);
        }
        else
        {
            RefreshDuplicatePane();
        }
    }

    /// <summary>The badges on every card, as the board is built.</summary>
    private void UpdateDuplicateBadges()
    {
        var counts = _allBugs
            .DistinctBy(row => row.Id)
            .Where(row => !Format.IsClosed(row.Status))
            .Select(row => DuplicateOriginalOf(row.Id))
            .OfType<string>()
            .GroupBy(id => id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        foreach (var row in _allBugs)
        {
            row.DuplicateCount = counts.TryGetValue(row.Id, out var count) ? count : 0;

            var original = DuplicateOriginalOf(row.Id);
            var orphaned = original is not null && OpenOriginalOf(row.Id) is null && !Format.IsClosed(row.Status);
            row.IsOrphanedDuplicate = orphaned;
            row.DuplicateNote = original is null ? string.Empty
                : orphaned ? "Original #" + original + " closed"
                : "Duplicate of #" + original;
        }

        var known = _allBugs.Any(row => DuplicateOriginalOf(row.Id) is not null);
        if (known != HasKnownDuplicates)
        {
            HasKnownDuplicates = known;
            OnPropertyChanged(nameof(HasKnownDuplicates));
        }
    }

    /// <summary>Whether any open report is marked as a duplicate, which is when the board's Duplicates toggle shows.</summary>
    public bool HasKnownDuplicates { get; private set; }

    /// <summary>Whether the pane's report can be marked as a duplicate: signed in, and not marked already.</summary>
    public bool CanMarkDuplicate => CanEdit && _detailItem is not null && !HasDetailDuplicateOf;

    /// <summary>How many cards are folded away just now, for the status line.</summary>
    private int FoldedCount => _allBugs.DistinctBy(row => row.Id).Count(IsFolded);

    // ---------------------------------------------------------------- the pane

    /// <summary>"Duplicate of #4692 · Reroll that wasnt there", on a duplicate's pane; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetailDuplicateOf))]
    private string _detailDuplicateOf = string.Empty;

    public bool HasDetailDuplicateOf => DetailDuplicateOf.Length > 0;

    /// <summary>The open report is a duplicate whose original is closed or gone.</summary>
    [ObservableProperty]
    private bool _isDetailDuplicateOrphaned;

    /// <summary>The number the banner's Open button goes to.</summary>
    private string? _detailOriginalId;

    /// <summary>The open report's duplicates, collapsed, each opening to its own report and thread.</summary>
    public ObservableCollection<DuplicateViewModel> DetailDuplicates { get; } = new();

    public bool HasDetailDuplicates => DetailDuplicates.Count > 0;

    /// <summary>"Duplicates (2)".</summary>
    public string DetailDuplicatesHeader => "Duplicates (" + DetailDuplicates.Count + ")";

    /// <summary>The pane's banner and duplicate list, for the report it shows now.</summary>
    private void RefreshDuplicatePane()
    {
        var open = _detailItem;
        var original = open is null ? null : DuplicateOriginalOf(open.Id);
        _detailOriginalId = original;

        if (original is null)
        {
            DetailDuplicateOf = string.Empty;
            IsDetailDuplicateOrphaned = false;
        }
        else
        {
            var bug = ReportById(original);
            DetailDuplicateOf = "Duplicate of #" + original + (string.IsNullOrWhiteSpace(bug?.Title) ? string.Empty : " · " + Format.Title(bug!.Title));

            // Not on the board and not looked up yet: ask once (a hand-written "#1234" makes no link
            // pill, which would otherwise have asked). A lookup that failed counts as gone.
            IsDetailDuplicateOrphaned = bug is null ? _knownReports.ContainsKey(original) : Format.IsClosed(bug.Status);
            if (bug is null && !_knownReports.ContainsKey(original) && !_lookingUp.Contains(original))
            {
                LinkLookups = LookUpReportsAsync(new[] { original });
            }
        }

        var wanted = open is null ? new List<BugListItemViewModel>() : DuplicatesOf(open.Id);

        // Rebuilt only when the list itself changes, so a row someone opened stays open.
        if (!wanted.Select(row => row.Id).SequenceEqual(DetailDuplicates.Select(row => row.Id)))
        {
            DetailDuplicates.Clear();
            foreach (var row in wanted)
            {
                DetailDuplicates.Add(new DuplicateViewModel(row.Bug, (id, token) => _client.GetCommentsAsync(id, token), OpenLinkedReport, image => ViewedImage = image, Translator));
            }
        }

        OnPropertyChanged(nameof(HasDetailDuplicates));
        OnPropertyChanged(nameof(DetailDuplicatesHeader));
        OnPropertyChanged(nameof(CanMarkDuplicate));
    }

    /// <summary>The banner's Open: the report this one duplicates, with Back to return.</summary>
    [RelayCommand]
    private Task OpenOriginalAsync() => _detailOriginalId is { } id ? OpenBugAsync(id) : Task.CompletedTask;

    /// <summary>The banner's "Not a duplicate".</summary>
    [RelayCommand]
    private Task UnmarkOpenDuplicateAsync() => _detailItem is { } item ? UnmarkDuplicateAsync(item) : Task.CompletedTask;

    /// <summary>
    /// Reports the "Mark as duplicate of…" box offers for <paramref name="query"/>: a number names a
    /// report outright, anything else is matched as a search would. Never the report itself.
    /// </summary>
    public IReadOnlyList<BugListItemViewModel> DuplicateCandidates(string excludeId, string? query, int limit = 8)
    {
        var text = query?.Trim().TrimStart('#') ?? string.Empty;
        var pool = _allBugs.DistinctBy(row => row.Id).Where(row => row.Id != excludeId && DuplicateOriginalOf(row.Id) is null).ToList();
        if (text.Length == 0)
        {
            return Array.Empty<BugListItemViewModel>();
        }

        if (text.All(char.IsAsciiDigit))
        {
            var byNumber = pool.Where(row => row.Id.StartsWith(text, StringComparison.Ordinal)).OrderBy(row => row.Id.Length).Take(limit).ToList();

            // A number the board doesn't hold (a closed report, say) can still be named outright.
            if (text != excludeId && !byNumber.Any(row => row.Id == text))
            {
                byNumber.Insert(0, new BugListItemViewModel(ReportById(text) ?? new BugSummary { Id = text, Title = "Report #" + text + " (not on the board)" }));
            }

            return byNumber;
        }

        var terms = FuzzySearch.Terms(text);
        return pool
            .Select(row => (row, score: FuzzySearch.Score(row.Bug, terms, PostersOf(row.Id))))
            .Where(pair => pair.score is not null)
            .OrderByDescending(pair => pair.score)
            .Take(limit)
            .Select(pair => pair.row)
            .ToList();
    }

    // ---------------------------------------------------------------- marking

    /// <summary>The tracker's "Duplicate" tag, if its vocabulary has one in any group; null for none, the usual case.</summary>
    private string? DuplicateTagLabel() =>
        _tagIds.Keys.FirstOrDefault(label =>
            string.Equals(label.Trim(), Duplicates.TagName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(VirtualTags.WithoutCategory(label).Trim(), Duplicates.TagName, StringComparison.OrdinalIgnoreCase));

    /// <summary>A card for a report by number: its board card, the pane's, or a stand-in from what's known of it.</summary>
    private BugListItemViewModel? RowFor(string bugId) =>
        _allBugs.FirstOrDefault(row => row.Id == bugId)
        ?? (_detailItem?.Id == bugId ? _detailItem : null)
        ?? (ReportById(bugId) is { } bug ? new BugListItemViewModel(bug) : null);

    /// <summary>Why <paramref name="duplicateId"/> can't be marked as a duplicate of <paramref name="originalId"/>, or null when it can.</summary>
    public string? DescribeMarkProblem(string duplicateId, string originalId)
    {
        if (duplicateId == originalId)
        {
            return "A report can't duplicate itself.";
        }

        if (DuplicateOriginalOf(duplicateId) == originalId)
        {
            return $"#{duplicateId} is already marked as a duplicate of #{originalId}.";
        }

        if (DuplicateOriginalOf(originalId) == duplicateId)
        {
            return $"#{originalId} is marked as a duplicate of #{duplicateId}; take that mark off first.";
        }

        return null;
    }

    /// <summary>
    /// Marks <paramref name="duplicateId"/> as a duplicate of <paramref name="originalId"/>: one
    /// comment on the duplicate saying so and linking the original (and the tracker's Duplicate tag,
    /// if it has one). An original that is itself a duplicate passes the mark on to its own original,
    /// so every duplicate hangs off a report that isn't one.
    /// </summary>
    public async Task MarkDuplicateAsync(string duplicateId, string originalId)
    {
        duplicateId = duplicateId.Trim().TrimStart('#');
        originalId = originalId.Trim().TrimStart('#');
        if (DuplicateOriginalOf(originalId) is { } further && further != duplicateId)
        {
            originalId = further;
        }

        if (DescribeMarkProblem(duplicateId, originalId) is { } problem)
        {
            ErrorMessage = problem;
            return;
        }

        if (RowFor(duplicateId) is not { } item)
        {
            ErrorMessage = $"Couldn't mark #{duplicateId}: the report isn't loaded.";
            return;
        }

        var originalTitle = ReportById(originalId)?.Title;
        var tag = DuplicateTagLabel();
        var addTag = tag is not null && !(item.Bug.Tags ?? Array.Empty<BugTag>()).Any(existing => string.Equals(existing.Label.Trim(), tag, StringComparison.OrdinalIgnoreCase));
        var addIds = addTag && TagId(item, tag!) is { } tagId ? new[] { tagId } : Array.Empty<string>();
        var tags = addIds.Length > 0 ? (item.Bug.Tags ?? Array.Empty<BugTag>()).Append(new BugTag(tag!) { Id = addIds[0] }).ToList() : item.Bug.Tags;

        await ApplyEditAsync(
            item,
            async token =>
            {
                await _client.PostCommentWithTagsAsync(duplicateId, Duplicates.MarkerText(originalId, originalTitle), addIds, Array.Empty<string>(), token);
                _duplicateOf[duplicateId] = originalId; // the board redraw that follows folds it
            },
            item.Bug with { Tags = tags, NumPosts = item.Bug.NumPosts + 1 });
    }

    /// <summary>Takes the mark off: a "No longer a duplicate" comment, and the Duplicate tag off if it has one.</summary>
    public async Task UnmarkDuplicateAsync(BugListItemViewModel item)
    {
        if (DuplicateOriginalOf(item.Id) is not { } original)
        {
            return;
        }

        var tag = (item.Bug.Tags ?? Array.Empty<BugTag>()).FirstOrDefault(existing => string.Equals(existing.Label.Trim(), DuplicateTagLabel(), StringComparison.OrdinalIgnoreCase));
        var removeIds = tag is not null && TagId(item, tag.Label) is { } tagId ? new[] { tagId } : Array.Empty<string>();
        var tags = removeIds.Length > 0 ? item.Bug.Tags!.Where(existing => !ReferenceEquals(existing, tag)).ToList() : item.Bug.Tags;

        await ApplyEditAsync(
            item,
            async token =>
            {
                await _client.PostCommentWithTagsAsync(item.Id, Duplicates.UnmarkText(original), Array.Empty<string>(), removeIds, token);
                _duplicateOf.Remove(item.Id);
            },
            item.Bug with { Tags = tags, NumPosts = item.Bug.NumPosts + 1 });
    }

    /// <summary>A card dropped on another: asks before marking it as that one's duplicate.</summary>
    public void ConfirmMarkDuplicate(BugListItemViewModel duplicate, BugListItemViewModel original)
    {
        if (DescribeMarkProblem(duplicate.Id, original.Id) is { } problem)
        {
            ErrorMessage = problem;
            return;
        }

        Confirmation = new ConfirmationViewModel(
            $"Mark #{duplicate.Id} as a duplicate?",
            $"#{duplicate.Id} {duplicate.Title}\nwill be marked as a duplicate of\n#{original.Id} {original.Title}.\n\nA comment saying so is posted on #{duplicate.Id}. It leaves the board and is listed under #{original.Id}, and is offered for closing when #{original.Id} is closed.",
            "Mark as duplicate",
            () => MarkDuplicateAsync(duplicate.Id, original.Id));
    }

    /// <summary>What dropping one card on another would do, as the drag's caption; null when it can't.</summary>
    public string? DescribeDuplicateDrop(BugListItemViewModel dragged, BugListItemViewModel target) =>
        CanEdit && dragged.Id != target.Id && DescribeMarkProblem(dragged.Id, target.Id) is null
            ? $"Set as duplicate of #{target.Id}"
            : null;

    // ---------------------------------------------------------------- closing together

    /// <summary>
    /// Closing a report with open duplicates: asks whether to close them too, rather than closing
    /// straight away. Returns false when there's nothing to ask, and the close goes ahead as usual.
    /// </summary>
    private bool AskToCloseWithDuplicates(BugListItemViewModel item, string statusKey)
    {
        if (statusKey != "closed" || !CanEdit || OpenDuplicatesOf(item.Id) is not { Count: > 0 } duplicates)
        {
            return false;
        }

        var numbers = string.Join(", ", duplicates.Select(row => "#" + row.Id));
        Confirmation = new ConfirmationViewModel(
            $"Close #{item.Id} and its duplicates?",
            $"#{item.Id} has {(duplicates.Count == 1 ? "an open duplicate" : duplicates.Count + " open duplicates")}: {numbers}.\n\nClosing them too posts \"{Duplicates.ClosedWithText(item.Id)}\" on each.",
            duplicates.Count == 1 ? "Close both" : "Close all " + (duplicates.Count + 1),
            () => CloseWithDuplicatesAsync(item, duplicates),
            "Only #" + item.Id,
            () => ApplyEditAsync(item, token => _client.SetStatusAsync(item.Id, statusKey, token), item.Bug with { Status = statusKey }));
        return true;
    }

    /// <summary>Closes the original, then each duplicate with a comment; any that fail are named and stay on the board.</summary>
    public async Task CloseWithDuplicatesAsync(BugListItemViewModel original, IReadOnlyList<BugListItemViewModel> duplicates)
    {
        await ApplyEditAsync(original, token => _client.SetStatusAsync(original.Id, "closed", token), original.Bug with { Status = "closed" });
        if (!Format.IsClosed(original.Bug.Status))
        {
            return; // the original didn't close, and its error is showing; the duplicates wait for it
        }

        var failed = new List<string>();
        foreach (var duplicate in duplicates)
        {
            await ApplyEditAsync(
                duplicate,
                async token =>
                {
                    await _client.SetStatusAsync(duplicate.Id, "closed", token);
                    await _client.PostCommentAsync(duplicate.Id, Duplicates.ClosedWithText(original.Id), null, token);
                },
                duplicate.Bug with { Status = "closed", NumPosts = duplicate.Bug.NumPosts + 1 });

            if (!Format.IsClosed(duplicate.Bug.Status))
            {
                failed.Add("#" + duplicate.Id + (ErrorMessage.Length > 0 ? " (" + ErrorMessage + ")" : string.Empty));
            }
        }

        ErrorMessage = failed.Count == 0
            ? string.Empty
            : $"#{original.Id} is closed, but {string.Join(", ", failed)} {(failed.Count == 1 ? "isn't" : "aren't")}; {(failed.Count == 1 ? "it stays" : "they stay")} on the board.";
    }

    // ---------------------------------------------------------------- confirmation

    /// <summary>A question waiting on the window's confirm dialog; null when there's none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConfirmation))]
    private ConfirmationViewModel? _confirmation;

    public bool HasConfirmation => Confirmation is not null;

    [RelayCommand]
    private async Task ConfirmPrimaryAsync()
    {
        var question = Confirmation;
        Confirmation = null;
        if (question is not null)
        {
            await question.Primary();
        }
    }

    [RelayCommand]
    private async Task ConfirmSecondaryAsync()
    {
        var question = Confirmation;
        Confirmation = null;
        if (question?.Secondary is { } secondary)
        {
            await secondary();
        }
    }

    [RelayCommand]
    private void CancelConfirmation() => Confirmation = null;
}

/// <summary>A question for the window's confirm dialog: one or two ways to go ahead, and Cancel.</summary>
public sealed class ConfirmationViewModel
{
    public ConfirmationViewModel(string title, string message, string primaryLabel, Func<Task> primary, string? secondaryLabel = null, Func<Task>? secondary = null)
    {
        Title = title;
        Message = message;
        PrimaryLabel = primaryLabel;
        Primary = primary;
        SecondaryLabel = secondaryLabel ?? string.Empty;
        Secondary = secondary;
    }

    public string Title { get; }

    public string Message { get; }

    public string PrimaryLabel { get; }

    public Func<Task> Primary { get; }

    public string SecondaryLabel { get; }

    public Func<Task>? Secondary { get; }

    public bool HasSecondary => Secondary is not null;
}
