using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace BugManager.Helpers;

/// <summary>
/// Maps a bug's status string to the accent brush used for its status dot, so the tracker's own
/// vocabulary stays visible instead of being flattened into "open"/"closed".
/// </summary>
/// <remarks>
/// Unrecognised statuses fall through to <c>StatusDefaultBrush</c> — the API may add states, and a
/// grey dot beats a binding error.
/// </remarks>
public sealed class StatusToBrushConverter : IValueConverter
{
    private const string DefaultKey = "StatusDefaultBrush";

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var key = (value as string)?.Trim().ToLowerInvariant() switch
        {
            "needinfo" => "StatusNeedInfoBrush",
            "new" or "open" or "unconfirmed" => "StatusOpenBrush",
            "accepted" or "assessed" => "StatusAcceptedBrush",
            "retest" or "fixing" or "inprogress" => "StatusRetestBrush",
            "closed" or "resolved" or "verified" or "fixed" or "invalid" or "wontfix" => "StatusClosedBrush",
            _ => DefaultKey,
        };

        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            // Design time, or a converter used before the app resources exist.
            return DependencyProperty.UnsetValue;
        }

        if (resources.TryGetValue(key, out var brush) && brush is Microsoft.UI.Xaml.Media.Brush matched)
        {
            return matched;
        }

        if (resources.TryGetValue(DefaultKey, out var fallback) && fallback is Microsoft.UI.Xaml.Media.Brush fallbackBrush)
        {
            return fallbackBrush;
        }

        return DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException($"{nameof(StatusToBrushConverter)} is one-way.");
}

/// <summary>
/// Shows an element only when a string has content — FUMBBL leaves titles, tags and report bodies
/// empty more often than you would expect. Set <c>Inverse=True</c> for the reversed sense.
/// </summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    public bool Inverse { get; set; }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var hasText = value is string text && !string.IsNullOrWhiteSpace(text);
        if (Inverse)
        {
            hasText = !hasText;
        }

        return hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException($"{nameof(StringToVisibilityConverter)} is one-way.");
}

/// <summary>
/// bool to <see cref="Visibility"/>; set <c>Inverse=True</c> for the reversed sense.
/// </summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Inverse { get; set; }

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var flag = value is bool b && b;
        if (Inverse)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException($"{nameof(BoolToVisibilityConverter)} is one-way.");
}

/// <summary>
/// Tints a virtual tag's table cell by where its value sits among the values: 0 (the first, say Low)
/// is green, 0.5 amber, 1 (the last, say Critical) red, and below 0 (no tag) nothing at all. Faint,
/// so the menu's text stays readable on it.
/// </summary>
public sealed class ShadeToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not double shade || shade < 0)
        {
            return new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        shade = Math.Clamp(shade, 0, 1);
        var (r, g, b) = shade < 0.5
            ? Mix((0x3F, 0xB9, 0x50), (0xE8, 0xA3, 0x3D), shade * 2)
            : Mix((0xE8, 0xA3, 0x3D), (0xE0, 0x4F, 0x4F), (shade - 0.5) * 2);
        return new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x66, r, g, b));
    }

    private static (byte, byte, byte) Mix((int R, int G, int B) from, (int R, int G, int B) to, double t) =>
        ((byte)(from.R + ((to.R - from.R) * t)), (byte)(from.G + ((to.G - from.G) * t)), (byte)(from.B + ((to.B - from.B) * t)));

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

/// <summary>
/// Draws a pasted picture's thumbnail straight from its encoded bytes, decoded small, since the
/// picture exists only in memory until the comment goes out.
/// </summary>
public sealed class BytesToImageConverter : IValueConverter
{
    /// <summary>Decode height in pixels; the thumbnail is shown about this tall.</summary>
    public int DecodePixelHeight { get; set; } = 160;

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not byte[] { Length: > 0 } data)
        {
            return DependencyProperty.UnsetValue;
        }

        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelHeight = DecodePixelHeight };
        try
        {
            bitmap.SetSource(new MemoryStream(data).AsRandomAccessStream());
        }
        catch (Exception)
        {
            return DependencyProperty.UnsetValue; // a picture Windows can't decode just shows no thumbnail
        }

        return bitmap;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
