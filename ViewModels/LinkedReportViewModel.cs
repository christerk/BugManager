using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>Which way a link between two reports was written, seen from the report in the pane.</summary>
public enum LinkDirection
{
    /// <summary>This report (its text or a comment on it) links to the other.</summary>
    Outgoing,

    /// <summary>The other report links to this one.</summary>
    Incoming,

    /// <summary>Each links to the other.</summary>
    Both,
}

/// <summary>One pill of the pane's "Linked reports"; clicking it opens that report, hovering tells more.</summary>
public sealed class LinkedReportViewModel
{
    public LinkedReportViewModel(string id, string? title, string? status, LinkDirection direction, Action<string> open, string? filed = null, string? tags = null)
    {
        Filed = filed ?? string.Empty;
        Tags = tags ?? string.Empty;
        Id = id;
        Title = string.IsNullOrWhiteSpace(title) ? "…" : title.Trim();
        Status = status ?? string.Empty;
        StatusLabel = string.IsNullOrWhiteSpace(status) ? string.Empty : Format.Status(status);
        Direction = direction;
        OpenCommand = new RelayCommand(() => open(id));
    }

    public string Id { get; }

    /// <summary>"#4530".</summary>
    public string Number => "#" + Id;

    /// <summary>The report's title; "…" while it is being looked up.</summary>
    public string Title { get; }

    /// <summary>The raw status, for the coloured dot.</summary>
    public string Status { get; }

    public string StatusLabel { get; }

    public LinkDirection Direction { get; }

    /// <summary>Which way the link goes, in words: "mentioned here", "mentions this report", "linked both ways".</summary>
    public string DirectionText => Direction switch
    {
        LinkDirection.Outgoing => "mentioned here",
        LinkDirection.Incoming => "mentions this report",
        _ => "linked both ways",
    };

    /// <summary>The secondary line: status and direction.</summary>
    public string Meta => StatusLabel.Length > 0 ? StatusLabel + "  ·  " + DirectionText : DirectionText;

    /// <summary>"2026-09-14", or empty when not known.</summary>
    public string Filed { get; }

    /// <summary>The report's tags, as the pane lists them, or empty.</summary>
    public string Tags { get; }

    /// <summary>The pill's arrow: pointing away for a link written here, back for one written there, both ways for both.</summary>
    public string DirectionGlyph => Direction switch
    {
        LinkDirection.Outgoing => "\uE72A",
        LinkDirection.Incoming => "\uE72B",
        _ => "\uE8AB",
    };

    /// <summary>Hovering a pill: the whole title, status, when it was filed, its tags, and which way the link goes.</summary>
    public string ToolTip
    {
        get
        {
            var lines = new List<string> { Number + "  " + Title };
            var facts = string.Join("  ·  ", new[] { StatusLabel, Filed.Length > 0 ? "filed " + Filed : string.Empty }.Where(part => part.Length > 0));
            if (facts.Length > 0)
            {
                lines.Add(facts);
            }

            if (Tags.Length > 0)
            {
                lines.Add(Tags);
            }

            lines.Add(Direction switch
            {
                LinkDirection.Outgoing => "This report links to it.",
                LinkDirection.Incoming => "It links to this report.",
                _ => "Each links to the other.",
            });
            lines.Add("Click to open it here.");
            return string.Join("\n", lines);
        }
    }

    public IRelayCommand OpenCommand { get; }

    public override string ToString() => Number + " " + Title + " (" + DirectionText + ")";
}
