using System.Text;
using System.Text.RegularExpressions;

namespace BugManager.Services;

/// <summary>A stretch of plain text, and the web address it spells when it is one.</summary>
public sealed record TextPiece(string Text, Uri? Link);

/// <summary>The kinds of node the BBCode parser can produce.</summary>
public enum BbNodeKind
{
    Root,
    Text,
    Bold,
    Italic,
    Underline,
    Strike,
    Link,
    Image,
    Quote,
    Code,
    Color,
    Size,
    List,
    ListItem,
    Center,
}

/// <summary>
/// One node of a parsed BBCode document. Deliberately independent of WinUI so the parser can be
/// unit tested without a XAML runtime; <see cref="BbCodeRenderer"/> turns these into inlines.
/// </summary>
public sealed class BbNode
{
    public BbNode(BbNodeKind kind)
    {
        Kind = kind;
    }

    public BbNodeKind Kind { get; }

    /// <summary>Text for <see cref="BbNodeKind.Text"/>, link target for links, image source for images, colour for colours, quote author for quotes.</summary>
    public string? Argument { get; set; }

    /// <summary>Font size multiplier for <see cref="BbNodeKind.Size"/>, otherwise null.</summary>
    public double? Scale { get; set; }

    public List<BbNode> Children { get; } = new();

    /// <summary>True for tags that want their own lines (quote, list, code, centre).</summary>
    public bool IsBlock => Kind is BbNodeKind.Quote or BbNodeKind.List or BbNodeKind.ListItem or BbNodeKind.Code or BbNodeKind.Center;
}

/// <summary>
/// Parser for the slice of BBCode that shows up in FUMBBL bug reports:
/// <c>b i u s url img quote code color size list center</c>.
/// </summary>
/// <remarks>
/// Two rules keep it safe on hostile or sloppy input. Anything it does not recognise stays as
/// literal text (so a coach writing "[shrug]" sees "[shrug]" rather than losing characters), and
/// unclosed tags are closed implicitly at the end of the input instead of throwing. Input longer
/// than <see cref="MaxInputLength"/> characters is truncated, and nesting deeper than
/// <see cref="MaxDepth"/> is flattened.
/// </remarks>
public static class BbCode
{
    private const int MaxInputLength = 200_000;
    private const int MaxDepth = 40;
    private const int MaxTagNameLength = 12;

    /// <summary>Tags whose body is raw text — nothing inside them is parsed as markup.</summary>
    private static readonly HashSet<string> RawTextTags = new(StringComparer.OrdinalIgnoreCase) { "img", "code", "pre" };

    /// <summary>Common HTML entities FUMBBL leaves in stored text.</summary>
    private static readonly (string Entity, string Text)[] Entities =
    {
        ("&nbsp;", " "),
        ("&quot;", "\""),
        ("&#039;", "'"),
        ("&apos;", "'"),
        ("&lt;", "<"),
        ("&gt;", ">"),
        ("&amp;", "&"),
    };

    /// <summary>Parse BBCode into nodes. Never throws; null or empty input yields no nodes.</summary>
    public static IReadOnlyList<BbNode> Parse(string? bbcode)
    {
        var parser = new Parser(bbcode);
        parser.Run();
        return parser.Root.Children;
    }

    /// <summary>
    /// Splits plain text around the web addresses written in it, so they can be made links: anything
    /// starting <c>http://</c>, <c>https://</c> or <c>www.</c> up to the next space, bracket or quote.
    /// Punctuation the sentence put after the address stays text: a trailing full stop or comma, and
    /// a closing bracket the address didn't open ("(see https://fumbbl.com/t/1263191)," keeps the
    /// "),"). A <c>www.</c> address is linked as https.
    /// </summary>
    public static IReadOnlyList<TextPiece> FindLinks(string? text)
    {
        var pieces = new List<TextPiece>();
        if (string.IsNullOrEmpty(text))
        {
            return pieces;
        }

        var start = 0;
        foreach (Match match in AddressPattern.Matches(text))
        {
            var address = TrimTrailing(match.Value);
            var target = address.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + address : address;

            // Too short to go anywhere ("https://"), or not an address after all: leave it as text.
            if (address.Length < 8 || !Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            {
                continue;
            }

            if (match.Index > start)
            {
                pieces.Add(new TextPiece(text[start..match.Index], null));
            }

            pieces.Add(new TextPiece(address, uri));
            start = match.Index + address.Length;
        }

        if (start < text.Length)
        {
            pieces.Add(new TextPiece(text[start..], null));
        }

        return pieces;
    }

    /// <summary>
    /// Every FUMBBL bug report <paramref name="bbcode"/> links to: addresses written as text and
    /// <c>[url]</c> tags alike, including relative ones (<c>[url=/p/bugs?id/4530]</c>).
    /// </summary>
    public static IReadOnlySet<string> BugIds(string? bbcode)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(bbcode))
        {
            return ids;
        }

