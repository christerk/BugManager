using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using BugManager.Models;

namespace BugManager.Services;

/// <summary>
/// The search box's matching: free text against a report's id, title, opening text and the names
/// of the people who posted in it, forgiving about case, accents, word breaks and small typos.
/// </summary>
/// <remarks>
/// <para>
/// The query is split into words and every word has to match somewhere (title, text or a poster's
/// name), in any order, so "iena reroll" finds the reports iena posted in that mention a reroll. A word matches, best first:
/// </para>
/// <list type="number">
/// <item>the start of a word in the report ("trick" → "Trickster"), or the report's id;</item>
/// <item>inside a word ("root" → "rotroot"), or across a word break ("reroll" → "Re-roll",
/// "takeroot" → "Take root") — three letters or more;</item>
/// <item>a word, or the start of one, with a typo or two ("trikster", "hypnotc") — one edit from five
/// letters, two from nine, never in the first letter; a swap of neighbours counts as one;</item>
/// <item>its letters in order with a few skipped ("trkstr" → "Trickster", "hypntc" → "Hypnotic"),
/// within one word and starting at its start, three letters or more.</item>
/// </list>
/// <para>
/// None of it reaches far. Typos are measured within one word, and the skipping kind stays inside one
/// word too, with at most <see cref="MaxGap"/> characters between two letters of the search word, so a
/// long report can't match by having the letters scattered across its paragraphs.
/// </para>
/// <para>
/// Words in the title count double and posters' names half again, so a report about the thing
/// outranks one that mentions it. Comment text isn't searched, only who wrote the comments.
/// </para>
/// </remarks>
public static class FuzzySearch
{
    private const double TitleWeight = 2.0;

    private const double AuthorWeight = 1.5;

    /// <summary>The most characters allowed between two consecutive letters of a search word.</summary>
    public const int MaxGap = 2;

    private static readonly ConditionalWeakTable<BugSummary, Document> Documents = new();

    private static readonly ConditionalWeakTable<IReadOnlyList<string>, Field> AuthorFields = new();

    /// <summary>The query's words, normalised; empty when there is nothing to search for.</summary>
    public static IReadOnlyList<string> Terms(string? query) => Words(query).Distinct().ToList();

    /// <summary>
    /// How well <paramref name="bug"/> matches every term, or null when one of them matches nowhere.
    /// Higher is better; with no terms everything matches with 0.
    /// </summary>
    /// <param name="authors">Names of the people who posted in the report, when known.</param>
    public static double? Score(BugSummary bug, IReadOnlyList<string> terms, IReadOnlyList<string>? authors = null)
    {
        if (terms.Count == 0)
        {
            return 0;
        }

        var document = Documents.GetValue(bug, Document.For);
        var posters = authors is { Count: > 0 } ? AuthorFields.GetValue(authors, names => Field.From(string.Join(" ", names))) : null;
        var total = 0.0;

        foreach (var term in terms)
        {
            var best = Math.Max(
                TitleWeight * MatchQuality(term, document.Title),
                MatchQuality(term, document.Text));

            if (posters is not null)
            {
                best = Math.Max(best, AuthorWeight * MatchQuality(term, posters));
            }

            if (term == document.Id)
            {
                best = Math.Max(best, TitleWeight);
            }

            if (best <= 0)
            {
                return null;
            }

            total += best;
        }

        return total;
    }

    /// <summary>Shorthand for one-off checks: does <paramref name="query"/> find <paramref name="bug"/>?</summary>
    public static bool Matches(BugSummary bug, string? query, IReadOnlyList<string>? authors = null) =>
        Score(bug, Terms(query), authors) is not null;

    /// <summary>1 for a word start, down to about 0.3 for a two-typo match, 0 for no match at all.</summary>
    private static double MatchQuality(string term, Field field)
    {
        var best = 0.0;

        foreach (var word in field.Words)
        {
            if (word.StartsWith(term, StringComparison.Ordinal))
            {
                return word.Length == term.Length ? 1.0 : 0.9;
            }

            if (term.Length >= 3 && word.Contains(term, StringComparison.Ordinal))
            {
                best = Math.Max(best, 0.7);
            }
        }

        if (best > 0)
        {
            return best;
        }

        // Across word breaks: "reroll" in "re roll", "takeroot" in "take root".
        if (term.Length >= 3 && field.Joined.Contains(term, StringComparison.Ordinal))
        {
            return 0.65;
        }

        var allowed = AllowedEdits(term.Length);
        var fewest = int.MaxValue;
        foreach (var word in allowed == 0 ? Array.Empty<string>() : field.Words)
        {
            // Too short to be the term or to start with it, or wrong from the first letter: a typo
            // there turns too many short words into each other ("dont" and "not").
            if (word.Length < term.Length - allowed || word[0] != term[0])
            {
                continue;
            }

            var whole = Distance(term, word, allowed);
            var start = word.Length > term.Length
                ? Math.Min(Distance(term, word[..term.Length], allowed),
                    Math.Min(Distance(term, word[..Math.Min(word.Length, term.Length + 1)], allowed),
                        Distance(term, word[..(term.Length - 1)], allowed)))
                : int.MaxValue;

            fewest = Math.Min(fewest, Math.Min(whole, start));
            if (fewest == 1 && allowed == 1)
            {
                break;
            }
        }

        if (fewest <= allowed)
        {
            return 0.6 - (0.15 * fewest);
        }

        return term.Length >= 3 && InOrderNearby(term, field.Spaced) ? 0.25 : 0;
    }

