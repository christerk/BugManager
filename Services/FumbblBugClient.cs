using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using BugManager.Models;

namespace BugManager.Services;

/// <summary>
/// Thin client over the FUMBBL bug tracker API at <c>https://fumbbl.com/api/bug/</c>.
/// Every endpoint is a POST with a form body; none of the four read endpoints need authentication.
/// </summary>
/// <remarks>
/// Error reporting is the fiddly part. The API answers with HTTP 200 even when it is unhappy —
/// it sends a JSON <em>string</em> such as <c>"Error:2 Must supply a command."</c> — so shape
/// checks, not status codes, decide whether a response is usable.
/// <para>
/// When <see cref="Auth"/> is set, every request carries <c>Authorization: Bearer …</c>. Reads don't
/// depend on it: if no token can be had they go out anonymously, so a wrong secret never empties the
/// board. <see cref="GetSignedInCoachAsync"/> is the one call that insists on a token.
/// </para>
/// </remarks>
public sealed class FumbblBugClient
{
    /// <summary>Root of the bug API; command paths are appended to this.</summary>
    public const string ApiRoot = "https://fumbbl.com/api/bug/";

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static readonly Dictionary<string, string> EmptyForm = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly HttpClient _http;

    /// <summary>Endpoint root this instance posts to; defaults to <see cref="ApiRoot"/>.</summary>
    private readonly string _apiRoot;

    /// <param name="http">Optional client; the shared one is used by default so the app keeps a single connection pool.</param>
    /// <param name="apiRoot">Overridable only so tests can point the client at a local server.</param>
    public FumbblBugClient(HttpClient? http = null, string? apiRoot = null)
    {
        // Shared by default: one connection pool for the whole app.
        _http = http ?? SharedHttp;
        _apiRoot = apiRoot ?? ApiRoot;
    }

    /// <summary>
    /// Signs requests when set; null for anonymous. Swapped at runtime when the account settings change.
    /// </summary>
    public OAuthTokenProvider? Auth { get; set; }

    /// <summary>The API's root (<c>https://fumbbl.com/api/</c>), one level above the bug endpoints.</summary>
    private Uri ApiBase => new(new Uri(_apiRoot, UriKind.Absolute), "../");

    /// <summary>
    /// Who the configured credentials sign in as: <c>GET oauth/identity</c> for the user id, then
    /// <c>GET coach/get/{id}</c> for the name. Doubles as the check that the credentials work.
    /// </summary>
    /// <exception cref="FumbblApiException">No credentials, a refused sign-in, or no user behind the token.</exception>
    public async Task<SignedInCoach> GetSignedInCoachAsync(CancellationToken cancellationToken = default)
    {
        var auth = Auth ?? throw new FumbblApiException("No OAuth client is set up.");
        var token = await auth.GetTokenAsync(cancellationToken).ConfigureAwait(false);

        var id = await GetJsonAsync<long>(new Uri(ApiBase, "oauth/identity"), token, "oauth/identity", cancellationToken).ConfigureAwait(false);
        if (id <= 0)
        {
            throw new FumbblApiException("The token was issued but belongs to no FUMBBL user.");
        }

        string? name = null;
        try
        {
            var coach = await GetJsonAsync<CoachName>(new Uri(ApiBase, "coach/get/" + id.ToString(CultureInfo.InvariantCulture)), token, "coach/get", cancellationToken).ConfigureAwait(false);
            name = string.IsNullOrWhiteSpace(coach?.Name) ? null : coach.Name.Trim();
        }
        catch (FumbblApiException)
        {
            // The name is a nicety: signed in is signed in.
        }

        return new SignedInCoach(id, name);
    }

    /// <summary>
    /// Web page for a bug, for "open in browser" links. The tracker page routes on the query string
    /// itself (<c>?id/4490</c>), which is the form its own bug list links to.
    /// </summary>
    public static string BugPageUrl(string bugId) =>
        string.Format(CultureInfo.InvariantCulture, "https://fumbbl.com/p/bugs?id/{0}", Uri.EscapeDataString(bugId));

