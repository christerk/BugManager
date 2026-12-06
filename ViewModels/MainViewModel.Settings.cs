using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>The settings dialog: open or not, and which page it shows.</summary>
public sealed partial class MainViewModel
{
    /// <summary>The pages, in the order of the dialog's menu.</summary>
    public enum SettingsPage
    {
        Appearance,
        Board,
        VirtualTags,
        Account,
        Translation,
    }

    [ObservableProperty]
    private bool _isSettingsOpen;

    /// <summary>The menu's selection, as an index into <see cref="SettingsPage"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAppearancePage), nameof(IsBoardPage), nameof(IsVirtualTagsPage), nameof(IsAccountPage), nameof(IsTranslationPage), nameof(SettingsPageTitle))]
    private int _settingsPageIndex;

    public SettingsPage CurrentSettingsPage => Enum.IsDefined(typeof(SettingsPage), SettingsPageIndex) ? (SettingsPage)SettingsPageIndex : SettingsPage.Appearance;

    public bool IsAppearancePage => CurrentSettingsPage == SettingsPage.Appearance;

    public bool IsBoardPage => CurrentSettingsPage == SettingsPage.Board;

    public bool IsVirtualTagsPage => CurrentSettingsPage == SettingsPage.VirtualTags;

    public bool IsAccountPage => CurrentSettingsPage == SettingsPage.Account;

    public bool IsTranslationPage => CurrentSettingsPage == SettingsPage.Translation;

    public string SettingsPageTitle => CurrentSettingsPage switch
    {
        SettingsPage.Appearance => "Text size",
        SettingsPage.Board => "Group by options",
        SettingsPage.VirtualTags => "Virtual tags",
        SettingsPage.Account => "Account",
        _ => "Translation",
    };

    partial void OnSettingsPageIndexChanged(int value)
    {
        // A list losing its selection (-1) while it is rebuilt isn't a choice of page.
        if (value < 0)
        {
            SettingsPageIndex = 0;
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        VirtualTagSettings.Refresh();
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings()
    {
        if (!IsSettingsOpen)
        {
            return;
        }

        VirtualTagSettings.OnSettingsClosing();
        IsSettingsOpen = false;
    }
}
