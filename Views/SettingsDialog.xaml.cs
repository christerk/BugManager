using BugManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace BugManager.Views;

/// <summary>The settings dialog. Everything in it is bound; the code shuts it and resets the text sizes.</summary>
public sealed partial class SettingsDialog : UserControl
{
    public SettingsDialog() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    /// <summary>A click on the dimmed backdrop, not on the dialog itself, shuts it.</summary>
    private void OnSettingsBackdropTapped(object sender, TappedRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Backdrop))
        {
            ViewModel.CloseSettingsCommand.Execute(null);
        }
    }

    /// <summary>The app-wide text sizes (App.xaml's <c>Type</c> resource) back to where they started.</summary>
    private void OnResetTextSizes(object sender, RoutedEventArgs e) =>
        ((TypeScale)Application.Current.Resources["Type"]).Reset();
}
