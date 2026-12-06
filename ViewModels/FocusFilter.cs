using BugManager.Models;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>What a <see cref="FocusFilter"/> asks of a report.</summary>
public enum FocusKind
{
    /// <summary>Carries the tag <see cref="FocusFilter.Value"/> (a full label, e.g. <c>Skill / Dodge</c>).</summary>
    Tag,

    /// <summary>Is in the status <see cref="FocusFilter.Value"/> (a lower-case key; empty for "no status").</summary>
    Status,

    /// <summary>Carries no tag from the category <see cref="FocusFilter.Value"/> — an Ungrouped column.</summary>
    NoTagInCategory,
}

/// <summary>
/// One column the user has focused on: "only the reports in this column", kept as a statement about
/// the reports rather than about the board, so it survives switching what the board is grouped by.
/// </summary>
/// <remarks>
/// Focus filters stack with each other and with the app filter and the text filter — a report is
/// shown only when every one of them holds. Each serialises to one short string (<c>tag:Skill / Dodge</c>,
/// <c>status:retest</c>, <c>notag:Skill</c>) so the set can be remembered between runs.
/// </remarks>
public sealed record FocusFilter(FocusKind Kind, string Value)
{
    public static FocusFilter ForTag(string label) => new(FocusKind.Tag, label.Trim());

    public static FocusFilter ForStatus(string? status) => new(FocusKind.Status, StatusKey(status));

    public static FocusFilter ForNoTagIn(string category) => new(FocusKind.NoTagInCategory, category.Trim());

    /// <summary>What the pill says.</summary>
    public string Label => Kind switch
    {
        FocusKind.Tag => Value,
        FocusKind.Status => "Status: " + Format.Status(Value),
        _ => "No " + Value + " tag",
    };

    public bool Matches(BugSummary bug) => Kind switch
    {
        FocusKind.Tag => bug.Tags?.Any(tag => string.Equals(tag.Label.Trim(), Value, StringComparison.OrdinalIgnoreCase)) ?? false,
        FocusKind.Status => string.Equals(StatusKey(bug.Status), Value, StringComparison.Ordinal),
        _ => !(bug.Tags?.Any(tag => string.Equals(MainViewModel.CategoryOf(tag.Label), Value, StringComparison.OrdinalIgnoreCase)) ?? false),
    };

    /// <summary>Same report set, whatever the spelling: tags and categories compare without case.</summary>
    public bool SameAs(FocusFilter other) =>
        Kind == other.Kind && string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

    public string Serialize() => Kind switch
    {
        FocusKind.Tag => "tag:" + Value,
        FocusKind.Status => "status:" + Value,
        _ => "notag:" + Value,
    };

    /// <summary>Reads <see cref="Serialize"/>'s form back; anything else is null, so a bad entry is just dropped.</summary>
    public static FocusFilter? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var colon = text.IndexOf(':');
        if (colon <= 0)
        {
            return null;
        }

        var value = text[(colon + 1)..];
        return text[..colon] switch
        {
            "tag" when value.Trim().Length > 0 => ForTag(value),
            "status" => ForStatus(value),
            "notag" when value.Trim().Length > 0 => ForNoTagIn(value),
            _ => null,
        };
    }

    /// <summary>Same normalisation as the status board's columns: trimmed, lower case, blank for none.</summary>
    internal static string StatusKey(string? status) => status?.Trim().ToLowerInvariant() ?? string.Empty;
}

/// <summary>One removable pill in the header's filter section.</summary>
public sealed class FilterPillViewModel
{
    public FilterPillViewModel(string label, string toolTip, Action remove)
    {
        Label = label;
        ToolTip = toolTip;
        RemoveCommand = new RelayCommand(remove);
    }

    public string Label { get; }

    public string ToolTip { get; }

    /// <summary>The pill's X.</summary>
    public IRelayCommand RemoveCommand { get; }

    public override string ToString() => Label;
}
