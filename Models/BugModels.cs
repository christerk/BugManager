using System.Text.Json.Serialization;

namespace BugManager.Models;

/// <summary>
/// One tag attached to a bug report.
/// </summary>
/// <param name="Label">Human readable tag, e.g. <c>App / FFB</c>.</param>
/// <remarks>
/// The API returns tags as positional arrays rather than objects:
/// <c>["App / FFB", null]</c> in search results, and
/// <c>["App / FFB", null, "162"]</c> in <c>details</c> (where the third slot is the tag id).
/// <see cref="BugTagConverter"/> maps that shape onto this record.
/// </remarks>
[JsonConverter(typeof(BugTagConverter))]
public sealed record BugTag(string Label)
{
    /// <summary>Numeric tag id, only present in <c>details</c> responses.</summary>
    public string? Id { get; init; }

    /// <summary>
    /// True for a tag the app computed (<see cref="Services.VirtualTagDefinition"/>) rather than one
    /// FUMBBL holds: it is never written back, and never sent as an input to another virtual tag.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsVirtual { get; init; }

    public override string ToString() => Label;
}

/// <summary>
/// One entry in the tracker's tag vocabulary, as returned by <c>POST /api/bug/tags</c>. Flat and
/// ungrouped — roughly 110 names that carry their group in the label, such as <c>Action / Blitz</c>,
/// <c>Kickoff / Riot</c> or <c>App / FFB</c>.
/// </summary>
/// <remarks>
/// Unlike <see cref="BugTag"/>, which arrives attached to a report as a positional array, these come
/// back as ordinary objects with string ids.
/// </remarks>
public sealed record TagDefinition
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    public override string ToString() => Name;
}

/// <summary>
/// A bug report as returned by <c>POST /api/bug/search</c>.
/// </summary>
public sealed record BugSummary
{
    /// <summary>Bug id. The API sends ids as JSON strings.</summary>
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    /// <summary>Tracker/reference id, or null when the report has none.</summary>
    [JsonPropertyName("ref")]
    public string? Ref { get; init; }

    /// <summary>Workflow state, e.g. <c>needinfo</c>, <c>accepted</c>, <c>retest</c>, <c>closed</c>.</summary>
    [JsonPropertyName("status")]
    public string? Status { get; init; }

    /// <summary>When the report was filed. Null if the API sent an unrecognised format.</summary>
    [JsonPropertyName("reportDate")]
    [JsonConverter(typeof(FumbblDateTimeConverter))]
    public DateTime? ReportDate { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    /// <summary>Community score. The API sends it as a string ("0", "-1").</summary>
    [JsonPropertyName("score")]
    [JsonConverter(typeof(LenientIntConverter))]
    public int Score { get; init; }

    /// <summary>The opening report body. <c>details</c> does not carry this, so search stays the source.</summary>
    [JsonPropertyName("text")]
    public string? Text { get; init; }

    /// <summary>Total number of comments on the report.</summary>
    [JsonPropertyName("numPosts")]
    [JsonConverter(typeof(LenientIntConverter))]
    public int NumPosts { get; init; }

    /// <summary>Comments unseen by the calling coach (0 for anonymous calls).</summary>
    [JsonPropertyName("newPosts")]
    [JsonConverter(typeof(LenientIntConverter))]
    public int NewPosts { get; init; }

    /// <summary>Id of the most recent comment.</summary>
    [JsonPropertyName("lastPost")]
    [JsonConverter(typeof(LenientIntConverter))]
    public int LastPost { get; init; }

    /// <summary>
    /// Null when the API omits the key or sends null. A <c>null</c> entry inside the array is dropped
    /// here, so every consumer can read <see cref="BugTag.Label"/> without a null check.
    /// </summary>
    [JsonPropertyName("tags")]
    public IReadOnlyList<BugTag>? Tags { get => _tags; init => _tags = TagList.WithoutNulls(value); }

    private readonly IReadOnlyList<BugTag>? _tags;
}

/// <summary>
/// A bug report as returned by <c>POST /api/bug/details/{id}</c>. Carries the author id and
/// fully specified tags, but no report body — the body lives in the first comment.
/// </summary>
public sealed record BugDetails
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    /// <summary>Coach id of the reporter.</summary>
    [JsonPropertyName("author")]
    public string? Author { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("reportDate")]
    [JsonConverter(typeof(FumbblDateTimeConverter))]
    public DateTime? ReportDate { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("score")]
    [JsonConverter(typeof(LenientIntConverter))]
    public int Score { get; init; }

    [JsonPropertyName("tags")]
    public IReadOnlyList<BugTag>? Tags { get => _tags; init => _tags = TagList.WithoutNulls(value); }

    private readonly IReadOnlyList<BugTag>? _tags;
}

/// <summary>The API can send <c>null</c> inside a tag array; nothing downstream expects one.</summary>
internal static class TagList
{
    public static IReadOnlyList<BugTag>? WithoutNulls(IReadOnlyList<BugTag?>? tags)
    {
        if (tags is null)
        {
            return null;
        }

        return tags.All(tag => tag is not null) ? (IReadOnlyList<BugTag>)tags : tags.OfType<BugTag>().ToList();
    }
}

/// <summary>
/// One entry in a bug's comment thread, as returned by <c>POST /api/bug/comments/{id}</c>.
/// </summary>
public sealed record BugComment
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("date")]
    [JsonConverter(typeof(FumbblDateTimeConverter))]
    public DateTime? Date { get; init; }

    /// <summary>Coach name of the poster.</summary>
    [JsonPropertyName("author")]
    public string? Author { get; init; }

    /// <summary>Coach id of the poster.</summary>
    [JsonPropertyName("authorId")]
    public string? AuthorId { get; init; }

    /// <summary>Attached image ids. Rendered as links; FUMBBL needs no auth for these.</summary>
    [JsonPropertyName("images")]
    public IReadOnlyList<int>? Images { get; init; }

    /// <summary>Comment body in FUMBBL BBCode. Empty for note-only entries.</summary>
    [JsonPropertyName("comment")]
    public string? Comment { get; init; }

    /// <summary>System note ("Added tags: ...") instead of a real comment, otherwise null.</summary>
    [JsonPropertyName("note")]
    public string? Note { get; init; }
}
