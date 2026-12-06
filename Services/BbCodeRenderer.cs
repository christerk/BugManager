using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace BugManager.Services;

/// <summary>
/// Turns parsed BBCode into WinUI inlines inside a <see cref="TextBlock"/>.
/// </summary>
/// <remarks>
/// <para>
/// Bold, italic, underline, links, quotes, code, colour and size all render as formatted text.
/// Three compromises come from WinUI itself rather than from the input:
/// </para>
/// <list type="bullet">
/// <item>
/// <description>
/// <c>[s]</c> renders as plain text. <c>TextElement.TextDecorations</c> does exist in the 1.7
/// Windows App SDK and is inherited by <see cref="Span"/>, but nothing documents whether the text
/// renderer honours it per inline, and this file cannot be compiled outside Windows — so striking
/// text stays on the list of things to try rather than going in unverified.
/// </description>
/// </item>
/// <item>
/// <description>
/// <c>[quote]</c> and <c>[center]</c> cannot indent or centre inside a <see cref="TextBlock"/>, so
/// they get their own lines plus a styling change instead of a real block.
/// </description>
/// </item>
/// <item>
/// <description>
/// <c>[img]</c> becomes a link. The bug API returns attachment ids but no URL that serves them, so
/// embedding is left for a later endpoint.
/// </description>
/// </item>
/// </list>
/// <para>
/// Addresses written as plain text are linked as well as <c>[url]</c> ones. A link to a FUMBBL bug
/// page doesn't open the browser: it raises <see cref="BugLinkClicked"/>, and the window opens that
/// report in the app.
/// </para>
/// <para>
/// A <see cref="Hyperlink"/> only accepts runs and spans — no nested hyperlinks, no line breaks —
/// so markup inside a link flattens to plain text rather than throwing.
/// </para>
/// </remarks>
public static class BbCodeRenderer
{
    /// <summary>
    /// A link to a bug page was clicked: the report's id and the address itself. Static because the
    /// renderer is: whatever text it drew, the one window decides what opening a report means.
    /// </summary>
    public static event Action<string, Uri>? BugLinkClicked;

    /// <summary>
    /// A hyperlink to <paramref name="target"/>: a bug page raises <see cref="BugLinkClicked"/>,
    /// anything else opens in the browser through <c>NavigateUri</c>.
    /// </summary>
    private static Hyperlink NewHyperlink(Uri target)
    {
        var link = new Hyperlink();

        if (FumbblBugClient.BugIdFromUrl(target) is { } bugId)
        {
            // No NavigateUri: with one set the browser opens as well as the Click handler running.
            link.Click += (_, _) => BugLinkClicked?.Invoke(bugId, target);
        }
        else
        {
            link.NavigateUri = target;
        }

        return link;
    }

    /// <summary>
    /// Replace <paramref name="target"/>'s inlines with the formatted version of
    /// <paramref name="bbcode"/>. <paramref name="bugId"/> only affects how image references are
    /// linked, and may be null.
    /// </summary>
    public static void Render(TextBlock target, string? bbcode, string? bugId = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        target.Inlines.Clear();

        if (string.IsNullOrEmpty(bbcode))
        {
            return;
        }

        try
        {
            var renderer = new Renderer(target, bugId);
            foreach (var node in BbCode.Parse(bbcode))
            {
                renderer.Append(target.Inlines, node);
            }
        }
        catch (Exception ex)
        {
            // Reading a report beats formatting it: fall back to unstyled text.
            target.Inlines.Clear();
            target.Inlines.Add(new Run { Text = BbCode.ToPlainText(bbcode, int.MaxValue) });
            System.Diagnostics.Debug.WriteLine($"BBCode rendering failed: {ex}");
        }
    }

    /// <summary>Per-render state, one instance per TextBlock, shared across its child nodes.</summary>
    private sealed class Renderer
    {
        private readonly string? _bugId;
        private readonly double _baseFontSize;
        private Brush? _secondaryBrush;
        private bool _hasContent;
        private bool _atLineStart = true;

        /// <summary>Depth of the hyperlinks we are inside, so nested links can flatten to text.</summary>
        private int _linkDepth;

        public Renderer(TextBlock target, string? bugId)
        {
            _bugId = bugId;
            _baseFontSize = target.FontSize > 0 ? target.FontSize : 14d;
        }

