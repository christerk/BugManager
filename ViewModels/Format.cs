using System.Globalization;
using BugManager.Models;

namespace BugManager.ViewModels;

/// <summary>
/// Text formatting shared by the view models. Kept out of the XAML so the same wording is used in
/// the list and the detail pane, and so it can be checked without a XAML runtime.
/// </summary>
public static class Format
{
    /// <summary>"2026-09-14", or empty when the date is missing.</summary>
    public static string Date(DateTime? when) =>
        when?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>"2026-09-14 16:08", or empty when the date is missing.</summary>
    public static string DateTime(DateTime? when) =>
        when?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>Signed score: "+3", "0", "-1".</summary>
    public static string Score(int score) =>
        score > 0 ? "+" + score.ToString(CultureInfo.InvariantCulture) : score.ToString(CultureInfo.InvariantCulture);

    /// <summary>"6 comments", "1 comment", "no comments".</summary>
    public static string Posts(int count) => count switch
    {
        <= 0 => "no comments",
        1 => "1 comment",
        _ => count.ToString(CultureInfo.InvariantCulture) + " comments",
    };

    /// <summary>
    /// Friendlier spelling of the tracker's status values. Anything unknown keeps the raw value
    /// with a capital first letter, so a new status still reads sensibly.
    /// </summary>
    public static string Status(string? status)
    {
        var key = status?.Trim().ToLowerInvariant() ?? string.Empty;

        return key switch
        {
            "" => "unknown",
            "needinfo" => "Needs info",
            "new" => "New",
            "open" => "Open",
            "unconfirmed" => "Unconfirmed",
            "accepted" => "Accepted",
            "assessed" => "Assessed",
            "retest" => "Retest",
            "fixing" => "Fixing",
            "inprogress" => "In progress",
            "closed" => "Closed",
            "resolved" => "Resolved",
            "verified" => "Verified",
            "fixed" => "Fixed",
            "invalid" => "Invalid",
            "wontfix" => "Won't fix",

            // Blank input is handled above, so this arm always has a first character.
            var other => char.ToUpper(other[0], CultureInfo.InvariantCulture) + other[1..],
        };
    }

    /// <summary>Whether a status means the report is done with: closed, or one of the closed-like states the tracker may use.</summary>
    public static bool IsClosed(string? status) =>
        status?.Trim().ToLowerInvariant() is "closed" or "resolved" or "verified" or "fixed" or "invalid" or "wontfix" or "duplicated" or "duplicate";

    /// <summary>Tag labels joined with a middot, or a hint that nothing is tagged yet.</summary>
    public static string Tags(IReadOnlyList<BugTag>? tags)
    {
        // Filter first: a list of only blank labels is still "no tags", not an empty line.
        var labels = tags?.Select(tag => tag.Label.Trim()).Where(label => label.Length > 0).ToList();
        return labels is { Count: > 0 } ? string.Join("  ·  ", labels) : "no tags";
    }

    /// <summary>Collapse a report title that the reporter left blank.</summary>
    public static string Title(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "(no title)" : title.Trim();
}