    /// <summary>
    /// The report a link points at, when it is a FUMBBL bug page: the site's own
    /// <c>/p/bugs?id/4530</c>, and the spellings people type by hand (<c>?id=4530</c>, <c>/p/bug</c>,
    /// <c>www.</c>, <c>http</c>). Null for anything else, including other FUMBBL pages.
    /// </summary>
    public static string? BugIdFromUrl(Uri? url)
    {
        if (url is null || !url.IsAbsoluteUri ||
            (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) ||
            !(url.Host.Equals("fumbbl.com", StringComparison.OrdinalIgnoreCase) || url.Host.Equals("www.fumbbl.com", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            url.AbsolutePath + url.Query,
            @"^/p/bugs?(?:/|\?(?:id[/=])?)(\d{1,9})(?:$|[^\w])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// An uploaded image by id — the ids a comment's <c>images</c> lists. The site serves the full
    /// picture here and uses the same address for its own thumbnails, so there is no smaller variant.
    /// </summary>
    public static string ImageUrl(int imageId) =>
        string.Format(CultureInfo.InvariantCulture, "https://fumbbl.com/i/{0}", imageId);

    /// <summary>
    /// <c>POST search</c> with a <c>tag</c> form field. An empty tag returns the full open list,
    /// which is what the API does today — filtering by tag is a later step.
    /// </summary>
    public async Task<IReadOnlyList<BugSummary>> SearchAsync(string? tag, CancellationToken cancellationToken = default)
    {
        var results = await PostAsync<List<BugSummary>>("search", new Dictionary<string, string> { ["tag"] = tag ?? string.Empty }, cancellationToken).ConfigureAwait(false);

        return results ?? (IReadOnlyList<BugSummary>)Array.Empty<BugSummary>();
    }

    /// <summary>
    /// <c>POST details/{id}</c>. Returns the reporter id and fully specified tags, but no report
    /// body — that stays in the search result and in the first comment.
    /// </summary>
    public async Task<BugDetails> GetDetailsAsync(string bugId, CancellationToken cancellationToken = default)
    {
        var details = await PostAsync<BugDetails>("details/" + Uri.EscapeDataString(bugId), EmptyForm, cancellationToken).ConfigureAwait(false);

        return details ?? throw new FumbblApiException($"No details returned for bug {bugId}.");
    }

    /// <summary><c>POST comments/{id}</c>, oldest first. An empty thread comes back as an empty list.</summary>
    public async Task<IReadOnlyList<BugComment>> GetCommentsAsync(string bugId, CancellationToken cancellationToken = default)
    {
        var comments = await PostAsync<List<BugComment>>("comments/" + Uri.EscapeDataString(bugId), EmptyForm, cancellationToken).ConfigureAwait(false);

        return comments ?? (IReadOnlyList<BugComment>)Array.Empty<BugComment>();
    }

    /// <summary>
    /// <c>POST tags</c>: every tag the tracker offers, in one flat list whose names carry their group
    /// ("Action / Blitz", "App / FFB", "Kickoff / Riot"). About 110 entries, so callers filter — the
    /// top bar keeps only the <c>App / *</c> ones.
    /// </summary>
    public async Task<IReadOnlyList<TagDefinition>> GetTagsAsync(CancellationToken cancellationToken = default)
    {
        var tags = await PostAsync<List<TagDefinition>>("tags", EmptyForm, cancellationToken).ConfigureAwait(false);

        return tags ?? (IReadOnlyList<TagDefinition>)Array.Empty<TagDefinition>();
    }

    /// <summary>The statuses <c>setstatus</c> accepts, in the order a report moves through them.</summary>
    public static IReadOnlyList<string> WritableStatuses { get; } = new[] { "new", "needinfo", "accepted", "retest", "closed" };

    /// <summary><c>POST setstatus/{id}/{status}</c>: moves a report to another status. Needs a signed-in account.</summary>
    /// <exception cref="ArgumentException"><paramref name="status"/> isn't one of <see cref="WritableStatuses"/>.</exception>
    /// <exception cref="FumbblApiException">Not signed in, or the API refused.</exception>
    public Task SetStatusAsync(string bugId, string status, CancellationToken cancellationToken = default)
    {
        var key = status.Trim().ToLowerInvariant();
        if (!WritableStatuses.Contains(key))
        {
            throw new ArgumentException($"\"{status}\" isn't a status the tracker accepts.", nameof(status));
        }

        return WriteAsync("setstatus/" + Uri.EscapeDataString(bugId) + "/" + key, EmptyForm, cancellationToken);
    }

    /// <summary>
    /// <c>POST postcomment/{id}</c> with only the tag fields filled: adds and removes tags, which the
    /// tracker records in the thread as an "Added tags: …" note. Tags go by id, comma-separated, the
    /// way the tracker's own page sends them. Needs a signed-in account.
    /// </summary>
    /// <remarks>
    /// <c>newTitle</c> is left out on purpose: the site's page sends the current title there, and
    /// sending it empty could read as "rename to nothing".
    /// </remarks>
    public Task UpdateTagsAsync(string bugId, IReadOnlyCollection<string> addTagIds, IReadOnlyCollection<string> removeTagIds, CancellationToken cancellationToken = default)
    {
        if (addTagIds.Count == 0 && removeTagIds.Count == 0)
        {
            return Task.CompletedTask;
        }

        var form = new Dictionary<string, string>
        {
            ["comment"] = string.Empty,
            ["addTags"] = string.Join(",", addTagIds),
            ["removeTags"] = string.Join(",", removeTagIds),
            ["images"] = string.Empty,
        };

        return WriteAsync("postcomment/" + Uri.EscapeDataString(bugId), form, cancellationToken);
    }

    /// <summary>
    /// <c>POST postcomment/{id}</c> with the comment filled and no tag changes: adds a comment to the
    /// report's thread as the signed-in account. The text is BBCode, as the tracker stores it;
    /// <paramref name="imageIds"/> are pictures already sent with <see cref="UploadImageAsync"/>,
    /// which the tracker attaches to the comment.
    /// </summary>
    /// <exception cref="ArgumentException">Neither text nor pictures.</exception>
    public Task PostCommentAsync(string bugId, string text, IReadOnlyCollection<long>? imageIds = null, CancellationToken cancellationToken = default)
    {
        imageIds ??= Array.Empty<long>();
        if (string.IsNullOrWhiteSpace(text) && imageIds.Count == 0)
        {
            throw new ArgumentException("A comment needs some text or a picture.", nameof(text));
        }

        var form = new Dictionary<string, string>
        {
            ["comment"] = text.Trim(),
            ["addTags"] = string.Empty,
            ["removeTags"] = string.Empty,
            ["images"] = string.Join(",", imageIds.Select(id => id.ToString(CultureInfo.InvariantCulture))),
        };

        return WriteAsync("postcomment/" + Uri.EscapeDataString(bugId), form, cancellationToken);
    }

    /// <summary>
    /// <c>POST postcomment/{id}</c> with a comment and tag changes together, as one entry in the
    /// thread: what marking a report as a duplicate sends. Tags go by id, as in <see cref="UpdateTagsAsync"/>.
    /// </summary>
    /// <exception cref="ArgumentException">No text.</exception>
    public Task PostCommentWithTagsAsync(string bugId, string text, IReadOnlyCollection<string> addTagIds, IReadOnlyCollection<string> removeTagIds, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("The comment needs some text.", nameof(text));
        }

        var form = new Dictionary<string, string>
        {
            ["comment"] = text.Trim(),
            ["addTags"] = string.Join(",", addTagIds),
            ["removeTags"] = string.Join(",", removeTagIds),
            ["images"] = string.Empty,
        };

        return WriteAsync("postcomment/" + Uri.EscapeDataString(bugId), form, cancellationToken);
    }

    /// <summary>
    /// <c>POST image/upload</c> (beside the bug endpoints, under <c>/api/</c>): sends one picture as
    /// the multipart form field <c>qqfile</c>, as the site's own uploader does, and returns the id
    /// FUMBBL gives it. Nothing shows anywhere until a comment lists the id in its <c>images</c>.
    /// Needs a signed-in account.
    /// </summary>
    public async Task<long> UploadImageAsync(byte[] data, string fileName, string contentType, CancellationToken cancellationToken = default)
    {
        if (data.Length == 0)
        {
            throw new ArgumentException("The picture is empty.", nameof(data));
        }

        var address = new Uri(ApiBase, "image/upload");
        var text = await SendWriteAsync("image/upload", async (token, ct) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address);
            var file = new ByteArrayContent(data);
            file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            request.Content = new MultipartFormDataContent { { file, "qqfile", fileName } };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await SendAsync(request, "image/upload", ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return ParseImageId(text) ?? throw new FumbblApiException("FUMBBL didn't say which id the uploaded picture got.");
    }

    /// <summary>The id in an upload's reply: a JSON number, a number in a string, or an object's <c>id</c>.</summary>
    internal static long? ParseImageId(string payload)
    {
        var text = payload.Trim().Trim('"');
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
        {
            return id;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("id", out var field)
                && (field.ValueKind == JsonValueKind.Number ? field.TryGetInt64(out id) : long.TryParse(field.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id))
                && id > 0)
            {
                return id;
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>
    /// A POST that changes something: insists on a token (a write sent anonymously would only be
    /// refused, or worse, half-done), retries once with a fresh token if the first is turned down,
    /// and accepts any reply that isn't one of the API's error shapes — the write endpoints answer
    /// with things like the report id rather than a fixed document.
    /// </summary>
    private Task WriteAsync(string path, IReadOnlyDictionary<string, string> form, CancellationToken cancellationToken) =>
        SendWriteAsync(path, (token, ct) => PostOnceAsync(path, form, token, ct), cancellationToken);

    /// <summary>The checks every write shares, around <paramref name="send"/>; returns the trimmed reply.</summary>
    private async Task<string> SendWriteAsync(string path, Func<string, CancellationToken, Task<(HttpStatusCode Status, string Payload)>> send, CancellationToken cancellationToken)
    {
        var auth = Auth ?? throw new FumbblApiException("Sign in under Settings › Account to make changes.");
        var token = await auth.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        var (status, payload) = await send(token, cancellationToken).ConfigureAwait(false);

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            auth.Invalidate();
            token = await auth.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            (status, payload) = await send(token, cancellationToken).ConfigureAwait(false);
        }

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new FumbblApiException("FUMBBL didn't allow that change for this account.", status);
        }

        if ((int)status is < 200 or > 299)
        {
            throw new FumbblApiException($"{path} failed with HTTP {(int)status}.", status);
        }

        var text = payload.Trim();
        if (ErrorField(text) is { } error)
        {
            throw new FumbblApiException("FUMBBL refused the change: " + error, status);
        }

        if (text.StartsWith('"'))
        {
            string message;
            try
            {
                message = JsonSerializer.Deserialize<string>(text) ?? string.Empty;
            }
            catch (JsonException)
            {
                message = text.Trim('"');
            }

            if (message.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
            {
                throw new FumbblApiException("FUMBBL refused the change: " + message, status);
            }
        }

        if (text.StartsWith('<'))
        {
            throw new FumbblApiException($"The bug API replied with an HTML page instead of confirming the change ({path}).", status);
        }

        return text;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            BaseAddress = new Uri(ApiRoot),
            Timeout = TimeSpan.FromSeconds(30),
        };

        client.DefaultRequestHeaders.UserAgent.ParseAdd("BugManager/0.1 (WinUI 3 desktop app)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        return client;
    }

    /// <summary>A bearer token for a read, or null to go anonymous when none can be had.</summary>
    private async Task<string?> TryGetTokenAsync(CancellationToken cancellationToken)
    {
        if (Auth is not { } auth)
        {
            return null;
        }

        try
        {
            return await auth.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (FumbblApiException)
        {
            return null; // the account panel reports sign-in problems; the board carries on without
        }
    }

    private async Task<T?> GetJsonAsync<T>(Uri address, string token, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var (status, payload) = await SendAsync(request, path, cancellationToken).ConfigureAwait(false);

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            Auth?.Invalidate();
            throw new FumbblApiException("FUMBBL turned the token down. Check the client id and secret.", status);
        }

        if ((int)status is < 200 or > 299)
        {
            throw new FumbblApiException($"{path} failed with HTTP {(int)status}.", status);
        }

        // The wider API's error channel is an object rather than the bug API's bare string.
        if (ErrorField(payload) is { } error)
        {
            throw new FumbblApiException($"FUMBBL refused {path}: {error}", status);
        }

        return Deserialize<T>(payload, path, status);
    }

    private async Task<(HttpStatusCode Status, string Payload)> SendAsync(HttpRequestMessage request, string path, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // the caller asked for this
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            var reason = ex is TaskCanceledException ? "fumbbl.com took too long to answer" : ex.Message;
            throw new FumbblApiException($"Couldn't reach the bug API ({path}): {reason}", inner: ex);
        }
    }

    private async Task<T?> PostAsync<T>(string path, IReadOnlyDictionary<string, string> form, CancellationToken cancellationToken)
    {
        var token = await TryGetTokenAsync(cancellationToken).ConfigureAwait(false);
        var (statusCode, payload) = await PostOnceAsync(path, form, token, cancellationToken).ConfigureAwait(false);

        // A token the API no longer accepts: fetch a fresh one and try once more, then anonymously.
        if (token is not null && statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            Auth?.Invalidate();
            token = await TryGetTokenAsync(cancellationToken).ConfigureAwait(false);
            (statusCode, payload) = await PostOnceAsync(path, form, token, cancellationToken).ConfigureAwait(false);
        }

        // The API reports its own errors as HTTP 200, so any other status is the server (or something
        // in front of it) failing. Checking only 401/403/404 let a 500 with an empty body read as
        // "no reports".
        if ((int)statusCode is < 200 or > 299)
        {
            throw new FumbblApiException($"{path} failed with HTTP {(int)statusCode}.", statusCode);
        }

        return Deserialize<T>(payload, path, statusCode);
    }

    private async Task<(HttpStatusCode Status, string Payload)> PostOnceAsync(string path, IReadOnlyDictionary<string, string> form, string? token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_apiRoot + path, UriKind.Absolute));
        request.Content = new FormUrlEncodedContent(form);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await SendAsync(request, path, cancellationToken).ConfigureAwait(false);
    }

    private static T? Deserialize<T>(string payload, string path, HttpStatusCode statusCode)
    {
        var text = payload.Trim();

        if (text.Length == 0)
        {
            return default; // treated as "nothing to show" by the callers
        }

        if (text[0] == '"')
        {
            // The API's own error channel: a bare JSON string. Decoded as JSON so every escape
            // (é, \/, \t, ...) reads as the character it stands for.
            string message;
            try
            {
                message = (JsonSerializer.Deserialize<string>(text) ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ');
            }
            catch (JsonException)
            {
                message = text.Trim('"');
            }

            throw new FumbblApiException(
                message.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)
                    ? "The bug API reported: " + message
                    : $"The bug API sent an unexpected reply for {path}: {Shorten(message)}",
                statusCode);
        }

        if (text[0] == '<')
        {
            throw new FumbblApiException(
                $"The bug API replied with an HTML page instead of JSON ({path}) — likely a bot check or a server error page.",
                statusCode);
        }

        try
        {
            return JsonSerializer.Deserialize<T?>(text, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException or FormatException or OverflowException)
        {
            // Not only JsonException: a converter meeting a shape it can't read throws the others,
            // and those must still surface as an API error rather than escape the view model.
            throw new FumbblApiException(
                $"Couldn't read the reply from {path}: {ex.Message}. It began with \"{Shorten(text)}\".",
                statusCode,
                ex);
        }
    }

    /// <summary>The <c>error</c> of a <c>{"error": "…"}</c> reply, or null for anything else.</summary>
    private static string? ErrorField(string payload)
    {
        var text = payload.TrimStart();
        if (!text.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Shorten(string text) =>
        text.Length <= 120 ? text : text[..120] + "…";
}

/// <summary>Who the OAuth client signs in as.</summary>
public sealed record SignedInCoach(long Id, string? Name)
{
    /// <summary>The coach's name, or their id when the name couldn't be looked up.</summary>
    public string DisplayName => Name ?? "coach #" + Id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The part of <c>coach/get</c>'s reply the account panel uses.</summary>
internal sealed class CoachName
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }
}
