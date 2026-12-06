using System.Collections.ObjectModel;
using BugManager.Models;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// Changes sent to FUMBBL from the pane and the board: status, tags, and cards dragged between
/// columns.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// Whether changes can be made: only signed in, since every write goes out as the account. The
    /// board's drag and drop and the pane's menus both check it.
    /// </summary>
    public bool CanEdit => Account.IsSignedIn;

    /// <summary>True while a change is on its way to FUMBBL; one at a time.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    private bool _isSaving;

    /// <summary>
    /// The open report's classification, one row per field: Status first, then App, then the other
    /// tag categories alphabetically. Categories hidden from Group by are left out unless the report
    /// has a tag in them, so the list stays as short as the picker.
    /// </summary>
    public ObservableCollection<DetailFieldViewModel> DetailFields { get; } = new();

    /// <summary>The open report, as the pane's menus act on it.</summary>
    public BugListItemViewModel? DetailItem => _detailItem;

    private void RebuildDetailFields()
    {
        DetailFields.Clear();
        if (_detailItem is not { } item)
        {
            return;
        }

        var bug = item.Bug;
        var status = FocusFilter.StatusKey(bug.Status);
        var statuses = FumbblBugClient.WritableStatuses
            .Select(key => new DetailOption(key, Format.Status(key), key == status))
            .ToList();

        if (status.Length > 0 && !FumbblBugClient.WritableStatuses.Contains(status))
        {
            statuses.Insert(0, new DetailOption(status, Format.Status(status), true)); // shown, not settable
        }

        DetailFields.Add(new DetailFieldViewModel("Status", null, statuses, CanEdit));

        var labels = bug.Tags?.Select(tag => tag.Label.Trim()).Where(label => label.Length > 0).ToList() ?? new List<string>();
        var categories = KnownTagNames()
            .Concat(labels)
            .Select(CategoryOf)
            .Where(category => category.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(category => !_hiddenCategories.Contains(category) || labels.Any(label => string.Equals(CategoryOf(label), category, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(category => IsAppCategory(category) ? 0 : 1)
            .ThenBy(category => category, StringComparer.OrdinalIgnoreCase);

        foreach (var category in categories)
        {
            var options = CategoryTagNames(category)
                .Concat(labels.Where(label => string.Equals(CategoryOf(label), category, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new DetailOption(name, WithoutCategory(name), labels.Contains(name, StringComparer.OrdinalIgnoreCase)))
                .ToList();

            DetailFields.Add(IsVirtualCategory(category)
                ? new DetailFieldViewModel(category, category, options, canEdit: false, VirtualRecipe(category))
                : new DetailFieldViewModel(category, category, options, CanEdit));
        }
    }

    /// <summary>Moves a report to another status (<c>setstatus</c>).</summary>
    public Task SetStatusAsync(BugListItemViewModel item, string status)
    {
        var key = FocusFilter.StatusKey(status);
        if (key == FocusFilter.StatusKey(item.Bug.Status) || AskToCloseWithDuplicates(item, key))
        {
            return Task.CompletedTask; // nothing to do, or a question first about the duplicates
        }

        return ApplyEditAsync(item, token => _client.SetStatusAsync(item.Id, key, token), item.Bug with { Status = key });
    }

    /// <summary>
    /// Makes <paramref name="tag"/> the report's only tag in <paramref name="category"/>, or with a null
    /// tag removes every tag it has there. This is the pane's menu: picking a value replaces the old
    /// one, the way moving a card from one column to another would.
    /// </summary>
    public Task SetCategoryTagAsync(BugListItemViewModel item, string category, string? tag)
    {
        if (IsVirtualCategory(category))
        {
            return Task.CompletedTask; // computed from other tags; change those instead
        }

        var current = TagsIn(item, category);
        var remove = current.Where(label => tag is null || !string.Equals(label, tag, StringComparison.OrdinalIgnoreCase)).ToList();
        var add = tag is not null && !current.Contains(tag, StringComparer.OrdinalIgnoreCase) ? new[] { tag } : Array.Empty<string>();

        return ChangeTagsAsync(item, add, remove);
    }

    /// <summary>
    /// What dropping <paramref name="item"/> from one column onto another would do, as the caption the
    /// drag shows — or null when it would do nothing or can't be done: not signed in, the same
    /// column, a column the card is already in, or a status the tracker won't set.
    /// </summary>
    public string? DescribeMove(BugListItemViewModel item, BugGroupViewModel from, BugGroupViewModel to)
    {
        if (!CanEdit || ReferenceEquals(from, to) || to.Bugs.Contains(item) || IsVirtualCategory(GroupCategory))
        {
            return null; // a virtual tag is computed, so its columns take no drops
        }

        if (IsStatusAxis)
        {
            return to.Key is { } status && FumbblBugClient.WritableStatuses.Contains(status) ? "Move to " + to.Title : null;
        }

        return (from.Key, to.Key) switch
        {
            (_, null) => "Remove " + (from.Key is null ? GroupCategory : WithoutCategory(from.Key!)),
            (null, _) => "Add " + to.Title,
            _ => "Move to " + to.Title,
        };
    }

    /// <summary>
    /// Drag and drop between columns. On the status board it sets the status. On a tag board the card
    /// leaves the column it was dragged from and joins the one it was dropped on; its other tags in
    /// the category stay. Dropping on Ungrouped removes every tag it has in the category.
    /// </summary>
    public Task MoveCardAsync(BugListItemViewModel item, BugGroupViewModel from, BugGroupViewModel to)
    {
        if (DescribeMove(item, from, to) is null)
        {
            return Task.CompletedTask;
        }

        if (IsStatusAxis)
        {
            return SetStatusAsync(item, to.Key!);
        }

        var category = GroupCategory!;
        var remove = to.Key is null ? TagsIn(item, category) : from.Key is null ? new List<string>() : new List<string> { from.Key };
        var add = to.Key is null ? Array.Empty<string>() : new[] { to.Key };

        return ChangeTagsAsync(item, add, remove);
    }

    private bool IsStatusAxis => string.Equals(GroupCategory, StatusAxis, StringComparison.OrdinalIgnoreCase);

    private static List<string> TagsIn(BugListItemViewModel item, string category) =>
        item.Bug.Tags?
            .Select(tag => tag.Label.Trim())
            .Where(label => string.Equals(CategoryOf(label), category, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<string>();

    private Task ChangeTagsAsync(BugListItemViewModel item, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove)
    {
        // Only real tags go to FUMBBL; a computed one follows from them.
        add = add.Where(label => !IsVirtualCategory(CategoryOf(label))).ToList();
        remove = remove.Where(label => !IsVirtualCategory(CategoryOf(label))).ToList();

        if (add.Count == 0 && remove.Count == 0)
        {
            return Task.CompletedTask;
        }

        var unknown = add.Concat(remove).Where(label => TagId(item, label) is null).ToList();
        if (unknown.Count > 0)
        {
            ErrorMessage = $"Couldn't change #{item.Id}: the tracker's id for {string.Join(", ", unknown)} isn't known. Reload and try again.";
            return Task.CompletedTask;
        }

        var addIds = add.Select(label => TagId(item, label)!).ToList();
        var removeIds = remove.Select(label => TagId(item, label)!).ToList();

        var tags = (item.Bug.Tags ?? Array.Empty<BugTag>())
            .Where(tag => !remove.Contains(tag.Label.Trim(), StringComparer.OrdinalIgnoreCase))
            .Concat(add.Select(label => new BugTag(label) { Id = TagId(item, label) }))
            .ToList();

        return ApplyEditAsync(item, token => _client.UpdateTagsAsync(item.Id, addIds, removeIds, token), item.Bug with { Tags = tags });
    }

    /// <summary>A tag's id: the report's own copy first, then the vocabulary.</summary>
    private string? TagId(BugListItemViewModel item, string label)
    {
        var own = item.Bug.Tags?.FirstOrDefault(tag => string.Equals(tag.Label.Trim(), label.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
        return !string.IsNullOrWhiteSpace(own) ? own : _tagIds.TryGetValue(label.Trim(), out var id) ? id : null;
    }

    /// <summary>
    /// Sends one change, and only once FUMBBL has accepted it shows it: the card's report is
    /// replaced, the board regrouped, and an open pane reloaded so the thread shows the tracker's
    /// note of the change. A refusal leaves everything as it was and says why in the error line.
    /// </summary>
    private async Task ApplyEditAsync(BugListItemViewModel item, Func<CancellationToken, Task> send, BugSummary updated)
    {
        if (!CanEdit)
        {
            ErrorMessage = "Sign in under Settings › Account to make changes.";
            return;
        }

        if (IsSaving)
        {
            return;
        }

        IsSaving = true;
        ErrorMessage = string.Empty;
        try
        {
            await send(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorMessage = $"Couldn't change #{item.Id}: {ex.Message}";
            return;
        }
        finally
        {
            IsSaving = false;
        }

        item.Bug = WithVirtualTags(updated);
        var open = ReferenceEquals(_detailItem, item);
        ApplyTagFilter(_detailItem?.Id);

        if (open && ReferenceEquals(_detailItem, item))
        {
            await LoadDetailAsync(item);
        }
    }
}
