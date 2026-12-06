using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BugManager.Services;

/// <summary>A translation: the English text, or a note that the text already was English.</summary>
public sealed record TranslationResult(string Text, bool WasEnglish);

/// <summary>
/// Translates report and comment text to English through any server that speaks OpenAI's chat
/// completions API: OpenAI itself, or a local one such as Ollama or LM Studio.
/// </summary>
/// <remarks>
/// <para>
/// One instance for the app. It holds the configuration in force (set by the settings panel through
/// <see cref="Configure"/>) and remembers every translation it has made, by text and configuration,
/// so opening a report twice or switching back and forth costs one request.
/// </para>
/// <para>
/// The text goes up as BBCode and the model is told to keep the markup, links, names and Blood Bowl
/// terms as they are, so the translation renders like the original. A text that is already English
/// comes back as a marker rather than a copy, which saves the tokens and lets the link say so.
/// </para>
/// <para>
/// The key is sent only over https, or over plain http to this PC (a local server). A server
/// elsewhere on plain http may be used without a key.
/// </para>
/// </remarks>
public sealed partial class TranslationService : ObservableObject
{
    public const string DefaultBaseUrl = "https://api.openai.com/v1";

    public const string DefaultModel = "gpt-4o-mini";

    /// <summary>What the model answers instead of a translation when the text is English already.</summary>
    public const string AlreadyEnglishMarker = "<<ENGLISH>>";

    internal const string SystemPrompt =
        "You translate posts from the FUMBBL bug tracker into English. FUMBBL is a website for playing the board game Blood Bowl online.\n" +
        "Rules:\n" +
        "- Reply with the English translation only: no introduction, no notes, no quotation marks around it.\n" +
        "- Keep BBCode tags such as [b], [i], [url=...] and [quote] exactly as they are, and translate only the text between them.\n" +
        "- Keep links, numbers, and the names of players, teams and coaches unchanged.\n" +
        "- Keep Blood Bowl game terms in their usual English form (skill names such as Dodge or Hypnotic Gaze, Re-roll, Turnover, Touchdown, Blitz).\n" +
        "- Keep the line breaks.\n" +
        "- If the text is already entirely in English, reply with exactly " + AlreadyEnglishMarker + " and nothing else.";

    private static readonly Regex ThinkBlock = new(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly Dictionary<string, TranslationResult> _cache = new(StringComparer.Ordinal);
    private string? _apiKey;

    /// <param name="handler">For tests; the app uses the default.</param>
    public TranslationService(HttpMessageHandler? handler = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(120);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("BugManager/0.1 (WinUI 3 desktop app)");
    }

    /// <summary>True once a server and model are set: the Translate links show only then.</summary>
    [ObservableProperty]
    private bool _isConfigured;

    /// <summary>The server's base address, e.g. <c>https://api.openai.com/v1</c>.</summary>
    public string BaseUrl { get; private set; } = DefaultBaseUrl;

    public string Model { get; private set; } = string.Empty;

    /// <summary>Puts a configuration in force. A null or blank model turns translation off.</summary>
    public void Configure(string? baseUrl, string? model, string? apiKey)
    {
        BaseUrl = NormalizeBaseUrl(baseUrl);
        Model = model?.Trim() ?? string.Empty;
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        IsConfigured = Model.Length > 0;
    }

    /// <summary>Turns translation off and forgets the key.</summary>
    public void Disable() => Configure(BaseUrl, null, null);

    /// <summary>
    /// Blank means OpenAI. A pasted endpoint (<c>…/v1/chat/completions</c>) is cut back to its base,
    /// and a trailing slash dropped.
    /// </summary>
    public static string NormalizeBaseUrl(string? baseUrl)
    {
        var value = baseUrl?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            return DefaultBaseUrl;
        }

        value = value.TrimEnd('/');
        foreach (var suffix in new[] { "/chat/completions", "/completions" })
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^suffix.Length].TrimEnd('/');
            }
        }

        return value;
    }

    /// <summary>
    /// Whether <paramref name="baseUrl"/> may be used: an absolute http or https address, and with a
    /// key only https or this PC, so the key never crosses a network in the clear.
    /// </summary>
    public static bool IsAcceptableBaseUrl(string? baseUrl, bool withKey, out string? problem)
    {
        var value = NormalizeBaseUrl(baseUrl);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            problem = "The server address must start with https:// (or http:// for a server without a key).";
            return false;
        }

        if (withKey && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            problem = "An API key is only sent over https, or to a server on this PC. Use https, or leave the key empty.";
            return false;
        }

        problem = null;
        return true;
    }

    /// <summary>
    /// The English for <paramref name="text"/>, from memory when this text was translated before with
    /// the same server and model.
    /// </summary>
    /// <exception cref="TranslationException">Not configured, the server refused, or the reply made no sense.</exception>
    public async Task<TranslationResult> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            throw new TranslationException("Translation isn't set up. Add a server and model under Settings › Translation.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return new TranslationResult(text, true);
        }

        var key = BaseUrl + "\n" + Model + "\n" + text;
        if (_cache.TryGetValue(key, out var known))
        {
            return known;
        }

        var result = await RequestAsync(text, cancellationToken);
        _cache[key] = result;
        return result;
    }

    private async Task<TranslationResult> RequestAsync(string text, CancellationToken cancellationToken)
    {
        if (!IsAcceptableBaseUrl(BaseUrl, _apiKey is not null, out var problem))
        {
            throw new TranslationException(problem!);
        }

        var payload = JsonSerializer.Serialize(new
        {
            model = Model,
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = text },
            },
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/chat/completions")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (_apiKey is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        HttpResponseMessage response;
        string body;
        try
        {
            response = await _http.SendAsync(request, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TranslationException("The translation server didn't answer in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new TranslationException("Couldn't reach the translation server: " + ex.Message, ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var reason = ErrorMessage(body);
                throw new TranslationException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The translation server refused the API key" + (reason is null ? "." : ": " + reason),
                    HttpStatusCode.NotFound => "The translation server has no such model or address" + (reason is null ? "." : ": " + reason),
                    _ => $"The translation server answered HTTP {(int)response.StatusCode}" + (reason is null ? "." : ": " + reason),
                });
            }

            var content = ReplyContent(body) ?? throw new TranslationException("The translation server's reply had no text in it.");

            // Reasoning models (DeepSeek, Qwen and others served locally) think out loud first.
            content = ThinkBlock.Replace(content, string.Empty).Trim();

            if (content.Length == 0)
            {
                throw new TranslationException("The translation came back empty.");
            }

            return content.Contains(AlreadyEnglishMarker, StringComparison.Ordinal) && content.Length <= AlreadyEnglishMarker.Length + 4
                ? new TranslationResult(string.Empty, true)
                : new TranslationResult(content, false);
        }
    }

    /// <summary><c>choices[0].message.content</c>, as a string; null when the reply isn't shaped like that.</summary>
    private static string? ReplyContent(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var message) &&
                message.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>OpenAI's <c>{"error":{"message":…}}</c>, or a plain <c>{"error":"…"}</c>; null when there's neither.</summary>
    private static string? ErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString();
                }

                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                {
                    return message.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}

public sealed class TranslationException : Exception
{
    public TranslationException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
