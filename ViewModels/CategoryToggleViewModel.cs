using CommunityToolkit.Mvvm.ComponentModel;

namespace BugManager.ViewModels;

/// <summary>
/// One tag category in the settings panel's "Group by" list: ticked, it is offered as a board axis;
/// unticked, it is left out of the picker.
/// </summary>
public sealed partial class CategoryToggleViewModel : ObservableObject
{
    private readonly Action<CategoryToggleViewModel> _onChanged;

    /// <param name="onChanged">Called after the box is ticked or unticked; the main view model applies it.</param>
    public CategoryToggleViewModel(string name, bool isShown, Action<CategoryToggleViewModel> onChanged)
    {
        Name = name;
        _isShown = isShown;
        _onChanged = onChanged;
    }

    public string Name { get; }

    /// <summary>Whether the category is offered in the Group by picker.</summary>
    [ObservableProperty]
    private bool _isShown;

    partial void OnIsShownChanged(bool value) => _onChanged(this);

    public override string ToString() => Name + (IsShown ? "" : " (hidden)");
}
