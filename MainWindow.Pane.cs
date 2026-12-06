using BugManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace BugManager;

/// <summary>
/// The report pane: a sheet over the board's right-hand side, which leaves the column you clicked in
/// as a strip on the left. Its width follows the window, it slides in and out, and the board scrolls
/// so the open card's column stays in that strip.
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// A typical window width in view pixels, for layout maths that runs before the window has been
    /// measured. Not the opening size; see <see cref="StartShare"/>.
    /// </summary>
    private const int StartWidth = 1240;

    /// <summary>The pane is 62% of the window, but never wider or narrower than this.</summary>
    private const double PaneWidthFraction = 0.62;

    private const double MaxPaneWidth = 900;

    private const double MinPaneWidth = 340;

    /// <summary>How much board stays to the left of the pane, so a column remains readable behind it.</summary>
    private const double MinBoardStrip = 300;

    /// <summary>
    /// How far off to the right the closed pane waits. More than the widest pane, so no number here
    /// has to be kept in step with the width the pane actually gets.
    /// </summary>
    private const double SlideDistance = 1400;

    private const int OpenMilliseconds = 220;

    private const int CloseMilliseconds = 180;

    /// <summary>The pane is readable before it has finished arriving, so it arrives part faded.</summary>
    private const int FadeInMilliseconds = 120;

    /// <summary>Whether this machine wants animation at all; the pane appears in place when it does not.</summary>
    private static readonly bool AnimationsAllowed = AnimationsTurnedOn();

    private readonly Storyboard _openPane = new();

    private readonly Storyboard _closePane = new();

    /// <summary>Remembered so the pane isn't resized to the same width over and over while dragging.</summary>
    private double _appliedPaneWidth;

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_viewModel.IsDetailOpen && Math.Abs(PaneWidth() - _appliedPaneWidth) > 1)
        {
            ApplyPaneWidth();
        }
    }

    /// <summary>
    /// The slide, built here rather than declared in XAML on purpose. A storyboard whose children
    /// name their target resolves that name in the XAML namescope, and in a WinUI 3 app whose XAML
    /// root is a Window rather than a Page that lookup fails at Begin() ("Cannot resolve TargetName",
    /// microsoft-ui-xaml#3917). Targeting the objects themselves leaves no name to resolve, and the
    /// durations are the only thing this costs in readability.
    /// </summary>
    private void BuildPaneStoryboards()
    {
        _openPane.Children.Add(Slide(DetailShift, SlideDistance, 0, OpenMilliseconds, EasingMode.EaseOut));
        _openPane.Children.Add(Fade(DetailPane, 0, 1, FadeInMilliseconds));

        _closePane.Children.Add(Slide(DetailShift, 0, SlideDistance, CloseMilliseconds, EasingMode.EaseIn));
        _closePane.Children.Add(Fade(DetailPane, 1, 0, CloseMilliseconds));

        // The leave, not the arrival, has somewhere to end up: shut afterwards, or the pane would
        // still be holding its width and swallowing clicks while off screen.
        _closePane.Completed += OnClosePaneCompleted;
    }

    private static DoubleAnimation Slide(TranslateTransform target, double from, double to, int milliseconds, EasingMode mode) =>
        Animate(target, nameof(TranslateTransform.X), from, to, milliseconds, mode);

    private static DoubleAnimation Fade(UIElement target, double from, double to, int milliseconds) =>
        Animate(target, nameof(UIElement.Opacity), from, to, milliseconds, null);

    private static DoubleAnimation Animate(DependencyObject target, string property, double from, double to, int milliseconds, EasingMode? mode)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
        };

        if (mode is not null)
        {
            animation.EasingFunction = new CubicEase { EasingMode = mode.Value };
        }

        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);

        return animation;
    }

    /// <summary>The pane's width for the window as it is now: most of it, minus room to keep reading the board.</summary>
    private double PaneWidth()
    {
        var available = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : StartWidth;
        var width = Math.Min(MaxPaneWidth, Math.Round(available * PaneWidthFraction));

        if (available > MinBoardStrip + MinPaneWidth)
        {
            width = Math.Min(width, available - MinBoardStrip);
        }

        return Math.Max(MinPaneWidth, width);
    }

    private void ApplyPaneWidth()
    {
        _appliedPaneWidth = PaneWidth();

        // Both, because the sheet is allowed to be narrower than its content while it slides: the
        // content keeps the same width so the text doesn't reflow mid-animation.
        DetailPane.Width = _appliedPaneWidth;
        DetailContent.Width = _appliedPaneWidth;

        Board.SetRightInset(_appliedPaneWidth);
    }

    private void OpenPane()
    {
        ApplyPaneWidth();
        DetailPane.Visibility = Visibility.Visible;

        if (AnimationsAllowed)
        {
            // Stopping the close run first puts X back on its local value, which is off to the right —
            // where this animation starts from anyway, so nothing shows in between.
            _closePane.Stop();
            _openPane.Begin();
        }
        else
        {
            DetailShift.X = 0;
            DetailPane.Opacity = 1;
        }

        ScrollToSelectedColumn();
    }

    private void ClosePane()
    {
        // Straight away, so the board is whole again underneath while the sheet slides off it.
        Board.SetRightInset(0);

        if (AnimationsAllowed)
        {
            _openPane.Stop();
            _closePane.Begin();
            return; // Completed does the collapsing, once the sheet is off screen
        }

        DetailPane.Opacity = 0;
        DetailPane.Visibility = Visibility.Collapsed;
        DetailShift.X = SlideDistance;
    }

    private void OnClosePaneCompleted(object? sender, object e)
    {
        if (!_viewModel.IsDetailOpen)
        {
            DetailPane.Visibility = Visibility.Collapsed;
        }
    }

    private void ScrollToSelectedColumn()
    {
        if (_viewModel.SelectedBug is { } card)
        {
            Board.ScrollToColumnOf(card);
        }
    }

    /// <summary>
    /// Respects the system's "animation effects" setting: with animations off the pane appears where
    /// it belongs instead of sliding. <c>UISettings.AnimationsEnabled</c> rather than
    /// <c>GetAnimatorPreference</c>, because the latter is a Windows SDK 22000 API and this project
    /// pins 10.0.19041, so it isn't in the projection at all. A failure to read the setting is
    /// treated as "animate".
    /// </summary>
    private static bool AnimationsTurnedOn()
    {
        try
        {
            return new UISettings().AnimationsEnabled;
        }
        catch (Exception)
        {
            return true;
        }
    }
}
