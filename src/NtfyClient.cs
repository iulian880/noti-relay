using System.Net;
using System.Net.Http;
using System.Text;

namespace NotiRelay;

/// <summary>ntfy.sh answered 429, possibly saying how long to wait.</summary>
public sealed class NtfyRateLimitException(TimeSpan? retryAfter)
    : HttpRequestException("ntfy.sh rate limit reached.", null, HttpStatusCode.TooManyRequests)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed class NtfyClient
{
    /// <summary>
    /// The connection to ntfy.sh. An unused connection is dropped after 20 s: reusing one from
    /// before a network change or sleep would hang until the 15 s timeout.
    /// </summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        DefaultProxyCredentials = CredentialCache.DefaultCredentials,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private readonly string _topic;
    private readonly HttpClient _httpClient;

    public NtfyClient(string topic, HttpClient httpClient)
    {
        _topic = topic;
        _httpClient = httpClient;
    }

    public async Task SendMessageAsync(
        string message,
        string title = "Microsoft Teams",
        string priority = "high",
        CancellationToken cancellationToken = default)
    {
        string url =
            "https://ntfy.sh/" + Uri.EscapeDataString(_topic);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            url);

        request.Content = new StringContent(
            message,
            Encoding.UTF8,
            "text/plain");

        request.Headers.TryAddWithoutValidation(
            "Title",
            EncodeHeaderValue(title));
        request.Headers.TryAddWithoutValidation("Priority", priority);

        using HttpResponseMessage response =
            await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new NtfyRateLimitException(RetryAfter(response));

        response.EnsureSuccessStatusCode();
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => null
        };

    // HttpClient rejects non-ASCII header values (e.g. a sender name with
    // diacritics), which made every delivery attempt fail. ntfy accepts
    // RFC 2047 encoded-words, so non-ASCII values are sent that way.
    private static string EncodeHeaderValue(string value)
    {
        if (value.All(c => c >= 0x20 && c < 0x7F))
            return value;

        return "=?UTF-8?B?" +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) +
            "?=";
    }

    public Task SendSyntheticTestAsync(
        CancellationToken cancellationToken = default)
    {
        return SendMessageAsync(
            "Test reușit! NotiRelay comunică cu ntfy.",
            "NOTIRELAY TEST",
            "high",
            cancellationToken);
    }
}
