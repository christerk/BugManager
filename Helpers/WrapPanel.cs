using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace BugManager.Helpers;

/// <summary>
/// Lays children out left to right at their own width, starting a new row when one doesn't fit —
/// for pills, which differ in width. WinUI has no wrap panel of its own outside the toolkit.
/// </summary>
public sealed class WrapPanel : Panel
{
    public static readonly DependencyProperty SpacingProperty =
        DependencyProperty.Register(nameof(Spacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(6d, (d, _) => ((WrapPanel)d).InvalidateMeasure()));

    /// <summary>The gap between pills, across and down.</summary>
    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        }

        return Arrange(availableSize.Width, place: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Arrange(finalSize.Width, place: true);
        return finalSize;
    }

    private Size Arrange(double width, bool place)
    {
        double x = 0, y = 0, rowHeight = 0, widest = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                x = 0;
                y += rowHeight + Spacing;
                rowHeight = 0;
            }

            if (place)
            {
                child.Arrange(new Rect(x, y, Math.Min(size.Width, width), size.Height));
            }

            x += size.Width + Spacing;
            rowHeight = Math.Max(rowHeight, size.Height);
            widest = Math.Max(widest, x - Spacing);
        }

        return new Size(double.IsInfinity(width) ? widest : Math.Min(widest, width), y + rowHeight);
    }
}
