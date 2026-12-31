using System.Net;
using System.Net.Http;
using NotiRelay;

/// <summary>Stores plain bytes, so storage tests run on any OS. Can refuse to write.</summary>
internal sealed class PlainProtection : IByteProtection
{
    public bool FailWrites { get; set; }

    public byte[] Protect(byte[] plain) =>
        FailWrites ? throw new IOException("Disk full") : plain.ToArray();

    public byte[] Unprotect(byte[] encrypted) => encrypted;
}

internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("notirelay-tests-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}

/// <summary>Stands in for ntfy.sh: records what was accepted and answers as the test decides.</summary>
internal sealed class FakeNtfy(Func<string, HttpResponseMessage?>? answer = null) : HttpMessageHandler
{
    private readonly List<(string Title, string Body, string Priority, DateTime AtUtc)> _accepted = [];
    private int _requests;

    public int Requests => Volatile.Read(ref _requests);

    public (string Title, string Body, string Priority, DateTime AtUtc)[] Accepted
    {
        get
        {
            lock (_accepted)
                return _accepted.ToArray();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = await request.Content!.ReadAsStringAsync(cancellationToken);
        Interlocked.Increment(ref _requests);

        if (answer?.Invoke(body) is { } refusal)
            return refusal;

        lock (_accepted)
        {
            _accepted.Add((
                string.Concat(request.Headers.GetValues("Title")), body,
                string.Concat(request.Headers.GetValues("Priority")), DateTime.UtcNow));
        }

        return new HttpResponseMessage(HttpStatusCode.OK);
    }
}

internal static class Eventually
{
    /// <summary>Waits until the condition holds; false after the timeout.</summary>
    public static async Task<bool> True(Func<bool> condition, double seconds = 5)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(seconds);

        while (!condition())
        {
            if (DateTime.UtcNow > end)
                return false;

            await Task.Delay(10);
        }

        return true;
    }
}
