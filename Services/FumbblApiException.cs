using System.Net;

namespace BugManager.Services;

/// <summary>
/// Anything that goes wrong while talking to the FUMBBL bug API: transport failures, non-2xx
/// responses, and the API's own <c>Error:n ...</c> payloads (which arrive as HTTP 200 JSON
/// strings, so they cannot be detected from the status code alone).
/// </summary>
public sealed class FumbblApiException : Exception
{
    public FumbblApiException(string message, HttpStatusCode? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    /// <summary>HTTP status, when the failure came from a response.</summary>
    public HttpStatusCode? StatusCode { get; }
}
