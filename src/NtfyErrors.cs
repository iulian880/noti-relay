using System.Net;
using System.Net.Http;

namespace NotiRelay;

/// <summary>
/// Turns delivery exceptions into a reason a person can act on, and says whether the
/// failure is about ntfy.sh as a whole (an outage: every queued item would fail the same
/// way) or about one request. Messages never contain the topic.
/// </summary>
public static class NtfyErrors
{
    public static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException or TimeoutException =>
            "ntfy.sh did not answer within 15 seconds",
        HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } =>
            "the network proxy asked for sign-in (407)",
        HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError, StatusCode: { } status } =>
            $"the network proxy refused the connection ({(int)status} {status})",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } =>
            "ntfy.sh rate limit reached (429)",
        HttpRequestException { StatusCode: { } status } =>
            $"ntfy.sh answered {(int)status} ({status})",
        HttpRequestException http =>
            "could not reach ntfy.sh: " + Detail(http),
        _ => ex.GetType().Name + ": " + ex.Message
    };

    /// <summary>ntfy.sh is asking to slow down (429); the message itself is fine.</summary>
    public static bool IsRateLimit(Exception ex) =>
        ex is HttpRequestException
        {
            StatusCode: HttpStatusCode.TooManyRequests,
            HttpRequestError: not HttpRequestError.ProxyTunnelError
        };

    public static bool IsOutage(Exception ex) => ex switch
    {
        TaskCanceledException or TimeoutException => true,
        HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => true,
        HttpRequestException { StatusCode: { } status } => !IsRequestSpecific(status),
        HttpRequestException => true,
        _ => false
    };

    /// <summary>There was no connection to ntfy.sh, so it never saw the message.</summary>
    public static bool IsUnreachable(Exception ex) => ex is
        HttpRequestException { StatusCode: null } or
        HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError };

    // The response can depend on the message or its topic. Other topics may still work.
    private static bool IsRequestSpecific(HttpStatusCode status) =>
        status is HttpStatusCode.BadRequest
            or HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound
            or HttpStatusCode.RequestEntityTooLarge
            or HttpStatusCode.RequestUriTooLong
            or HttpStatusCode.UnprocessableEntity;

    // TLS failures put the useful part in the inner exception.
    private static string Detail(HttpRequestException http) =>
        http.InnerException is { } inner &&
        http.Message.Contains("inner exception", StringComparison.OrdinalIgnoreCase)
            ? inner.Message
            : http.Message;
}