        public void Append(InlineCollection parent, BbNode node)
        {
            switch (node.Kind)
            {
                case BbNodeKind.Text:
                    AppendText(parent, node.Argument ?? string.Empty);
                    return;

                case BbNodeKind.Bold:
                    Wrap(new Bold(), parent, node);
                    return;

                case BbNodeKind.Italic:
                    Wrap(new Italic(), parent, node);
                    return;

                case BbNodeKind.Underline:
                    Wrap(new Underline(), parent, node);
                    return;

                case BbNodeKind.Strike:
                    // Unverified on Windows, so the text keeps its words and loses the line. See the
                    // class remarks.
                    AppendChildren(parent, node);
                    return;

                case BbNodeKind.Color:
                    var colored = new Span();
                    if (BrushFromHex(node.Argument) is { } brush)
                    {
                        colored.Foreground = brush;
                    }

                    Wrap(colored, parent, node);
                    return;

                case BbNodeKind.Size:
                    var sized = new Span { FontSize = node.Scale is null ? _baseFontSize : _baseFontSize * node.Scale.Value };
                    Wrap(sized, parent, node);
                    return;

                case BbNodeKind.Link:
                    AppendLink(parent, node);
                    return;

                case BbNodeKind.Image:
                    AppendImage(parent, node);
                    return;

                case BbNodeKind.Quote:
                    AppendQuote(parent, node);
                    return;

                case BbNodeKind.Code:
                    AppendCode(parent, node);
                    return;

                case BbNodeKind.ListItem:
                    StartBlock(parent);
                    Add(parent, new Run { Text = "•  " });
                    AppendChildren(parent, node);
                    EndBlock(parent);
                    return;

                case BbNodeKind.List:
                case BbNodeKind.Center:
                    StartBlock(parent);
                    AppendChildren(parent, node);
                    EndBlock(parent);
                    return;

                default:
                    AppendChildren(parent, node);
                    return;
            }
        }

        private void AppendChildren(InlineCollection parent, BbNode node)
        {
            foreach (var child in node.Children)
            {
                Append(parent, child);
            }
        }

        private void Wrap(Inline wrapper, InlineCollection parent, BbNode node)
        {
            // Bold, Italic and Underline are all Spans, as are the colour and size wrappers built
            // above; anything else has no child collection to fill.
            if (wrapper is not Span span)
            {
                return;
            }

            foreach (var child in node.Children)
            {
                Append(span.Inlines, child);
            }

            Add(parent, wrapper);
        }

        /// <summary>Newlines in the source become real <see cref="LineBreak"/> inlines.</summary>
        private void AppendText(InlineCollection parent, string text)
        {
            if (text.Length == 0)
            {
                return;
            }

            var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    Break(parent);
                }

                if (lines[i].Length == 0)
                {
                    continue;
                }

                // Inside a link already, an address can't become a second one.
                if (_linkDepth > 0)
                {
                    Add(parent, new Run { Text = lines[i] });
                    continue;
                }

