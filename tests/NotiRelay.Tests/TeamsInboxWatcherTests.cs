using System.Text.Json;
using NotiRelay;
using Xunit;

/// <summary>The real inbox watcher on a temporary folder.</summary>
public sealed class TeamsInboxWatcherTests : IAsyncLifetime
{
    private readonly TempFolder _inbox = new();
    private readonly TempFolder _state = new();
    private readonly PlainProtection _protection = new();
    private readonly PlainProtection _watcherProtection = new();
    private readonly DeliveryQueue _queue;
    private TeamsInboxWatcher? _watcher;

    public TeamsInboxWatcherTests() => _queue = new DeliveryQueue(_state.Path, _protection);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_watcher is not null)
            await _watcher.StopAsync();
        _inbox.Dispose();
        _state.Dispose();
    }

    private async Task Start(Func<string, Task<string>>? read = null)
    {
        _watcher = new TeamsInboxWatcher(_state.Path, _watcherProtection, _queue, () => "topic", _ => { })
        {
            ReadFile = read ?? (path => File.ReadAllTextAsync(path)),
            ReadTimeout = TimeSpan.FromMilliseconds(200)
        };
        await _watcher.StartAsync(_inbox.Path);
    }

    private static string Json(string id, DateTimeOffset? sent = null) => JsonSerializer.Serialize(new
    {
        message = new
        {
            id,
            chatId = "chat",
            createdDateTime = sent ?? DateTimeOffset.UtcNow.AddSeconds(1),
            from = new { user = new { displayName = "Ana" } },
            body = new { contentType = "text", content = "text " + id }
        }
    });

    private string FilePath(string id) => Path.Combine(_inbox.Path, id + ".json");

    private void Write(string id) => File.WriteAllText(FilePath(id), Json(id));

    private IReadOnlyList<string> Queued() => _queue.GetPendingSnapshotAsync().Result.Ids;

    [Fact]
    public async Task NewFile_IsQueuedWithinASecondOrSo_AndOnlyOnce()
    {
        await Start();

        Write("a");

        Assert.True(await Eventually.True(() => Queued().Count == 1, 2));
        File.SetLastWriteTimeUtc(FilePath("a"), DateTime.UtcNow.AddSeconds(5));
        await Task.Delay(700);
        Assert.Equal(["teams:chat:a"], Queued());
    }

    [Fact]
    public async Task FileLockedByOneDrive_IsRetriedWithinSeconds()
    {
        await Start();
        using (var writing = new FileStream(FilePath("a"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            writing.Write(System.Text.Encoding.UTF8.GetBytes(Json("a")));
            writing.Flush();
            await Task.Delay(600);
            Assert.Empty(Queued());
        }

        Assert.True(await Eventually.True(() => Queued().Count == 1, 3));
    }

    [Fact]
    public async Task FileThatIsStillDownloading_DoesNotHoldBackTheOthers()
    {
        var download = new TaskCompletionSource<string>();
        await Start(path => path.EndsWith("slow.json") ? download.Task : File.ReadAllTextAsync(path));

        Write("slow");
        await Task.Delay(100);
        Write("b");

        Assert.True(await Eventually.True(() => Queued().Contains("teams:chat:b"), 3));
        Assert.DoesNotContain("teams:chat:slow", Queued());

        download.SetResult(Json("slow"));
        Assert.True(await Eventually.True(() => Queued().Contains("teams:chat:slow"), 5));
    }

    [Fact]
    public async Task WhenTheListOfHandledMessagesCannotBeSaved_NothingIsSentTwice()
    {
        await Start();
        _watcherProtection.FailWrites = true;

        Write("a");
        Assert.True(await Eventually.True(() => Queued().Count == 1, 2));
        await _queue.MarkSentAsync("teams:chat:a");

        // Long enough for the first two retries (0.5 s and 1 s).
        await Task.Delay(1900);
        Assert.Empty(Queued());

        // Saved once the file can be written again, so a restart does not offer it either.
        _watcherProtection.FailWrites = false;
        Write("b");
        Assert.True(await Eventually.True(
            () => new ProcessedMessages(_state.Path, new PlainProtection()).Contains("chat:a"), 3));
    }

    [Fact]
    public async Task AfterARestart_NothingIsQueuedTwice()
    {
        await Start();
        Write("a");
        Assert.True(await Eventually.True(() => Queued().Count == 1, 2));
        await _watcher!.StopAsync();
        await _queue.MarkSentAsync("teams:chat:a");

        await Start();
        await Task.Delay(700);

        Assert.Empty(Queued());
        Assert.Empty(_watcher!.UndecidedHeld());
    }
}
