using System.Collections.ObjectModel;
using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// The report pane: opening a card or a linked report, the Back trail, and loading a report's
/// details and thread.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// Opens a card: the pane slides in over the board's right side, and the board scrolls so the
    /// column the card came from stays in the strip that remains on the left.
    /// </summary>
    private void OpenCard(BugListItemViewModel card)
    {
        // A report picked off the board starts a fresh trail: Back is for links followed from it.
        ClearHistory();

        // Selection first, so the view is scrolling to this card's column by the time it sees the pane open.
        SelectedBug = card;
        IsDetailOpen = true;
    }

    /// <summary>
    /// Reports the pane showed before a link in the text was followed, most recent on top. Cleared
    /// when the pane shuts or a card is picked off the board.
    /// </summary>
    private readonly Stack<BugListItemViewModel> _history = new();

    /// <summary>
    /// A report opened from a link that the board doesn't hold (closed, typically, as search returns
    /// only open ones). Kept in the pane through redraws, which would otherwise swap it for a card
    /// that is on the board.
    /// </summary>
    private BugListItemViewModel? _offBoard;

    /// <summary>Whether the pane has a report to go back to.</summary>
    public bool CanGoBack => _history.Count > 0;

    /// <summary>"Back to #4490": the report Back returns to.</summary>
    public string BackLabel => _history.TryPeek(out var previous) ? "Back to #" + previous.Id : string.Empty;

    /// <summary>
    /// Opens a report by number in the pane: what a link to a bug page does. A report on the board
    /// opens as its card would. One that isn't — closed, or never loaded — is fetched first, and its
    /// title, status, tags and thread come from <c>details</c> and <c>comments</c> as for any other.
    /// The report that was open is remembered for <see cref="GoBackCommand"/>.
    /// </summary>
    public async Task OpenBugAsync(string bugId)
    {
        bugId = bugId.Trim();
        if (bugId.Length == 0)
        {
            return;
        }

        var current = IsDetailOpen ? _detailItem : null;
        if (current is not null && string.Equals(current.Id, bugId, StringComparison.Ordinal))
        {
            return; // a report linking to itself
        }

        var row = _allBugs.FirstOrDefault(candidate => string.Equals(candidate.Id, bugId, StringComparison.Ordinal));
        if (row is null)
        {
            try
            {
                var details = await _client.GetDetailsAsync(bugId);
                if (string.IsNullOrWhiteSpace(details.Title) && string.IsNullOrWhiteSpace(details.Status))
                {
                    ErrorMessage = $"Couldn't open #{bugId}: FUMBBL has no report by that number.";
                    return;
                }

                row = new BugListItemViewModel(WithVirtualTags(new BugSummary
                {
                    Id = bugId,
                    Title = details.Title,
                    Status = details.Status,
                    ReportDate = details.ReportDate,
                    Score = details.Score,
                    Tags = details.Tags,
                }));
                RememberReport(row.Bug);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ErrorMessage = $"Couldn't open #{bugId}: " + ex.Message;
                return;
            }

            _offBoard = row;
        }

        if (current is not null)
        {
            _history.Push(current);
            OnHistoryChanged();
        }

        SelectedBug = row;
        IsDetailOpen = true;
    }

    /// <summary>Back to the report the pane showed before the last link was followed.</summary>
    [RelayCommand]
    private void GoBack()
    {
        if (!_history.TryPop(out var previous))
        {
            return;
        }

        OnHistoryChanged();

        // The board may have been refreshed since: its card for that report is the one to show.
        var onBoard = _allBugs.FirstOrDefault(row => string.Equals(row.Id, previous.Id, StringComparison.Ordinal));
        if (onBoard is null)
        {
            _offBoard = previous;
        }

        SelectedBug = onBoard ?? previous;
        IsDetailOpen = true;
    }

    private void ClearHistory()
    {
        if (_history.Count > 0)
        {
            _history.Clear();
            OnHistoryChanged();
        }
    }

    private void OnHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(BackLabel));
    }

    /// <summary>Shuts the image viewer, leaving the report it came from open underneath.</summary>
    [RelayCommand]
    private void CloseImage() => ViewedImage = null;

    /// <summary>Shuts the pane. The board keeps its filter and its columns; only the selection goes.</summary>
    [RelayCommand]
    private void CloseDetail()
    {
        IsDetailOpen = false;
        SelectedBug = null;
    }

    /// <summary>However the pane shuts — its close button, Esc, a filter that empties the board — the back trail goes with it.</summary>
    partial void OnIsDetailOpenChanged(bool value)
    {
        if (!value)
        {
            _offBoard = null;
            ClearHistory();
        }
    }

    private async Task LoadDetailAsync(BugListItemViewModel? item)
    {
        // An enlarged image belongs to the report it came from; a different report (or none) shuts it.
        ViewedImage = null;

        _detailLoad?.Cancel();
        var cancellation = new CancellationTokenSource();
        _detailLoad = cancellation;

        if (item is null)
        {
            ClearDetail();
            return;
        }

        // Everything the list row already knows goes up straight away; the API calls only add
        // what the search response doesn't carry (reporter id, fully specified tags).
        Show(item);

        IsDetailBusy = true;
        Comments.Clear();
        DetailImages.Clear();

        try
        {
            var detailsTask = _client.GetDetailsAsync(item.Id, cancellation.Token);
            var commentsTask = _client.GetCommentsAsync(item.Id, cancellation.Token);

            await Task.WhenAll(detailsTask, commentsTask);

            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            var details = detailsTask.Result;
            var comments = commentsTask.Result;

            DetailStatus = details.Status ?? item.Status;
            DetailStatusLabel = Format.Status(DetailStatus);
            DetailTagsText = Format.Tags(details.Tags?.Count > 0 ? details.Tags : item.Bug.Tags);

            // Details spell each tag with its id, which search doesn't; the write endpoint needs them.
            foreach (var tag in details.Tags ?? Array.Empty<BugTag>())
            {
                if (!string.IsNullOrWhiteSpace(tag.Id) && tag.Label.Trim().Length > 0)
                {
                    _tagIds.TryAdd(tag.Label.Trim(), tag.Id.Trim());
                }
            }

            // The thread opens with the report itself, which search also carries as the row's text.
            // Shown both ways it read twice, so when the two are the same report the opening comment
            // becomes the written report — its own copy, which keeps the line breaks and markup that
            // search's flattened one lost — and leaves the thread, taking its attachments with it.
            // The thread is in hand anyway: it is the freshest word on who posted here.
            RememberPosters(item.Bug, comments);

            var opening = OpeningComment(comments, item.Bug.Text);
            DetailBody = opening?.Comment?.Trim() ?? item.Bug.Text?.Trim() ?? string.Empty;

            foreach (var imageId in opening?.Images ?? Array.Empty<int>())
            {
                DetailImages.Add(new BugImageViewModel(imageId, image => ViewedImage = image));
            }

            var reporter = comments.FirstOrDefault()?.Author;
            DetailReporter = !string.IsNullOrWhiteSpace(reporter)
                ? "reported by " + reporter
                : details.Author is { Length: > 0 } id
                    ? "reporter id " + id
                    : string.Empty;

            // Entries with nothing in them at all are left out: they would only show a name and a date.
            foreach (var comment in comments.Where(comment => !ReferenceEquals(comment, opening) && !BugCommentViewModel.IsEmpty(comment)))
            {
                Comments.Add(new BugCommentViewModel(item.Id, comment, Comments.Count == 0, image => ViewedImage = image, Translator));
            }

            // Tag-change lines are part of the thread but not of the conversation, so they don't count.
            SetDetailCounts(_detailFiled, Format.Posts(Comments.Count(comment => !comment.IsNote)));
        }
        catch (OperationCanceledException)
        {
            // A newer selection won; nothing to report.
        }
        catch (Exception ex)
        {
            // Fire-and-forget: anything not caught here vanishes with the task, leaving the pane
            // with no error and no thread.
            if (!cancellation.IsCancellationRequested)
            {
                ErrorMessage = ex is FumbblApiException ? ex.Message : "Couldn't load the report: " + ex.Message;
            }
        }
        finally
        {
            // Only the load that is still current may clear the UI state; a superseded one leaves it
            // to whoever replaced it. Releasing the field here is what keeps the next selection from
            // cancelling a source nobody is using any more.
            if (ReferenceEquals(_detailLoad, cancellation))
            {
                _detailLoad = null;
                IsDetailBusy = false;
            }
        }
    }

    /// <summary>
    /// The comment that is the report itself, or null when the thread doesn't start with it. That is
    /// the first comment with any text (system notes have none), provided it says what search's copy
    /// of the report says — compared as plain text, because search flattens line breaks and strips
    /// the BBCode. With no search text at all, the first comment is the only report there is.
    /// </summary>
    internal static BugComment? OpeningComment(IReadOnlyList<BugComment> comments, string? reportText)
    {
        var first = comments.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Comment));
        if (first is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(reportText))
        {
            return first;
        }

        // The opening words, not the whole text: the two copies can drift apart further in (an edit,
        // a trailing link), but a reply never starts with the report's own first sentence.
        var comment = BbCode.ToPlainText(first.Comment, int.MaxValue);
        var report = BbCode.ToPlainText(reportText, int.MaxValue);
        var length = Math.Min(OpeningMatchLength, Math.Min(comment.Length, report.Length));

        return length > 0 && string.CompareOrdinal(comment, 0, report, 0, length) == 0 && (length == OpeningMatchLength || comment.Length == report.Length)
            ? first
            : null;
    }

    /// <summary>How much of the start of two texts must agree for them to be the same report.</summary>
    private const int OpeningMatchLength = 80;

    private void Show(BugListItemViewModel item)
    {
        var bug = item.Bug;
        _detailItem = item;
        SwitchDraft(bug.Id);
        RebuildDetailFields();

        HasDetail = true;
        DetailId = "#" + bug.Id;
        DetailBugId = bug.Id;
        DetailTitle = item.Title;
        DetailStatus = item.Status;
        DetailStatusLabel = item.StatusLabel;
        DetailTagsText = item.TagsText;
        DetailBody = bug.Text ?? string.Empty;
        DetailWebUrl = item.WebUrl;

        // The reply count waits for the thread: the row's count includes the report itself.
        SetDetailCounts(Format.Date(bug.ReportDate) is { Length: > 0 } date ? "filed " + date : string.Empty, string.Empty);
        DetailReporter = string.Empty;
        RefreshLinkedReports();
    }

    private void ClearDetail()
    {
        _detailItem = null;
        SwitchDraft(null);
        DetailFields.Clear();
        HasDetail = false;
        DetailId = string.Empty;
        DetailBugId = string.Empty;
        DetailTitle = string.Empty;
        DetailStatus = string.Empty;
        DetailStatusLabel = string.Empty;
        DetailTagsText = string.Empty;
        SetDetailCounts(string.Empty, string.Empty);
        DetailReporter = string.Empty;
        DetailBody = string.Empty;
        DetailWebUrl = string.Empty;
        IsDetailBusy = false;
        Comments.Clear();
        DetailImages.Clear();
        RefreshLinkedReports();
    }
}