                foreach (var piece in BbCode.FindLinks(lines[i]))
                {
                    if (piece.Link is null)
                    {
                        Add(parent, new Run { Text = piece.Text });
                        continue;
                    }

                    var link = NewHyperlink(piece.Link);
                    link.Inlines.Add(new Run { Text = piece.Text });
                    Add(parent, link);
                }
            }
        }

        private void AppendLink(InlineCollection parent, BbNode node)
        {
            var target = ResolveTarget(node);

            // A hyperlink cannot hold another hyperlink, so a nested link flattens to its text.
            if (_linkDepth > 0 || target is null)
            {
                if (node.Children.Count > 0)
                {
                    AppendChildren(parent, node);
                }
                else
                {
                    Add(parent, new Run { Text = node.Argument ?? "link" });
                }

                return;
            }

            var link = NewHyperlink(target);

            _linkDepth++;
            try
            {
                if (node.Children.Count > 0)
                {
                    foreach (var child in node.Children)
                    {
                        Append(link.Inlines, child);
                    }
                }
                else
                {
                    link.Inlines.Add(new Run { Text = target.ToString() });
                }
            }
            finally
            {
                _linkDepth--;
            }

            Add(parent, link);
        }

        private Uri? ResolveTarget(BbNode node)
        {
            var candidate = (node.Argument ?? string.Empty).Trim();

            // [url] with no argument stores the address as its own text.
            if (candidate.Length == 0)
            {
                candidate = PlainTextOf(node).Trim();
            }

            if (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.TryCreate(candidate, UriKind.Absolute, out var absolute) ? absolute : null;
            }

            // Relative FUMBBL paths, e.g. [url=/p/match?id=123].
            if (candidate.StartsWith('/'))
            {
                // TryCreate: a malformed path must not throw and drop the whole report to plain text.
                return Uri.TryCreate("https://fumbbl.com" + candidate, UriKind.Absolute, out var relative) ? relative : null;
            }

            return null;
        }

        private void AppendImage(InlineCollection parent, BbNode node)
        {
            var reference = (node.Argument ?? string.Empty).Trim();
            var label = int.TryParse(reference, out var imageId)
                ? $"📷 image {imageId}"
                : "📷 image";

            Uri? target = null;
            if (reference.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(reference, UriKind.Absolute, out var absolute))
            {
                target = absolute;
            }
            else if (int.TryParse(reference, out var uploadedId))
            {
                // A bare id is an upload, which the site serves at /i/{id}.
                target = new Uri(FumbblBugClient.ImageUrl(uploadedId));
            }
            else if (_bugId is { Length: > 0 })
            {
                // Something else entirely: the report page is the best place left to look.
                target = new Uri(FumbblBugClient.BugPageUrl(_bugId));
            }

            StartBlock(parent);

            if (target is not null && _linkDepth == 0)
            {
                var link = new Hyperlink { NavigateUri = target };
                link.Inlines.Add(new Run { Text = label });
                Add(parent, link);
            }
            else
            {
                Add(parent, new Run { Text = label });
            }

            EndBlock(parent);
        }

        private void AppendQuote(InlineCollection parent, BbNode node)
        {
            StartBlock(parent);

            var quote = new Span();

            if (SecondaryBrush is { } secondary)
            {
                quote.Foreground = secondary;
            }

            if (!string.IsNullOrWhiteSpace(node.Argument))
            {
                quote.Inlines.Add(new Run { Text = node.Argument + " wrote:" });

                // Through Break() rather than a raw LineBreak, so a quote nested inside a link still
                // gets a legal child.
                Break(quote.Inlines);
            }

            foreach (var child in node.Children)
            {
                Append(quote.Inlines, child);
            }

            Add(parent, quote);
            EndBlock(parent);
        }

        private void AppendCode(InlineCollection parent, BbNode node)
        {
            StartBlock(parent);

            // Monospace only: a Span in WinUI has no Background, so a code block gets no fill.
            // One family name, because the FontFamily(string) constructor takes a single family —
            // comma-separated fallback lists are a markup feature.
            var code = new Span
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = _baseFontSize * 0.95,
            };

            foreach (var child in node.Children)
            {
                Append(code.Inlines, child);
            }

            Add(parent, code);
            EndBlock(parent);
        }

        /// <summary>Put the next content on a fresh line, unless the line is already empty.</summary>
        private void StartBlock(InlineCollection parent)
        {
            if (_hasContent && !_atLineStart)
            {
                Break(parent);
            }
        }

        private void EndBlock(InlineCollection parent)
        {
            // Same test as StartBlock, and that is what keeps a list from doubling its line breaks:
            // the break added here leaves _atLineStart set, so the next block's StartBlock adds
            // none. Ending a block on a fresh line is what stops text after a list or a quote from
            // running on behind its last item.
            if (_hasContent && !_atLineStart)
            {
                Break(parent);
            }
        }

        private void Break(InlineCollection parent)
        {
            // Line breaks are not allowed inside a hyperlink; a space keeps the text readable.
            if (_linkDepth > 0)
            {
                Add(parent, new Run { Text = " " });
                return;
            }

            Add(parent, new LineBreak());
            _hasContent = true;
            _atLineStart = true;
        }

        private void Add(InlineCollection parent, Inline inline)
        {
            parent.Add(inline);
            _hasContent = true;

            if (inline is not LineBreak)
            {
                _atLineStart = false;
            }
        }

        /// <summary>
        /// The dimmer ink quoted text takes. The app's own brush is tried first: the framework's
        /// TextFillColorSecondaryBrush is a theme resource held in the framework's dictionaries, so
        /// a plain lookup in Application.Current.Resources does not find it, and quotes would
        /// otherwise inherit full brightness primary ink.
        /// </summary>
        private Brush? SecondaryBrush =>
            _secondaryBrush ??= BrushFromResource("InkSecondaryBrush") ?? BrushFromResource("TextFillColorSecondaryBrush");

        private static Brush? BrushFromResource(string key) =>
            Application.Current is { Resources: { } resources } &&
            resources.TryGetValue(key, out object? value) &&
            value is Brush brush
                ? brush
                : null;

        private static string PlainTextOf(BbNode node)
        {
            var builder = new StringBuilder();
            Collect(node);
            return builder.ToString();

            void Collect(BbNode current)
            {
                if (current.Kind == BbNodeKind.Text)
                {
                    builder.Append(current.Argument);
                }

                foreach (var child in current.Children)
                {
                    Collect(child);
                }
            }
        }

        /// <summary>Accepts "#rgb", "#rrggbb" and "#rrggbbaa"; anything else returns null.</summary>
        private static Brush? BrushFromHex(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex))
            {
                return null;
            }

            var text = hex.Trim();
            if (text[0] != '#')
            {
                return null;
            }

            var digits = text[1..];

            try
            {
                if (digits.Length == 3)
                {
                    var r = Convert.ToInt32(new string(digits[0], 2), 16);
                    var g = Convert.ToInt32(new string(digits[1], 2), 16);
                    var b = Convert.ToInt32(new string(digits[2], 2), 16);
                    return new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)r, (byte)g, (byte)b));
                }

                if (digits.Length is 6 or 8)
                {
                    // Eight digits is the web's #RRGGBBAA (what a BBCode author copies from CSS), so
                    // alpha comes last, not first as in XAML's #AARRGGBB.
                    if (!digits.All(Uri.IsHexDigit))
                    {
                        return null;
                    }

                    var r = Convert.ToInt32(digits[..2], 16);
                    var g = Convert.ToInt32(digits.Substring(2, 2), 16);
                    var b = Convert.ToInt32(digits.Substring(4, 2), 16);
                    var a = digits.Length == 8 ? Convert.ToInt32(digits.Substring(6, 2), 16) : 255;
                    return new SolidColorBrush(Windows.UI.Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b));
                }
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
            {
                return null;
            }

            return null;
        }
    }
}
