using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using NotiRelay;
using Xunit;

/// <summary>The real queue and worker against a stand-in for ntfy.sh.</summary>
public sealed class DeliveryWorkerTests : IAsyncLifetime
{
    private readonly TempFolder _folder = new();
    private readonly PlainProtection _protection = new();
    private readonly SendingGate _gate = new();
    private readonly List<string> _log = [];
    private DeliveryWorker? _worker;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_worker is not null)
            await _worker.StopAsync();
        _folder.Dispose();
    }

    private DeliveryQueue OpenQueue() => new(_folder.Path, _protection);

    private DeliveryWorker Start(DeliveryQueue queue, FakeNtfy ntfy, DeliveryOutage? outage = null)
    {
        _worker = new DeliveryWorker(queue, new HttpClient(ntfy), Log, _gate, outage ?? QuickOutage());
        _worker.Start();
        return _worker;
    }

    private static DeliveryOutage QuickOutage() =>
        new(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));

    private void Log(string line)
    {
        lock (_log)
            _log.Add(line);
    }

    private static Task<bool> Add(DeliveryQueue queue, string id, string text = "", string topic = "topic") =>
        queue.EnqueueAsync(id, text.Length > 0 ? text : "text " + id, "Ana", "high", topic);

    // ntfy accepts a message a moment before the queue records it.
    private static Task<bool> Pending(DeliveryQueue queue, int count) =>
        Eventually.True(() => queue.GetPendingCountAsync().Result == count);

    [Fact]
    public async Task NewNotification_GoesOut_WhileOldOnesWaitForTheLaunchAnswer()
    {
        await Add(OpenQueue(), "old");
        DeliveryQueue queue = OpenQueue();
        var ntfy = new FakeNtfy();
        Start(queue, ntfy);

        await Add(queue, "new");

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 1, 2));
        Assert.Equal("text new", ntfy.Accepted[0].Body);
        await Task.Delay(100);
        Assert.Single(ntfy.Accepted);

        await queue.ReleaseHeldAsync();

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 2, 2));
        Assert.Equal("text old", ntfy.Accepted[1].Body);
    }

    [Fact]
    public async Task AfterALongOutage_EverythingGoesOutAtOnce()
    {
        bool online = false;
        var ntfy = new FakeNtfy(_ => Volatile.Read(ref online) ? null : throw new HttpRequestException("no network"));
        DeliveryQueue queue = OpenQueue();
        Start(queue, ntfy);
        await Add(queue, "a");
        await Add(queue, "b");

        // Enough failed attempts for the old per-item pause to have reached 5 minutes.
        Assert.True(await Eventually.True(() => ntfy.Requests >= 10));
        Volatile.Write(ref online, true);

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 2, 1));
        Assert.True(await Pending(queue, 0));
    }

    [Fact]
    public async Task NetworkChange_EndsTheOutagePause()
    {
        bool online = false;
        var ntfy = new FakeNtfy(_ => Volatile.Read(ref online) ? null : throw new HttpRequestException("no network"));
        DeliveryQueue queue = OpenQueue();
        DeliveryWorker worker = Start(
            queue, ntfy, new DeliveryOutage(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10)));
        await Add(queue, "a");
        Assert.True(await Eventually.True(() => ntfy.Requests == 1));
        await Task.Delay(50);

        Volatile.Write(ref online, true);
        worker.ConnectionMayBeBack();

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 1, 1));
    }

    // ntfy counts the daily limit per internet connection, so another network may have some left.
    [Fact]
    public async Task NetworkChange_EndsTheWaitForTheDailyLimit()
    {
        int refusals = 1;
        var ntfy = new FakeNtfy(_ =>
        {
            if (Interlocked.Decrement(ref refusals) < 0)
                return null;
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(6));
            return limited;
        });
        DeliveryQueue queue = OpenQueue();
        DeliveryWorker worker = Start(queue, ntfy);
        await Add(queue, "a");
        Assert.True(await Eventually.True(() => ntfy.Requests == 1));
        Assert.True(await Eventually.True(
            () => worker.GetActivityAsync(CancellationToken.None).Result is { CanRetryTransport: true }, 1));

        worker.ConnectionMayBeBack();

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 1, 1));
    }

    // Lost, back for a moment, lost again: still the network, not the notification.
    [Fact]
    public async Task UnstableConnection_DoesNotGiveANotificationAPauseOfItsOwn()
    {
        bool stable = false;
        var ntfy = new FakeNtfy(body => body == "text a" && !Volatile.Read(ref stable)
            ? throw new HttpRequestException("no network")
            : null);
        DeliveryQueue queue = OpenQueue();
        await Add(queue, "a");
        await Add(queue, "b");
        await queue.ReleaseHeldAsync();
        DeliveryWorker worker = Start(queue, ntfy);

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 1 && ntfy.Requests >= 4));
        Volatile.Write(ref stable, true);
        worker.ConnectionMayBeBack();

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 2, 1));
    }

    [Fact]
    public async Task ANotificationThatAlwaysFails_DoesNotBlockTheOthers()
    {
        var ntfy = new FakeNtfy(body => body.Contains("bad")
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : null);
        DeliveryQueue queue = OpenQueue();
        await Add(queue, "1", "bad");
        for (int i = 2; i <= 6; i++)
            await Add(queue, i.ToString());

        Start(queue, ntfy);

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 5, 3));
        await Add(queue, "later");
        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 6, 1));
        Assert.True(await Pending(queue, 1));

        // The bad one now waits for its own retry (5 s) instead of being tried over and over.
        int requests = ntfy.Requests;
        await Task.Delay(400);
        Assert.InRange(ntfy.Requests - requests, 0, 1);
    }

    [Fact]
    public async Task Backlog_IsJoinedIntoFewMessages_WithNothingLost()
    {
        DeliveryQueue queue = OpenQueue();
        for (int i = 0; i < 140; i++)
            await Add(queue, i.ToString(), $"message number {i:000} with an ordinary length of text");
        var ntfy = new FakeNtfy();

        Start(queue, ntfy);

        Assert.True(await Pending(queue, 0));
        Assert.InRange(ntfy.Requests, 1, 10 + DeliveryBatch.BacklogSize);
        string all = string.Join('\n', ntfy.Accepted.Select(message => message.Body));
        for (int i = 0; i < 140; i++)
            Assert.Contains($"message number {i:000} ", all);
        Assert.All(ntfy.Accepted, message =>
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(message.Body) <= 4096));
    }

    [Fact]
    public async Task RateLimit_WaitsAsLongAsNtfyAsks_ThenJoinsWhatWaits()
    {
        int refusals = 1;
        var ntfy = new FakeNtfy(_ =>
        {
            if (Interlocked.Decrement(ref refusals) < 0)
                return null;
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return limited;
        });
        DeliveryQueue queue = OpenQueue();
        for (int i = 0; i < 5; i++)
            await Add(queue, i.ToString());
        DateTime start = DateTime.UtcNow;

        Start(queue, ntfy);

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 1, 3));
        Assert.InRange((ntfy.Accepted[0].AtUtc - start).TotalSeconds, 0.9, 2.5);
        Assert.Equal("Ana (5)", ntfy.Accepted[0].Title);
        Assert.True(await Pending(queue, 0));
    }

    [Fact]
    public async Task RefusedJoinedMessage_IsSentOneByOne()
    {
        var ntfy = new FakeNtfy(body => body.Contains("bad")
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            : null);
        DeliveryQueue queue = OpenQueue();
        for (int i = 0; i < 12; i++)
            await Add(queue, i.ToString(), i == 4 ? "bad" : "");

        Start(queue, ntfy);

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 11, 3));
        Assert.True(await Pending(queue, 1));
    }

    [Fact]
    public async Task StopSending_HoldsEverything_UntilResumed()
    {
        var ntfy = new FakeNtfy();
        DeliveryQueue queue = OpenQueue();
        _gate.Close();
        Start(queue, ntfy);
        await Add(queue, "a");
        await Task.Delay(150);
        Assert.Equal(0, ntfy.Requests);

        _gate.Open();

        Assert.True(await Eventually.True(() => ntfy.Accepted.Length == 1, 1));
    }

    [Fact]
    public async Task FailedSave_LeavesTheQueueAsItWas()
    {
        DeliveryQueue queue = OpenQueue();
        await Add(queue, "a");
        _protection.FailWrites = true;

        await Assert.ThrowsAsync<IOException>(() => Add(queue, "b"));
        await Assert.ThrowsAsync<IOException>(() => queue.MarkSentAsync("a"));
        _protection.FailWrites = false;

        Assert.Equal(["a"], (await queue.GetPendingSnapshotAsync()).Ids);
        Assert.Equal(["a"], (await OpenQueue().GetPendingSnapshotAsync()).Ids);
    }

    [Fact]
    public async Task UnreadableQueue_IsKeptAside()
    {
        File.WriteAllText(Path.Combine(_folder.Path, "delivery-queue.dat"), "not a queue");

        DeliveryQueue queue = OpenQueue();

        Assert.NotNull(queue.RecoveryWarning);
        Assert.Equal(0, await queue.GetPendingCountAsync());
        Assert.Single(Directory.GetFiles(_folder.Path, "*.unreadable-*"));
    }
}
