using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;

namespace BugManager.Helpers;

/// <summary>
/// Turns an image address into a <see cref="BitmapImage"/>, optionally decoded small. The view models
/// hold a plain <see cref="Uri"/> so they stay free of WinUI; this is where it becomes something an
/// <c>Image</c> can show.
/// </summary>
/// <remarks>
/// <see cref="DecodePixelWidth"/> is what makes a thumbnail cheap: the site serves only the full
/// picture, so without it every thumbnail would hold a full-size bitmap in memory. Zero decodes at
/// natural size, which is what the enlarged viewer wants.
/// </remarks>
public sealed class ImageSourceConverter : IValueConverter
{
    /// <summary>Width, in physical pixels, to decode to; 0 for the picture's own size.</summary>
    public int DecodePixelWidth { get; set; }

    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        var uri = value switch
        {
            Uri u => u,
            string s when Uri.TryCreate(s, UriKind.Absolute, out var parsed) => parsed,
            _ => null,
        };

        if (uri is null)
        {
            return null;
        }

        var bitmap = new BitmapImage();

        if (DecodePixelWidth > 0)
        {
            bitmap.DecodePixelType = DecodePixelType.Logical;
            bitmap.DecodePixelWidth = DecodePixelWidth;
        }

        bitmap.UriSource = uri;
        return bitmap;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException($"{nameof(ImageSourceConverter)} is one-way.");
}
