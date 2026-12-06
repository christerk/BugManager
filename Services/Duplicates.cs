using System.Text.RegularExpressions;
using BugManager.Models;

namespace BugManager.Services;

/// <summary>
/// How a report is marked as a duplicate of another on FUMBBL, which has no such status: a comment on
/// the duplicate that starts "Duplicate of" and links to the original. The link makes the pair show
/// as linked reports on both sides, and the thread keeps a readable record of who marked it and when.
/// </summary>
/// <remarks>
/// The latest marker in a thread wins, and a later "No longer a duplicate" comment clears it, so a
/// report can be re-pointed or unmarked by posting again; nothing is ever edited.
/// </remarks>
public static class Duplicates
{
    /// <summary>The tag name a duplicate also gets, when the tracker's vocabulary has one by that name in any group.</summary>
    public const string TagName = "Duplicate";

    private const string MarkPrefix = "Duplicate of";
    private const string UnmarkPrefix = "No longer a duplicate";

    /// <summary>Opening BBCode tags ([b], [i]…) before the words, which a hand-written marker might use.</summary>
    private static readonly Regex LeadingTags = new(@"^(?:\s*\[[a-z]+(?:=[^\]]*)?\])*\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The original's number: a bug page address, or failing that "#1234".</summary>
    private static readonly Regex TargetPattern = new(@"bugs\?id/(\d+)|#(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The comment that marks a report as a duplicate of <paramref name="originalId"/>.</summary>
    public static string MarkerText(string originalId, string? originalTitle)
    {
        var title = string.IsNullOrWhiteSpace(originalTitle) ? string.Empty : " " + originalTitle.Trim().Replace("[", "(").Replace("]", ")");
        return $"{MarkPrefix} [url={FumbblBugClient.BugPageUrl(originalId)}]#{originalId}{title}[/url]";
    }

    /// <summary>The comment that takes the mark off again.</summary>
    public static string UnmarkText(string originalId) => $"{UnmarkPrefix} of #{originalId}.";

    /// <summary>The comment a duplicate gets when it's closed along with its original.</summary>
    public static string ClosedWithText(string originalId) => $"Closed together with #{originalId}, which this report duplicates.";

    /// <summary>
    /// The report <paramref name="bugId"/> is marked as a duplicate of, from its thread, or null for
    /// none: the latest marker, unless an unmark came after it. A marker pointing at the report
    /// itself is ignored.
    /// </summary>
    public static string? OriginalOf(string bugId, IEnumerable<BugComment> comments)
    {
        string? original = null;
        foreach (var comment in InOrder(comments))
        {
            switch (Parse(comment.Comment))
            {
                case (true, var id) when id is not null && id != bugId:
                    original = id;
                    break;
                case (false, _):
                    original = null;
                    break;
            }
        }

        return original;
    }

    /// <summary>
    /// What a comment says: (true, id) marks a duplicate of id, (false, _) unmarks, null says nothing
    /// about duplicates.
    /// </summary>
    public static (bool Marks, string? Id)? Parse(string? comment)
    {
        if (string.IsNullOrWhiteSpace(comment))
        {
            return null;
        }

        var text = LeadingTags.Replace(comment, string.Empty, 1);
        if (text.StartsWith(UnmarkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return (false, null);
        }

        if (!text.StartsWith(MarkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Only the first line names the original: a note can follow it.
        var firstLine = text.Split('\n', 2)[0];
        var match = TargetPattern.Match(firstLine);
        return match.Success ? (true, match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value) : null;
    }

    /// <summary>Oldest first by date, the API's order breaking ties; the API's order alone if any comment has no date.</summary>
    private static IEnumerable<BugComment> InOrder(IEnumerable<BugComment> comments)
    {
        var list = comments.ToList();
        return list.Any(comment => comment.Date is null)
            ? list
            : list.Select((comment, index) => (comment, index))
                .OrderBy(pair => pair.comment.Date)
                .ThenBy(pair => pair.index)
                .Select(pair => pair.comment);
    }
}