        void Visit(BbNode node)
        {
            if (node.Kind == BbNodeKind.Text)
            {
                foreach (var piece in FindLinks(node.Argument))
                {
                    if (FumbblBugClient.BugIdFromUrl(piece.Link) is { } id)
                    {
                        ids.Add(id);
                    }
                }
            }
            else if (node.Kind == BbNodeKind.Link && node.Argument?.Trim() is { Length: > 0 } target)
            {
                var address = target.StartsWith('/') ? "https://fumbbl.com" + target : target;
                if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && FumbblBugClient.BugIdFromUrl(uri) is { } id)
                {
                    ids.Add(id);
                }
            }

            // A [url] without an argument keeps its address as its text, which the Text case reads.
            foreach (var child in node.Children)
            {
                Visit(child);
            }
        }

        foreach (var node in Parse(bbcode))
        {
            Visit(node);
        }

        return ids;
    }

    private static readonly Regex AddressPattern = new(
        @"(?<![\w@/])(?:https?://|www\.)[^\s<>\[\]""'`]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string TrimTrailing(string address)
    {
        while (address.Length > 0)
        {
            var last = address[^1];
            if (".,;:!?*".Contains(last))
            {
                address = address[..^1];
            }
            else if (last == ')' && address.Count(c => c == ')') > address.Count(c => c == '('))
            {
                address = address[..^1];
            }
            else
            {
                break;
            }
        }

        return address;
    }

    /// <summary>
    /// Flatten BBCode to a single line of plain text — used for list previews where markup would
    /// just be noise.
    /// </summary>
    public static string ToPlainText(string? bbcode, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(bbcode))
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var node in Parse(bbcode))
        {
            AppendPlain(node, builder);
        }

        var text = builder.ToString();
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal)
                   .Replace('\r', '\n')
                   .Replace('\t', ' ');

        // Collapse runs of whitespace, including the newlines block tags introduce.
        var collapsed = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = true;
                continue;
            }

            if (collapsed.Length > 0 && pendingSpace)
            {
                collapsed.Append(' ');
            }

            pendingSpace = false;
            collapsed.Append(c);
        }

        var flat = collapsed.ToString();
        return flat.Length <= maxLength ? flat : flat[..maxLength].TrimEnd() + "…";
    }

    private static void AppendPlain(BbNode node, StringBuilder builder)
    {
        switch (node.Kind)
        {
            case BbNodeKind.Text:
                builder.Append(node.Argument);
                break;
            case BbNodeKind.Image:
                builder.Append(" [image] ");
                break;
            case BbNodeKind.ListItem:
                builder.Append(" • ");
                foreach (var child in node.Children)
                {
                    AppendPlain(child, builder);
                }

                break;
            case BbNodeKind.Quote or BbNodeKind.List or BbNodeKind.Code or BbNodeKind.Center:
                builder.Append(' ');
                foreach (var child in node.Children)
                {
                    AppendPlain(child, builder);
                }

                builder.Append(' ');
                break;
            default:
                foreach (var child in node.Children)
                {
                    AppendPlain(child, builder);
                }

                break;
        }
    }

    private readonly record struct Tag(string Name, string? Argument, bool IsClosing, string Raw);

    private sealed class Parser
    {
        private readonly string _source;
        private readonly List<BbNode> _stack = new();
        private readonly StringBuilder _literal = new();
        private int _index;

        internal Parser(string? source)
        {
            Root = new BbNode(BbNodeKind.Root);
            _stack.Add(Root);
            _source = source is null || source.Length == 0
                ? string.Empty
                : source.Length > MaxInputLength ? source[..MaxInputLength] : source;
        }

        internal BbNode Root { get; }

        internal void Run()
        {
            while (_index < _source.Length)
            {
                var c = _source[_index];

                if (c != '[')
                {
                    _literal.Append(c);
                    _index++;
                    continue;
                }

                var start = _index;
                var tag = TryReadTag();

                if (tag is null)
                {
                    _literal.Append(c);
                    _index = start + 1;
                    continue;
                }

                var value = tag.Value;

                if (value.IsClosing)
                {
                    if (!TryClose(value.Name))
                    {
                        // Nothing open that it could close: keep the coach's text.
                        _literal.Append(value.Raw);
                    }

                    continue;
                }

                if (RawTextTags.Contains(value.Name))
                {
                    AppendRawBlock(value);
                    continue;
                }

                if (!TryOpen(value))
                {
                    _literal.Append(value.Raw);
                }
            }

            FlushLiteral();

            // Anything still open at the end closes here.
            while (_stack.Count > 1)
            {
                _stack.RemoveAt(_stack.Count - 1);
            }
        }

        /// <summary>Try to read a BBCode tag at the cursor, advancing past it on success.</summary>
        private Tag? TryReadTag()
        {
            var j = _index + 1;
            var closing = false;

            if (j < _source.Length && _source[j] == '/')
            {
                closing = true;
                j++;
            }

            var nameStart = j;

            if (j < _source.Length && _source[j] == '*')
            {
                // Lists mark items with a bare asterisk: [list][*]one[*]two[/list].
                j++;
            }
            else
            {
                while (j < _source.Length && IsAsciiLetter(_source[j]))
                {
                    j++;
                }
            }

            var nameLength = j - nameStart;
            if (nameLength is 0 or > MaxTagNameLength)
            {
                return null;
            }

            string? argument = null;

            if (j < _source.Length && _source[j] == '=')
            {
                j++;
                var argStart = j;
                while (j < _source.Length && _source[j] != ']' && _source[j] != '[' && j - argStart < 500)
                {
                    j++;
                }

                argument = _source[argStart..j];
            }

            if (j >= _source.Length || _source[j] != ']')
            {
                return null;
            }

            j++;

            var raw = _source[_index..j];
            var name = _source[nameStart..(nameStart + nameLength)];
            _index = j;

            return new Tag(name, argument, closing, raw);
        }

        private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

        private void FlushLiteral()
        {
            if (_literal.Length == 0)
            {
                return;
            }

            var text = DecodeEntities(_literal.ToString());
            _literal.Clear();

            if (text.Length == 0)
            {
                return;
            }

            var parent = _stack[^1];

            // Keep consecutive literal runs in one node so the renderer emits fewer inlines.
            if (parent.Children.Count > 0 && parent.Children[^1].Kind == BbNodeKind.Text)
            {
                var last = parent.Children[^1];
                last.Argument = last.Argument + text;
                return;
            }

            parent.Children.Add(new BbNode(BbNodeKind.Text) { Argument = text });
        }

        private static string DecodeEntities(string text)
        {
            if (!text.Contains('&'))
            {
                return text;
            }

            foreach (var (entity, replacement) in Entities)
            {
                if (text.Contains(entity, StringComparison.Ordinal))
                {
                    text = text.Replace(entity, replacement, StringComparison.Ordinal);
                }
            }

            return text;
        }

        /// <summary>Handle <c>[img]</c> / <c>[code]</c>: capture everything up to the close tag verbatim.</summary>
        private void AppendRawBlock(Tag tag)
        {
            FlushLiteral();

            var closer = "[/" + tag.Name + "]";
            var end = _source.IndexOf(closer, _index, StringComparison.OrdinalIgnoreCase);
            var body = end < 0 ? _source[_index..] : _source[_index..end];
            _index = end < 0 ? _source.Length : end + closer.Length;

            var kind = tag.Name.Equals("img", StringComparison.OrdinalIgnoreCase) ? BbNodeKind.Image : BbNodeKind.Code;
            var node = new BbNode(kind) { Argument = body.Trim() };

            if (kind == BbNodeKind.Code && body.Length > 0)
            {
                node.Children.Add(new BbNode(BbNodeKind.Text) { Argument = body });
            }

            _stack[^1].Children.Add(node);
        }

        private bool TryOpen(Tag tag)
        {
            if (!TryMapKind(tag.Name, out var kind))
            {
                return false;
            }

            if (kind == BbNodeKind.ListItem)
            {
                return TryOpenListItem();
            }

            // Cap nesting depth: deeper tags contribute their content, not more wrappers.
            if (_stack.Count > MaxDepth)
            {
                return false;
            }

            var node = new BbNode(kind);

            switch (kind)
            {
                case BbNodeKind.Link:
                    node.Argument = tag.Argument is null ? null : DecodeEntities(tag.Argument).Trim();
                    break;
                case BbNodeKind.Color:
                    node.Argument = tag.Argument?.Trim();
                    break;
                case BbNodeKind.Size:
                    node.Scale = MapSize(tag.Argument);
                    break;
                case BbNodeKind.Quote:
                    node.Argument = tag.Argument is null ? null : DecodeEntities(tag.Argument).Trim();
                    break;
            }

            FlushLiteral();
            _stack[^1].Children.Add(node);
            _stack.Add(node);
            return true;
        }

        /// <summary>
        /// <c>[*]</c> closes the previous item and opens a new one, inside a list. A stray
        /// <c>[*]</c> outside a list is left as literal text.
        /// </summary>
        private bool TryOpenListItem()
        {
            for (var i = _stack.Count - 1; i >= 1; i--)
            {
                if (_stack[i].Kind == BbNodeKind.ListItem)
                {
                    FlushLiteral();

                    // Close the previous item and anything still open inside it, so an unclosed
                    // [b] in one item doesn't swallow the next item as well.
                    _stack.RemoveRange(i, _stack.Count - i);
                    var item = new BbNode(BbNodeKind.ListItem);
                    _stack[i - 1].Children.Add(item);
                    _stack.Add(item);
                    return true;
                }

                if (_stack[i].Kind == BbNodeKind.List)
                {
                    FlushLiteral();
                    var item = new BbNode(BbNodeKind.ListItem);
                    _stack[i].Children.Add(item);
                    _stack.Add(item);
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Close the innermost open tag with this name, implicitly closing anything nested inside
        /// it. Returns false when no open tag matches.
        /// </summary>
        private bool TryClose(string name)
        {
            if (!TryMapKind(name, out var kind))
            {
                return false;
            }

            for (var i = _stack.Count - 1; i >= 1; i--)
            {
                if (_stack[i].Kind == kind)
                {
                    FlushLiteral();
                    _stack.RemoveAt(i);
                    _stack.RemoveRange(i, _stack.Count - i);
                    return true;
                }
            }

            return false;
        }

        private static bool TryMapKind(string name, out BbNodeKind kind)
        {
            switch (name.ToLowerInvariant())
            {
                case "b":
                    kind = BbNodeKind.Bold;
                    return true;
                case "i":
                    kind = BbNodeKind.Italic;
                    return true;
                case "u":
                    kind = BbNodeKind.Underline;
                    return true;
                case "s":
                    kind = BbNodeKind.Strike;
                    return true;
                case "url":
                    kind = BbNodeKind.Link;
                    return true;
                case "quote":
                    kind = BbNodeKind.Quote;
                    return true;
                case "color":
                case "colour":
                    kind = BbNodeKind.Color;
                    return true;
                case "size":
                    kind = BbNodeKind.Size;
                    return true;
                case "list":
                    kind = BbNodeKind.List;
                    return true;
                case "*":
                    kind = BbNodeKind.ListItem;
                    return true;
                case "center":
                case "centre":
                    kind = BbNodeKind.Center;
                    return true;
                default:
                    kind = BbNodeKind.Root;
                    return false;
            }
        }

        /// <summary>
        /// FUMBBL's size values follow the phpBB 1–7 scale (3 is normal). Values outside the range
        /// are clamped to a readable multiplier.
        /// </summary>
        private static double? MapSize(string? argument)
        {
            if (argument is null || !int.TryParse(argument.Trim(), out var level))
            {
                return null;
            }

            return level switch
            {
                <= 1 => 0.7,
                2 => 0.85,
                3 => 1.0,
                4 => 1.2,
                5 => 1.45,
                6 => 1.8,
                _ => 2.2,
            };
        }
    }
}
