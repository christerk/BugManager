using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BugManager.Services;

/// <summary>
/// Gets bearer tokens from FUMBBL with the OAuth2 client-credentials grant, and keeps the current one
/// until shortly before it expires.
/// </summary>
/// <remarks>
/// <para>
/// The request is the one FUMBBL documents: <c>POST</c> to the token endpoint with
/// <c>Authorization: Basic base64(client_id:client_secret)</c> and a form body of
/// <c>grant_type=client_credentials</c>. The reply is <c>{"access_token", "token_type", "expires_in"}</c>
/// on success and, like the rest of the API, HTTP 200 with <c>{"error": "Authorization failed"}</c>
/// when it isn't.
/// </para>
/// <para>
/// Tokens are never written anywhere: they live in this object and die with the app. Only the client
/// credentials are kept, in <see cref="ICredentialStore"/>.
/// </para>
/// </remarks>
public sealed class OAuthTokenProvider
{
    /// <summary>FUMBBL's token endpoint, the default for <see cref="UserSettings.TokenEndpoint"/>.</summary>
    public const string DefaultTokenEndpoint = "https://fumbbl.com/api/oauth/token";

    /// <summary>A token this close to expiry is replaced rather than used, so it can't lapse mid-request.</summary>
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);

    /// <summary>Lifetime assumed when the endpoint doesn't say; short, so a wrong guess costs one refetch.</summary>
    private static readonly TimeSpan AssumedLifetime = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _token;
    private DateTimeOffset _expires;

    public OAuthTokenProvider(OAuthClientCredentials credentials, string? tokenEndpoint = null, HttpClient? http = null, Func<DateTimeOffset>? clock = null)
    {
        Credentials = credentials;
        TokenEndpoint = NormalizeEndpoint(tokenEndpoint);
        _http = http ?? SharedHttp.Value;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    private static readonly Lazy<HttpClient> SharedHttp = new(() =>
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BugManager/0.1 (WinUI 3 desktop app)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    });

    public OAuthClientCredentials Credentials { get; }

    public string TokenEndpoint { get; }

    /// <summary>The blank-means-default rule for the endpoint setting.</summary>
    public static string NormalizeEndpoint(string? endpoint) =>
        string.IsNullOrWhiteSpace(endpoint) ? DefaultTokenEndpoint : endpoint.Trim();

    /// <summary>
    /// Whether <paramref name="endpoint"/> is somewhere a secret may be sent: an absolute https address,
    /// or http to this machine for testing. Anything else would put the secret on the wire in clear.
    /// </summary>
    public static bool IsAcceptableEndpoint(string? endpoint, out string? problem)
    {
        var text = NormalizeEndpoint(endpoint);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            problem = "The token endpoint isn't a valid address.";
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        {
            problem = null;
            return true;
        }

        problem = "The token endpoint must use https, so the client secret isn't sent unencrypted.";
        return false;
    }

    /// <summary>A valid token, fetching a new one when there is none or it is about to expire.</summary>
    /// <exception cref="FumbblApiException">The endpoint couldn't be reached or refused the credentials.</exception>
    public async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is not null && _clock() < _expires - ExpiryMargin)
            {
                return _token;
            }

            var (token, lifetime) = await RequestTokenAsync(cancellationToken).ConfigureAwait(false);
            _token = token;
            _expires = _clock() + lifetime;
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the current token, e.g. after the API turned it down, so the next call fetches a fresh one.</summary>
    public void Invalidate()
    {
        _token = null;
    }

    private async Task<(string Token, TimeSpan Lifetime)> RequestTokenAsync(CancellationToken cancellationToken)
    {
        if (!IsAcceptableEndpoint(TokenEndpoint, out var problem))
        {
            throw new FumbblApiException(problem!);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(Credentials.ClientId + ":" + Credentials.ClientSecret));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" });

        string payload;
        HttpStatusCode status;
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            status = response.StatusCode;
            payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            var reason = ex is TaskCanceledException ? "it took too long to answer" : ex.Message;
            throw new FumbblApiException("Couldn't reach the token endpoint: " + reason, inner: ex);
        }

        TokenReply? reply = null;
        string? error = null;
        try
        {
            var text = payload.Trim();
            if (text.StartsWith('"'))
            {
                error = JsonSerializer.Deserialize<string>(text);
            }
            else if (text.StartsWith('{'))
            {
                reply = JsonSerializer.Deserialize<TokenReply>(text);
                error = reply?.Error ?? reply?.ErrorDescription;
            }
        }
        catch (JsonException)
        {
            // Falls through to the shape check below.
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            throw new FumbblApiException("Sign-in was refused: " + error.Trim() + ". Check the client id and secret.", status);
        }

        if ((int)status is < 200 or > 299)
        {
            throw new FumbblApiException($"The token endpoint failed with HTTP {(int)status}.", status);
        }

        if (string.IsNullOrWhiteSpace(reply?.AccessToken))
        {
            throw new FumbblApiException("The token endpoint answered without an access token.", status);
        }

        if (reply.TokenType is { Length: > 0 } type && !type.Equals("bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw new FumbblApiException($"The token endpoint issued a \"{type}\" token; only bearer tokens are supported.", status);
        }

        var lifetime = reply.ExpiresIn is > 0 ? TimeSpan.FromSeconds(reply.ExpiresIn.Value) : AssumedLifetime;
        return (reply.AccessToken, lifetime);
    }

    private sealed class TokenReply
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; init; }

        [JsonPropertyName("token_type")]
        public string? TokenType { get; init; }

        [JsonPropertyName("expires_in")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long? ExpiresIn { get; init; }

        [JsonPropertyName("error")]
        public string? Error { get; init; }

        [JsonPropertyName("error_description")]
        public string? ErrorDescription { get; init; }
    }
}
