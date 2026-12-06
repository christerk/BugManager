using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// The settings panel's Translation section: which OpenAI-compatible server and model translate
/// reports, and the API key for it.
/// </summary>
/// <remarks>
/// The address and model aren't secret and are remembered in the settings file; the key goes to
/// the credential store (Windows Credential Manager in the app), like the FUMBBL secret, and the key
/// box never shows a saved key — left empty on Save, the saved one is kept. Nothing changes until
/// Save; Remove turns translation off and forgets the key.
/// </remarks>
public sealed partial class TranslationSettingsViewModel : ObservableObject
{
    /// <summary>A short German sentence: checks the server, the model and the key in one request.</summary>
    internal const string TestSentence = "Der Spieler hat den Ball nach dem Blitz fallen gelassen.";

    /// <summary>The credential's user name; the key is its password.</summary>
    private const string KeyUserName = "api-key";

    private readonly ICredentialStore _store;

    public TranslationSettingsViewModel(TranslationService translator, ICredentialStore store, string? baseUrl, string? model)
    {
        Translator = translator;
        _store = store;
        _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? string.Empty : baseUrl.Trim();
        _model = string.IsNullOrWhiteSpace(model) ? string.Empty : model.Trim();

        var key = ReadKey(out var problem);
        _hasSavedKey = key is not null;

        if (_model.Length > 0)
        {
            translator.Configure(_baseUrl, _model, key);
            _statusText = problem ?? "Translating with " + _model + ".";
        }
        else
        {
            _statusText = problem ?? "Off. Add a server and model to translate reports to English.";
        }
    }

    public TranslationService Translator { get; }

    public string DefaultBaseUrl => TranslationService.DefaultBaseUrl;

    public string DefaultModel => TranslationService.DefaultModel;

    /// <summary>Server address as typed; blank means OpenAI.</summary>
    [ObservableProperty]
    private string _baseUrl;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string _model;

    /// <summary>A new key being typed. Never filled in from the store.</summary>
    [ObservableProperty]
    private string _apiKey = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyPlaceholder))]
    private bool _hasSavedKey;

    [ObservableProperty]
    private string _statusText;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestCommand), nameof(RemoveCommand))]
    private bool _isTesting;

    public string KeyPlaceholder => HasSavedKey ? "Saved — type to replace" : "Not needed for most local servers";

    /// <summary>Remembered in the settings file; null when translation is off or the address is OpenAI's.</summary>
    public string? BaseUrlSetting => Translator.IsConfigured && TranslationService.NormalizeBaseUrl(BaseUrl) != TranslationService.DefaultBaseUrl
        ? TranslationService.NormalizeBaseUrl(BaseUrl)
        : null;

    /// <summary>Remembered in the settings file; null when translation is off.</summary>
    public string? ModelSetting => Translator.IsConfigured ? Translator.Model : null;

    /// <summary>Puts the boxes in force (the key into the credential store), then tries them out.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var typedKey = ApiKey.Trim();
        var key = typedKey.Length > 0 ? typedKey : ReadKey(out _);

        if (!TranslationService.IsAcceptableBaseUrl(BaseUrl, key is not null, out var problem))
        {
            StatusText = problem!;
            return;
        }

        if (typedKey.Length > 0)
        {
            try
            {
                _store.Save(new OAuthClientCredentials(KeyUserName, typedKey));
            }
            catch (Exception ex) when (ex is CredentialStoreException or DllNotFoundException or EntryPointNotFoundException)
            {
                StatusText = ex.Message;
                return;
            }

            HasSavedKey = true;
        }

        ApiKey = string.Empty; // out of the box as soon as it's stored
        BaseUrl = BaseUrl.Trim().Length == 0 ? string.Empty : TranslationService.NormalizeBaseUrl(BaseUrl);
        Model = Model.Trim();
        Translator.Configure(BaseUrl, Model, key);
        RaiseSettings();
        await TestAsync();
    }

    private bool CanSave() => !IsTesting && Model.Trim().Length > 0;

    /// <summary>Translates a test sentence with the settings in force.</summary>
    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        IsTesting = true;
        StatusText = "Asking " + Translator.Model + "…";
        try
        {
            var result = await Translator.TranslateAsync(TestSentence);
            StatusText = result.WasEnglish
                ? "The server answered, but took the German test sentence for English. Try another model."
                : "Works. “" + TestSentence + "” → “" + result.Text + "”";
        }
        catch (TranslationException ex)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsTesting = false;
        }
    }

    private bool CanTest() => !IsTesting && Translator.IsConfigured;

    /// <summary>Turns translation off and forgets the key, here and in the credential store.</summary>
    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove()
    {
        try
        {
            _store.Delete();
        }
        catch (Exception ex) when (ex is CredentialStoreException or DllNotFoundException or EntryPointNotFoundException)
        {
            StatusText = ex.Message;
            return;
        }

        Translator.Disable();
        HasSavedKey = false;
        ApiKey = string.Empty;
        Model = string.Empty;
        BaseUrl = string.Empty;
        RaiseSettings();
        StatusText = "Off, and the API key is removed from this PC.";
    }

    private bool CanRemove() => !IsTesting && (Translator.IsConfigured || HasSavedKey);

    private void RaiseSettings()
    {
        OnPropertyChanged(nameof(BaseUrlSetting));
        OnPropertyChanged(nameof(ModelSetting));
        TestCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }

    private string? ReadKey(out string? problem)
    {
        problem = null;
        try
        {
            var saved = _store.Read()?.ClientSecret;
            return string.IsNullOrWhiteSpace(saved) ? null : saved;
        }
        catch (Exception ex) when (ex is CredentialStoreException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            problem = "Couldn't read the saved API key: " + ex.Message;
            return null;
        }
    }
}
