using BugManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace BugManager.Views;

/// <summary>
/// The Views button's menus: the saved views to switch to, saving the filters in force under a name,
/// and deleting a view. Both are built when opened, from the views as they are then.
/// </summary>
public sealed partial class HeaderBar
{
    /// <summary>The saved views, the one the board is on ticked; then Save, and Delete when there is anything to delete.</summary>
    private void OnViewsClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } vm)
        {
            return;
        }

        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };

        foreach (var view in vm.SavedViews)
        {
            var item = new ToggleMenuFlyoutItem { Text = view.Name, IsChecked = ReferenceEquals(view, vm.CurrentView) };
            item.Click += (_, _) => vm.ApplyView(view);
            menu.Items.Add(item);
        }

        if (!vm.HasSavedViews)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = "No saved views yet", IsEnabled = false });
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var save = new MenuFlyoutItem { Text = "Save current filters…", Icon = new FontIcon { Glyph = "" } };
        save.Click += (_, _) => ShowSaveView();
        menu.Items.Add(save);

        if (vm.HasSavedViews)
        {
            var delete = new MenuFlyoutSubItem { Text = "Delete view", Icon = new FontIcon { Glyph = "" } };
            foreach (var view in vm.SavedViews)
            {
                var item = new MenuFlyoutItem { Text = view.Name };
                item.Click += (_, _) => vm.DeleteView(view);
                delete.Items.Add(item);
            }

            menu.Items.Add(delete);
        }

        menu.ShowAt(ViewsButton);
    }

    /// <summary>
    /// Asks for a name and saves the filters in force under it. Starts with the current view's name,
    /// if any, and says so when the name typed would replace a saved view.
    /// </summary>
    private void ShowSaveView()
    {
        if (_viewModel is not { } vm)
        {
            return;
        }

        var name = new TextBox
        {
            Width = 260,
            PlaceholderText = "Name, e.g. Website bugs",
            Text = vm.CurrentView?.Name ?? string.Empty,
        };
        var hint = new TextBlock
        {
            FontSize = 12,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["InkSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 260,
        };
        var save = new Button { Content = "Save", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Save the filters in force as", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    name,
                    hint,
                    save,
                },
            },
        };

        void Refresh()
        {
            var taken = vm.FindView(name.Text);
            hint.Text = taken is null ? "Group by, the app button, column filters, search and the Duplicates toggle." : $"Replaces the saved view \"{taken.Name}\".";
            save.Content = taken is null ? "Save" : "Replace";
            save.IsEnabled = name.Text.Trim().Length > 0;
        }

        void Save()
        {
            if (vm.SaveView(name.Text))
            {
                flyout.Hide();
            }
        }

        name.TextChanged += (_, _) => Refresh();
        name.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                Save();
            }
        };
        save.Click += (_, _) => Save();
        flyout.Opened += (_, _) =>
        {
            name.Focus(FocusState.Programmatic);
            name.SelectAll();
        };

        Refresh();
        flyout.ShowAt(ViewsButton);
    }
}
