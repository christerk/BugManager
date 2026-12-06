using BugManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BugManager.Helpers;

/// <summary>
/// Attached properties that render BBCode into a <see cref="TextBlock"/>'s inlines.
/// </summary>
/// <example>
/// <code>
/// &lt;TextBlock local:BbCodeText.Source="{Binding Body}"
///            local:BbCodeText.BugId="{Binding BugId}"
///            TextWrapping="Wrap" /&gt;
/// </code>
/// </example>
/// <remarks>
/// WinUI has no "formatted text from a string" binding, and a data template can't run code, so the
/// formatting happens here: whenever the source text (or the bug it belongs to) changes, the
/// bound TextBlock's inlines are rebuilt. Item containers are recycled, and re-rendering on every
/// value change is what keeps recycled rows showing the right content.
/// </remarks>
public sealed class BbCodeText : DependencyObject
{
    /// <summary>Raw BBCode to render.</summary>
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source",
        typeof(string),
        typeof(BbCodeText),
        new PropertyMetadata(string.Empty, OnRenderingSourceChanged));

    /// <summary>Bug the text came from; only used to link image references.</summary>
    public static readonly DependencyProperty BugIdProperty = DependencyProperty.RegisterAttached(
        "BugId",
        typeof(string),
        typeof(BbCodeText),
        new PropertyMetadata(string.Empty, OnRenderingSourceChanged));

    public static string GetSource(DependencyObject element) => element.GetValue(SourceProperty) as string ?? string.Empty;

    public static void SetSource(DependencyObject element, string value) => element.SetValue(SourceProperty, value);

    public static string GetBugId(DependencyObject element) => element.GetValue(BugIdProperty) as string ?? string.Empty;

    public static void SetBugId(DependencyObject element, string value) => element.SetValue(BugIdProperty, value);

    /// <summary>Marks a TextBlock already watching its font size, so it subscribes once however often its text changes.</summary>
    private static readonly DependencyProperty WatchingFontSizeProperty = DependencyProperty.RegisterAttached(
        "WatchingFontSize",
        typeof(bool),
        typeof(BbCodeText),
        new PropertyMetadata(false));

    private static void OnRenderingSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock target)
        {
            return;
        }

        // [size] and [code] spans are sized from the block's font size at render time, so a new text
        // size from the settings panel has to rebuild them, not just restyle the plain runs.
        if (!(bool)target.GetValue(WatchingFontSizeProperty))
        {
            target.SetValue(WatchingFontSizeProperty, true);
            target.RegisterPropertyChangedCallback(TextBlock.FontSizeProperty, (sender, _) => Render((TextBlock)sender));
        }

        Render(target);
    }

    private static void Render(TextBlock target)
    {
        var bugId = GetBugId(target);
        BbCodeRenderer.Render(target, GetSource(target), bugId.Length > 0 ? bugId : null);
    }
}
