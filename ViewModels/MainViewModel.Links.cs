using System.Collections.ObjectModel;
using BugManager.Models;
using BugManager.Services;

namespace BugManager.ViewModels;

/// <summary>
/// Links between reports: a report whose text, or a comment on it, links to another report's page.
/// </summary>
/// <remarks>
/// <para>
/// Kept in memory only, rebuilt from what the app reads anyway: each report's text from search, and
/// each thread as the background reading of who posted where (or opening the report) brings it in.
/// Only the direction a link was written in is stored; both sides are worked out when asked, so a
/// link written on either report shows on both, and a thread that loses a link loses it on both.
/// </para>
/// <para>
/// A linked report that isn't on the board — closed, usually — has its title and status fetched
/// once, when a pane first needs them.
/// </para>
/// </remarks>
public sealed partial class MainViewModel
{
    /// <summary>Reports each report's own text links to, from search; replaced by every search.</summary>
    private readonly Dictionary<string, IReadOnlySet<string>> _textLinks = new(StringComparer.Ordinal);

    /// <summary>Title and status of linked reports not on the board, looked up once; null for one that couldn't be.</summary>
    private readonly Dictionary<string, BugSummary?> _knownReports = new(StringComparer.Ordinal);

    /// <summary>Lookups in flight, so a report isn't asked for twice.</summary>
    private readonly HashSet<string> _lookingUp = new(StringComparer.Ordinal);

    /// <summary>The pane's "Linked reports": everything the open report links to or is linked from.</summary>
    public ObservableCollection<LinkedReportViewModel> LinkedReports { get; } = new();

    public bool HasLinkedReports => LinkedReports.Count > 0;

    /// <summary>"Linked reports (2)".</summary>
    public string LinkedReportsHeader => "Linked reports (" + LinkedReports.Count + ")";

    /// <summary>The latest lookup of linked reports' titles, for the checks to wait on.</summary>
    public Task LinkLookups { get; private set; } = Task.CompletedTask;

    /// <summary>The reports <paramref name="bugId"/> itself links to, in its text or its thread.</summary>
    public IReadOnlySet<string> OutgoingLinks(string bugId)
    {
        var links = new HashSet<string>(StringComparer.Ordinal);
        if (_textLinks.TryGetValue(bugId, out var text))
        {
            links.UnionWith(text);
        }

        if (_posters.TryGetValue(bugId, out var thread))
        {
            links.UnionWith(thread.Links);
        }

        links.Remove(bugId);
        return links;
    }

    /// <summary>Every report linked with <paramref name="bugId"/>, either way, by number.</summary>
    public IReadOnlyList<(string Id, LinkDirection Direction)> LinksOf(string bugId)
    {
        var outgoing = OutgoingLinks(bugId);
        var incoming = _textLinks.Keys.Concat(_posters.Keys)
            .Distinct(StringComparer.Ordinal)
            .Where(other => other != bugId && OutgoingLinks(other).Contains(bugId))
            .ToHashSet(StringComparer.Ordinal);

        return outgoing.Union(incoming)
            .OrderBy(id => int.TryParse(id, out var number) ? number : int.MaxValue)
            .ThenBy(id => id, StringComparer.Ordinal)
            .Select(id => (id, outgoing.Contains(id) && incoming.Contains(id) ? LinkDirection.Both
                : outgoing.Contains(id) ? LinkDirection.Outgoing
                : LinkDirection.Incoming))
            .ToList();
    }

    /// <summary>The links in every report's own text, after a search brought the list in.</summary>
    private void RebuildTextLinks()
    {
        _textLinks.Clear();
        foreach (var row in _allBugs)
        {
            var links = BbCode.BugIds(row.Bug.Text);
            if (links.Count > 0)
            {
                _textLinks[row.Id] = links;
            }
        }

        RefreshLinkedReports();
    }

    /// <summary>
    /// A thread's links changed from <paramref name="before"/> to <paramref name="after"/>: redraw the
    /// pane's list if the open report is on either end of one of them, and only then — the background
    /// reading reports dozens of threads.
    /// </summary>
    private void OnThreadLinksChanged(string bugId, IReadOnlySet<string> before, IReadOnlySet<string> after)
    {
        if (_detailItem is { } open && (open.Id == bugId || before.Contains(open.Id) || after.Contains(open.Id)))
        {
            RefreshLinkedReports();
        }
    }

    /// <summary>Rebuilds the pane's list for the open report, and looks up any linked report the board doesn't hold.</summary>
    private void RefreshLinkedReports()
    {
        LinkedReports.Clear();

        if (_detailItem is { } open)
        {
            var missing = new List<string>();
            foreach (var (id, direction) in LinksOf(open.Id))
            {
                var bug = ReportById(id);
                if (bug is null && !_knownReports.ContainsKey(id))
                {
                    missing.Add(id);
                }

                LinkedReports.Add(new LinkedReportViewModel(id, bug?.Title, bug?.Status, direction, OpenLinkedReport, Format.Date(bug?.ReportDate), bug?.Tags is { Count: > 0 } tags ? Format.Tags(tags) : null));
            }

            if (missing.Count > 0)
            {
                LinkLookups = LookUpReportsAsync(missing);
            }
        }

        OnPropertyChanged(nameof(HasLinkedReports));
        OnPropertyChanged(nameof(LinkedReportsHeader));
        RefreshDuplicatePane();
    }

    /// <summary>What the app knows about a report: its card if it's on the board, else a lookup.</summary>
    private BugSummary? ReportById(string id) =>
        _allBugs.FirstOrDefault(row => row.Id == id)?.Bug
        ?? (_knownReports.TryGetValue(id, out var known) ? known : null);

    private async Task LookUpReportsAsync(IReadOnlyList<string> ids)
    {
        var wanted = ids.Where(id => _lookingUp.Add(id)).ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        foreach (var id in wanted)
        {
            try
            {
                var details = await _client.GetDetailsAsync(id);
                _knownReports[id] = string.IsNullOrWhiteSpace(details.Title) && string.IsNullOrWhiteSpace(details.Status)
                    ? null
                    : new BugSummary { Id = id, Title = details.Title, Status = details.Status, ReportDate = details.ReportDate, Score = details.Score, Tags = details.Tags };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _knownReports[id] = null; // the row keeps its number, and isn't asked about again
            }
            finally
            {
                _lookingUp.Remove(id);
            }
        }

        RefreshLinkedReports();
    }

    /// <summary>A row in the list was clicked: open that report, with Back to return.</summary>
    private void OpenLinkedReport(string id) => _ = OpenBugAsync(id);

    /// <summary>Remembers a report fetched by number, so its row in a linked list needn't ask again.</summary>
    private void RememberReport(BugSummary bug) => _knownReports[bug.Id] = bug;
}
