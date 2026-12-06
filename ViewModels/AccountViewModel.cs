using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>Where the account stands, for the settings panel and the header badge.</summary>
public enum AccountState
{
    /// <summary>No credentials saved: the app reads anonymously.</summary>
    NotConfigured,

    /// <summary>Asking FUMBBL who the credentials belong to.</summary>
    Checking,

    SignedIn,

    /// <summary>Credentials are saved but signing in with them failed; <see cref="AccountViewModel.StatusText"/> says why.</summary>
    Failed,
}

/// <summary>
/// The settings panel's Account section: the OAuth client that lets the app act as you on FUMBBL.
/// </summary>
/// <remarks>
/// <para>
/// The client id and secret go to <see cref="ICredentialStore"/> (Windows Credential Manager in the
/// app), never to the settings file; the token endpoint isn't secret and is kept with the other
/// settings. Tokens themselves are only ever held in memory by <see cref="OAuthTokenProvider"/>.
/// </para>
/// <para>
/// The secret box is for entering a secret, not showing one: it starts empty even when a secret is
/// saved, and leaving it empty on Save keeps the saved one. So the secret is read back out of the
/// store only to sign in, never to display.
/// </para>
/// </remarks>
public sealed partial class AccountViewModel : ObservableObject
{
    private readonly ICredentialStore _store;
    private readonly FumbblBugClient _client;
    private int _checkGeneration;

    public AccountViewModel(ICredentialStore store, FumbblBugClient client, string? tokenEndpoint = null)
    {
        _store = store;
        _client = client;
        _tokenEndpoint = string.IsNullOrWhiteSpace(tokenEndpoint) ? string.Empty : tokenEndpoint.Trim();

        OAuthClientCredentials? saved = null;
        try
        {
            saved = _store.Read();
        }
        catch (Exception ex) when (ex is CredentialStoreException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            _statusText = "Couldn't read the saved credentials: " + ex.Message;
        }

        if (saved is not null)
        {
            _clientId = saved.ClientId;
            _hasSavedSecret = true;
            _client.Auth = new OAuthTokenProvider(saved, _tokenEndpoint);
            _state = AccountState.Checking;
            _statusText = "Saved — not checked yet.";
        }
        else if (_statusText.Length == 0)
        {
            _statusText = "Not signed in. The board works without an account.";
        }
    }

    /// <summary>What the endpoint box shows when it's left blank.</summary>
    public string DefaultTokenEndpoint => OAuthTokenProvider.DefaultTokenEndpoint;

    /// <summary>Token endpoint as typed; blank means <see cref="DefaultTokenEndpoint"/>.</summary>
    [ObservableProperty]
    private string _tokenEndpoint;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _clientId = string.Empty;

    /// <summary>A new secret being typed. Never filled in from the store.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _clientSecret = string.Empty;

    /// <summary>True when the store holds a secret, so an empty secret box on Save means "keep it".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SecretPlaceholder))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(RemoveCommand))]
    private bool _hasSavedSecret;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedIn), nameof(IsChecking), nameof(HasProblem))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(CheckCommand))]
    private AccountState _state = AccountState.NotConfigured;

    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>The coach the credentials sign in as, once known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BadgeText))]
    private SignedInCoach? _coach;

    public bool IsSignedIn => State == AccountState.SignedIn;

    public bool IsChecking => State == AccountState.Checking;

    public bool HasProblem => State == AccountState.Failed;

    /// <summary>The header's reminder of who the app is acting as.</summary>
    public string BadgeText => Coach?.DisplayName ?? string.Empty;

    public string SecretPlaceholder => HasSavedSecret ? "Saved — type to replace" : "Client secret";

    /// <summary>The endpoint to remember: null when it's the default, so a later default change applies.</summary>
    public string? TokenEndpointSetting =>
        string.IsNullOrWhiteSpace(TokenEndpoint) || string.Equals(TokenEndpoint.Trim(), DefaultTokenEndpoint, StringComparison.OrdinalIgnoreCase)
            ? null
            : TokenEndpoint.Trim();

    /// <summary>Checks saved credentials on startup; does nothing when there are none.</summary>
    public Task StartAsync() => _client.Auth is null ? Task.CompletedTask : CheckAsync();

    /// <summary>Saves what's in the boxes to the credential store and signs in with it.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var id = ClientId.Trim();
        var typedSecret = ClientSecret;

        if (!OAuthTokenProvider.IsAcceptableEndpoint(TokenEndpoint, out var problem))
        {
            Fail(problem!);
            return;
        }

        string secret;
        if (typedSecret.Length > 0)
        {
            secret = typedSecret;
        }
        else
        {
            secret = SafeRead()?.ClientSecret ?? string.Empty;
            if (secret.Length == 0)
            {
                Fail("Enter the client secret.");
                return;
            }
        }

        var credentials = new OAuthClientCredentials(id, secret);
        try
        {
            _store.Save(credentials);
        }
        catch (Exception ex) when (ex is CredentialStoreException or DllNotFoundException or EntryPointNotFoundException)
        {
            Fail(ex.Message);
            return;
        }

        ClientId = id;
        ClientSecret = string.Empty; // out of the box (and this object) as soon as it's stored
        HasSavedSecret = true;
        _client.Auth = new OAuthTokenProvider(credentials, TokenEndpoint);
        OnPropertyChanged(nameof(TokenEndpointSetting));
        await CheckAsync();
    }

    private bool CanSave() =>
        !IsChecking && ClientId.Trim().Length > 0 && (ClientSecret.Length > 0 || HasSavedSecret);

    /// <summary>Asks FUMBBL who the saved credentials belong to.</summary>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckAsync()
    {
        if (_client.Auth is null)
        {
            return;
        }

        var generation = ++_checkGeneration;
        State = AccountState.Checking;
        StatusText = "Signing in…";

        try
        {
            var coach = await _client.GetSignedInCoachAsync();
            if (generation != _checkGeneration)
            {
                return; // credentials changed while this was in flight
            }

            Coach = coach;
            State = AccountState.SignedIn;
            StatusText = "Signed in as " + coach.DisplayName + ".";
        }
        catch (Exception ex) when (ex is FumbblApiException or InvalidOperationException or ArgumentException)
        {
            if (generation == _checkGeneration)
            {
                Fail(ex.Message);
            }
        }
    }

    private bool CanCheck() => !IsChecking && HasSavedSecret;

    /// <summary>Forgets the credentials, here and in the credential store.</summary>
    [RelayCommand(CanExecute = nameof(HasSavedSecret))]
    private void Remove()
    {
        try
        {
            _store.Delete();
        }
        catch (Exception ex) when (ex is CredentialStoreException or DllNotFoundException or EntryPointNotFoundException)
        {
            Fail(ex.Message);
            return;
        }

        _checkGeneration++;
        _client.Auth = null;
        ClientId = string.Empty;
        ClientSecret = string.Empty;
        HasSavedSecret = false;
        Coach = null;
        State = AccountState.NotConfigured;
        StatusText = "Signed out, and the credentials are removed from this PC.";
    }

    partial void OnTokenEndpointChanged(string value) => OnPropertyChanged(nameof(TokenEndpointSetting));

    private OAuthClientCredentials? SafeRead()
    {
        try
        {
            return _store.Read();
        }
        catch (Exception ex) when (ex is CredentialStoreException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private void Fail(string message)
    {
        Coach = null;
        State = HasSavedSecret ? AccountState.Failed : AccountState.NotConfigured;
        StatusText = message;
    }
}
