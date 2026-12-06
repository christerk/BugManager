using System.Text.Json.Serialization;
using BugManager.Models;

namespace BugManager.Services;

/// <summary>
/// A tag the app works out for itself from two of a report's real tag categories, such as a
/// Priority read off a table of Complexity against Severity. It never goes to FUMBBL: it exists only
/// on the board, in the filters and in the pane, and changes as soon as either input tag does.
/// </summary>
/// <remarks>
/// The table is keyed by the input tags' values without their category (<c>Low</c>, not
/// <c>Complexity / Low</c>), and <see cref="NoTag"/> stands for a report with no tag in that category.
/// A cell left empty, or naming a value that is no longer in <see cref="Values"/>, gives no tag.
/// </remarks>
public sealed record VirtualTagDefinition
{
    /// <summary>How the table spells "this report has no tag in the category".</summary>
    public const string NoTag = "*none*";

    /// <summary>The category the computed tags go in: <c>Priority</c> gives <c>Priority / High</c>.</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>The values a report can get, in the order the board's columns take.</summary>
    [JsonPropertyName("values")]
    public IReadOnlyList<string> Values { get; init; } = Array.Empty<string>();

    /// <summary>The real category down the table's side.</summary>
    [JsonPropertyName("rows")]
    public string RowCategory { get; init; } = string.Empty;

    /// <summary>The real category across the table's top.</summary>
    [JsonPropertyName("columns")]
    public string ColumnCategory { get; init; } = string.Empty;

    /// <summary>Row value → column value → the computed value.</summary>
    [JsonPropertyName("cells")]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Cells { get; init; } =
        new Dictionary<string, IReadOnlyDictionary<string, string>>();

    /// <summary>Every tag this can produce, as full labels, in value order.</summary>
    public IEnumerable<string> Labels => Values.Select(value => Name.Trim() + " / " + value.Trim());

    /// <summary>The cell for a pair of input values, or empty.</summary>
    public string Cell(string row, string column) =>
        Cells.TryGetValue(row, out var across) && across.TryGetValue(column, out var value) ? value : string.Empty;

    /// <summary>
    /// The value a report with these (real) tags gets, or null for none. With two tags in an input
    /// category the first one counts.
    /// </summary>
    public string? Evaluate(IReadOnlyList<BugTag>? tags)
    {
        var value = Cell(ValueIn(tags, RowCategory), ValueIn(tags, ColumnCategory)).Trim();
        return value.Length > 0 && Values.Any(known => string.Equals(known.Trim(), value, StringComparison.OrdinalIgnoreCase))
            ? Values.First(known => string.Equals(known.Trim(), value, StringComparison.OrdinalIgnoreCase)).Trim()
            : null;
    }

    private static string ValueIn(IReadOnlyList<BugTag>? tags, string category)
    {
        var tag = tags?.FirstOrDefault(tag => !tag.IsVirtual && string.Equals(VirtualTags.CategoryOf(tag.Label), category.Trim(), StringComparison.OrdinalIgnoreCase));
        return tag is null ? NoTag : VirtualTags.WithoutCategory(tag.Label);
    }
}

/// <summary>Applies a set of <see cref="VirtualTagDefinition"/>s to reports.</summary>
public static class VirtualTags
{
    /// <summary>
    /// <paramref name="bug"/> with its virtual tags worked out afresh: any it carried before are
    /// dropped and the definitions' results appended after the real ones. Real tags are untouched.
    /// </summary>
    public static BugSummary Apply(BugSummary bug, IReadOnlyList<VirtualTagDefinition> definitions)
    {
        var real = bug.Tags?.Where(tag => !tag.IsVirtual).ToList() ?? new List<BugTag>();
        var hadVirtual = bug.Tags is { } old && old.Count != real.Count;
        if (definitions.Count == 0 && !hadVirtual)
        {
            return bug;
        }

        var tags = new List<BugTag>(real);
        foreach (var definition in definitions)
        {
            if (definition.Evaluate(real) is { } value)
            {
                tags.Add(new BugTag(definition.Name.Trim() + " / " + value) { IsVirtual = true });
            }
        }

        return bug with { Tags = tags };
    }

    /// <summary>How far up a scale a word sits, for <see cref="OrderByLevel"/>.</summary>
    private static readonly Dictionary<string, int> Levels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["trivial"] = 0, ["very low"] = 1, ["lowest"] = 1, ["low"] = 2, ["minor"] = 3,
        ["medium"] = 4, ["moderate"] = 4, ["normal"] = 4, ["average"] = 4,
        ["high"] = 6, ["major"] = 7, ["very high"] = 8, ["highest"] = 8, ["severe"] = 8,
        ["critical"] = 9, ["blocker"] = 10,
    };

    /// <summary>
    /// Values that read as levels (Low, Medium, High, Very High, Critical…) put in level order, which
    /// the tracker's alphabetical vocabulary doesn't give; any others keep their order after them.
    /// With fewer than two level words the order is left alone.
    /// </summary>
    public static IReadOnlyList<string> OrderByLevel(IEnumerable<string> values)
    {
        var list = values.ToList();
        if (list.Count(value => Levels.ContainsKey(value.Trim())) < 2)
        {
            return list;
        }

        return list
            .Select((value, index) => (value, index, level: Levels.TryGetValue(value.Trim(), out var level) ? level : int.MaxValue))
            .OrderBy(item => item.level)
            .ThenBy(item => item.index)
            .Select(item => item.value)
            .ToList();
    }

    /// <summary>Same rule as the board's: <c>Severity / High</c> is in <c>Severity</c>.</summary>
    public static string CategoryOf(string label)
    {
        var separator = label.IndexOf(" / ", StringComparison.Ordinal);
        return separator > 0 ? label[..separator].Trim() : label.Trim();
    }

    public static string WithoutCategory(string label)
    {
        var separator = label.IndexOf(" / ", StringComparison.Ordinal);
        return separator > 0 ? label[(separator + 3)..].Trim() : label.Trim();
    }
}