    /// <summary>
    /// Whether <paramref name="term"/>'s letters appear in <paramref name="text"/> in order inside one
    /// word, the first at the word's start and each next one within <see cref="MaxGap"/> characters of
    /// the last.
    /// </summary>
    /// <remarks>
    /// Tracks every position the match so far could end at, rather than taking the first letter that
    /// fits, which could strand a later letter that a later choice would have reached.
    /// </remarks>
    private static bool InOrderNearby(string term, string text)
    {
        var reach = new bool[text.Length];
        var any = false;
        for (var i = 0; i < text.Length; i++)
        {
            reach[i] = text[i] == term[0] && (i == 0 || text[i - 1] == ' ');
            any |= reach[i];
        }

        for (var k = 1; k < term.Length && any; k++)
        {
            var next = new bool[text.Length];
            any = false;
            var lastReached = -MaxGap - 2; // nothing reached yet: out of range of the first character

            for (var i = 0; i < text.Length; i++)
            {
                if (i > 0 && reach[i - 1])
                {
                    lastReached = i - 1;
                }

                if (text[i] == ' ')
                {
                    lastReached = -MaxGap - 2; // a match doesn't carry over into the next word
                    continue;
                }

                if (text[i] == term[k] && i - lastReached - 1 <= MaxGap)
                {
                    next[i] = true;
                    any = true;
                }
            }

            reach = next;
        }

        return any;
    }

    private static int AllowedEdits(int length) => length switch
    {
        < 5 => 0,
        < 9 => 1,
        _ => 2,
    };

    /// <summary>
    /// Optimal string alignment distance (Levenshtein plus swapping two neighbours), giving up early:
    /// anything over <paramref name="limit"/> comes back as <c>limit + 1</c>.
    /// </summary>
    private static int Distance(string a, string b, int limit)
    {
        if (Math.Abs(a.Length - b.Length) > limit)
        {
            return limit + 1;
        }

        var previous2 = new int[b.Length + 1];
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var rowBest = current[0];

            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                var value = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);

                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    value = Math.Min(value, previous2[j - 2] + 1);
                }

                current[j] = value;
                rowBest = Math.Min(rowBest, value);
            }

            if (rowBest > limit)
            {
                return limit + 1;
            }

            (previous2, previous, current) = (previous, current, previous2);
        }

        return Math.Min(previous[b.Length], limit + 1);
    }

    /// <summary>Lower-case letters and digits, accents dropped; everything else separates words.</summary>
    private static IEnumerable<string> Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        var builder = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
            else if (c == '\'' || c == '’')
            {
                // "don't" stays one word, so it can be typed as "dont".
            }
            else if (builder.Length > 0)
            {
                yield return builder.ToString();
                builder.Clear();
            }
        }

        if (builder.Length > 0)
        {
            yield return builder.ToString();
        }
    }

    /// <summary>One searchable part of a report, normalised once and kept with the report.</summary>
    /// <param name="Words">Its distinct words.</param>
    /// <param name="Joined">Every word run together, for searches typed without the breaks.</param>
    /// <param name="Spaced">Every word with one space between, for the in-order match.</param>
    private sealed record Field(string[] Words, string Joined, string Spaced)
    {
        public static Field From(string? text)
        {
            var words = FuzzySearch.Words(text).ToArray();
            return new Field(words.Distinct().ToArray(), string.Concat(words), string.Join(' ', words));
        }
    }

    private sealed record Document(string Id, Field Title, Field Text)
    {
        public static Document For(BugSummary bug) =>
            new(bug.Id.Trim(), Field.From(bug.Title), Field.From(BbCode.ToPlainText(bug.Text, int.MaxValue)));
    }
}
