using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// A piece of report or comment text with its "Translate to English" link: shows the original, or
/// the translation once asked for, and the link toggles between the two.
/// </summary>
/// <remarks>
/// Whether the link shows at all is <see cref="Translator"/>'s <c>IsConfigured</c>, bound through
/// this object, so changing the settings shows or hides every link at once without rebuilding them.
/// </remarks>
public sealed partial class TranslatableText : ObservableObject
{
    private TranslationResult? _translation;

    public TranslatableText(string original, TranslationService translator)
    {
        Original = original;
        Translator = translator;
        _shown = original;
    }

    public string Original { get; }

    public TranslationService Translator { get; }

    /// <summary>What the text block renders: the original or the translation.</summary>
    [ObservableProperty]
    private string _shown;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkText), nameof(LinkToolTip))]
    private bool _isTranslating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkText), nameof(LinkToolTip))]
    private bool _isShowingTranslation;

    /// <summary>Why the last attempt failed, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkText), nameof(LinkToolTip))]
    private string _error = string.Empty;

    /// <summary>True once the model said the text was English already; the link then just says so.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkText), nameof(LinkToolTip))]
    private bool _isAlreadyEnglish;

    public string LinkText =>
        IsTranslating ? "Translating…"
        : IsShowingTranslation ? "Show original"
        : IsAlreadyEnglish ? "Already in English"
        : Error.Length > 0 ? "Translation failed — retry"
        : "💬";

    public string LinkToolTip =>
        Error.Length > 0 ? Error
        : IsShowingTranslation ? "Machine translation. Click for the original."
        : IsAlreadyEnglish ? Translator.Model + " found nothing to translate."
        : "Translate this text to English.";

    /// <summary>Translates, or flips back to the original when the translation is showing.</summary>
    [RelayCommand]
    private async Task ToggleAsync()
    {
        if (IsTranslating || IsAlreadyEnglish)
        {
            return;
        }

        if (IsShowingTranslation)
        {
            Shown = Original;
            IsShowingTranslation = false;
            return;
        }

        if (_translation is null)
        {
            IsTranslating = true;
            Error = string.Empty;
            try
            {
                _translation = await Translator.TranslateAsync(Original);
            }
            catch (TranslationException ex)
            {
                Error = ex.Message;
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Called from a button: anything escaping would take the app down.
                Error = "Translation failed: " + ex.Message;
                return;
            }
            finally
            {
                IsTranslating = false;
            }
        }

        if (_translation.WasEnglish)
        {
            IsAlreadyEnglish = true;
            return;
        }

        Shown = _translation.Text;
        IsShowingTranslation = true;
    }
}
