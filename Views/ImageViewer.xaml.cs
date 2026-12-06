using BugManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace BugManager.Views;

/// <summary>An attachment enlarged over the window, never larger than its own pixels.</summary>
public sealed partial class ImageViewer : UserControl
{
    public ImageViewer() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    /// <summary>
    /// A click anywhere on the viewer but its buttons shuts it. The buttons handle their own taps, so
    /// those never get this far.
    /// </summary>
    private void OnImageViewerTapped(object sender, TappedRoutedEventArgs e)
    {
        ViewModel.CloseImageCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>
    /// Caps the enlarged image at its natural size, in view pixels, so Uniform only ever shrinks it.
    /// Reset first, so the cap of the previous picture can't squeeze the next one.
    /// </summary>
    private void OnViewerImageOpened(object sender, RoutedEventArgs e)
    {
        ViewerImage.MaxWidth = double.PositiveInfinity;
        ViewerImage.MaxHeight = double.PositiveInfinity;

        if (ViewerImage.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0, PixelHeight: > 0 } bitmap)
        {
            var scale = ViewerImage.XamlRoot?.RasterizationScale is > 0 and var s ? s : 1.0;
            ViewerImage.MaxWidth = bitmap.PixelWidth / scale;
            ViewerImage.MaxHeight = bitmap.PixelHeight / scale;
        }
    }
}
