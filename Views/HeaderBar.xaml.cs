using System.ComponentModel;
using BugManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BugManager.Views;

/// <summary>
/// The window's header. Its code is the search box's pause: the board follows the box once typing
/// stops, so a long list isn't redrawn on every letter.
/// </summary>
public sealed partial class HeaderBar : UserControl
{
    /// <summary>How long typing has to pause before the board follows the search box.</summary>
    private static readonly TimeSpan SearchPause = TimeSpan.FromMilliseconds(180);

    /// <summary>Restarted by every keystroke in the search box; applies the search when it runs out.</summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _searchTimer;

    private MainViewModel? _viewModel;

    public HeaderBar()
    {
        InitializeComponent();

        _searchTimer = DispatcherQueue.CreateTimer();
        _searchTimer.IsRepeating = false;
        _searchTimer.Interval = SearchPause;
        _searchTimer.Tick += (_, _) => _viewModel?.ApplySearch();

        SearchBox.TextChanged += OnSearchBoxTextChanged;
        SearchBox.QuerySubmitted += OnSearchBoxQuerySubmitted;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = args.NewValue as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    /// <summary>The search pill's X clears the text from the view model's side; the box follows.</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SearchText) && _viewModel is not null && !string.Equals(SearchBox.Text, _viewModel.SearchText, StringComparison.Ordinal))
        {
            SearchBox.Text = _viewModel.SearchText;
        }
    }

    /// <summary>Typing restarts the pause. Text set from code (the pill's X) is already applied and needs no timer.</summary>
    private void OnSearchBoxTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput || _viewModel is null)
        {
            return;
        }

        _viewModel.SearchText = sender.Text;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>Enter or the magnifier: search now rather than after the pause.</summary>
    private void OnSearchBoxQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _searchTimer.Stop();
        if (_viewModel is not null)
        {
            _viewModel.SearchText = args.QueryText ?? string.Empty;
            _viewModel.ApplySearch();
        }
    }
}
