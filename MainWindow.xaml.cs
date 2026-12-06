using BugManager.Helpers;
using BugManager.Services;
using BugManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace BugManager;

/// <summary>
/// The application's main window. All state lives in <see cref="MainViewModel"/>, and the parts of
/// the window are user controls in <c>Views/</c>, each with its own code. This class sets the window
/// up: its starting size, the settings loaded and saved around a run, links to other reports, and
/// Esc. The report pane's width and slide are in <c>MainWindow.Pane.cs</c>.
/// </summary>
public partial class MainWindow : Window
{
    /// <summary>The Credential Manager entry for the translation server's API key.</summary>
    private const string TranslationKeyTarget = "BugManager:translation API key";

    /// <summary>How much of the primary monitor's work area the window opens over, each way.</summary>
    private const double StartShare = 0.8;

    private readonly MainViewModel _viewModel;

    /// <summary>Where the group-by choice, the quick filter and the text sizes live between runs.</summary>
    private readonly SettingsStore _settingsStore = new();

    /// <summary>What was loaded at start; saving starts from it so fields this run never touched survive.</summary>
    private readonly UserSettings _loadedSettings;

    /// <summary>The app-wide text sizes the settings panel moves (App.xaml's <c>Type</c> resource).</summary>
    private readonly TypeScale _type;

    public MainWindow()
    {
        InitializeComponent();

        // Last run's choices, before anything is built from them: the view model starts on the
        // remembered axis and filter, and the text is at the remembered size from the first paint.
        _loadedSettings = _settingsStore.Load();
        _viewModel = new MainViewModel(
            restore: _loadedSettings,
            credentials: new WindowsCredentialStore(),
            translationKey: new WindowsCredentialStore(TranslationKeyTarget));
        _type = (TypeScale)Application.Current.Resources["Type"];
        _type.Apply(_loadedSettings.BoardTextSize, _loadedSettings.ReadingTextSize);

        // Unpackaged apps have no frame to inherit a DataContext from, so the root grid carries it,
        // and every control in Views/ gets it from there.
        RootGrid.DataContext = _viewModel;

        // Microsoft.UI.Xaml.Window is not a FrameworkElement: no Loaded event, no Width property,
        // so both of those go through the root grid and AppWindow instead.
        RootGrid.Loaded += OnRootLoaded;
        RootGrid.SizeChanged += OnRootSizeChanged;
        RootGrid.PreviewKeyDown += OnRootPreviewKeyDown;

        Closed += OnWindowClosed;
        BbCodeRenderer.BugLinkClicked += OnBugLinkClicked;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        BuildPaneStoryboards();

        // The title bar's icon. The taskbar takes the .exe's own (ApplicationIcon), but an unpackaged
        // window's title bar shows a blank one unless told.
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));

        PlaceOnPrimaryMonitor();
    }

    /// <summary>
    /// Opens the window over 80% of the primary monitor's work area (the screen minus the taskbar),
    /// centred, rather than at a fixed size wherever Windows cascades new windows. A share of the
    /// screen comes out the same on any monitor and any display scaling.
    /// </summary>
    private void PlaceOnPrimaryMonitor()
    {
        var work = Microsoft.UI.Windowing.DisplayArea.Primary.WorkArea;
        var width = (int)Math.Round(work.Width * StartShare);
        var height = (int)Math.Round(work.Height * StartShare);

        AppWindow.MoveAndResize(new RectInt32(
            work.X + ((work.Width - width) / 2),
            work.Y + ((work.Height - height) / 2),
            width,
            height));
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        // Show real data on first paint instead of an empty board. Failures land in the window's
        // error line, which the view model already owns.
        if (!_viewModel.SearchCommand.IsRunning)
        {
            // The open list and the tag vocabulary, at once: neither waits for the other.
            await _viewModel.StartAsync();
        }
    }

    /// <summary>Remembers the axis, the pressed quick filter and the text sizes for next time.</summary>
    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        BbCodeRenderer.BugLinkClicked -= OnBugLinkClicked;

        _settingsStore.Save(_viewModel.CaptureSettings(_loadedSettings) with
        {
            BoardTextSize = _type.BoardSize,
            ReadingTextSize = _type.ReadingSize,
        });
    }

    /// <summary>
    /// A link to a bug page in a report or comment: that report opens in the pane, with Back to return.
    /// Ctrl+click still opens the page in the browser, as it would anywhere else.
    /// </summary>
    private async void OnBugLinkClicked(string bugId, Uri address)
    {
        if (NativeInput.IsCtrlDown)
        {
            await Launcher.LaunchUriAsync(address);
            return;
        }

        await _viewModel.OpenBugAsync(bugId);
    }

    /// <summary>
    /// Esc shuts whatever is on top, whoever has focus: PreviewKeyDown on the root sees the key before
    /// the focused control does, so nothing else has to know about it. From the top down: an open
    /// popup (a field's menu, a drop-down list — not a tooltip, which merely happens to be showing)
    /// keeps the key for itself; then a waiting question, the settings, the enlarged image, the pane.
    /// </summary>
    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape)
        {
            return;
        }

        if (RootGrid.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is not ToolTip))
        {
            return;
        }

        System.Windows.Input.ICommand? close =
            _viewModel.HasConfirmation ? _viewModel.CancelConfirmationCommand :
            _viewModel.IsSettingsOpen ? _viewModel.CloseSettingsCommand :
            _viewModel.IsImageViewerOpen ? _viewModel.CloseImageCommand :
            _viewModel.IsDetailOpen ? _viewModel.CloseDetailCommand :
            null;

        if (close is not null)
        {
            close.Execute(null);
            e.Handled = true;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsDetailOpen):
                if (_viewModel.IsDetailOpen)
                {
                    OpenPane();
                }
                else
                {
                    ClosePane();
                }

                break;

            case nameof(MainViewModel.SelectedBug) when _viewModel.IsDetailOpen:

                // A different card while the pane is already open: only the board needs to follow.
                ScrollToSelectedColumn();
                break;
        }
    }
}
