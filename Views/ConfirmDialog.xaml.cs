using BugManager.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace BugManager.Views;

/// <summary>A yes/no question over the window; the buttons are bound, the backdrop cancels.</summary>
public sealed partial class ConfirmDialog : UserControl
{
    public ConfirmDialog() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    /// <summary>A click on the dimmed backdrop around the question cancels it; one on the question itself doesn't.</summary>
    private void OnConfirmBackdropTapped(object sender, TappedRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Backdrop))
        {
            ViewModel.CancelConfirmationCommand.Execute(null);
        }
    }
}
