using System.Text.Json;
using NotiRelay;
using Xunit;

public sealed class TeamsInboxStartupTests : IDisposable
{
    private static readonly DateTimeOffset LaunchTime =
        new(2026, 12, 13, 9, 0, 0, TimeSpan.FromHours(2));

    private readonly string _inbox = Path.Combine(
        Path.GetTempPath(), "notirelay-inbox-tests-" + Guid.NewGuid().ToString("N"));

    public TeamsInboxStartupTests() => Directory.CreateDirectory(_inbox);

    public void Dispose() => Directory.Delete(_inbox, recursive: true);

    [Fact]
    public void Scan_RemovesMessagesBeforeThe48HourCutoff()
    {
        string old = WriteMessage("old.json", LaunchTime.AddDays(-2).AddSeconds(-1), LaunchTime);
        string cutoff = WriteMessage("cutoff.json", LaunchTime.AddDays(-2), LaunchTime);
        string recent = WriteMessage("recent.json", LaunchTime.AddHours(-2), LaunchTime.AddDays(-5));

        TeamsInboxStartupResult result = TeamsInboxStartup.Scan(_inbox, LaunchTime, collectRecentMessages: true);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(cutoff));
        Assert.True(File.Exists(recent));
        Assert.Equal(1, result.RemovedFiles);
        Assert.Equal(new[] { "cutoff.json", "recent.json" },
            result.RecentMessages.Select(file => file.FileName).OrderBy(name => name));
    }

    [Fact]
    public void Scan_UsesFileWriteTimeForRecognizedMessagesWithNoTimestamp()
    {
        string old = WriteMessage("old.json", null, LaunchTime.AddHours(-49));
        string recent = WriteMessage("recent.json", null, LaunchTime.AddHours(-47));

        TeamsInboxStartupResult result = TeamsInboxStartup.Scan(_inbox, LaunchTime, collectRecentMessages: false);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.Equal(1, result.RemovedFiles);
        Assert.Empty(result.RecentMessages);
    }

    [Fact]
    public void Scan_LeavesUnrecognizedAndIncompleteFilesAndSubfolders()
    {
        DateTimeOffset old = LaunchTime.AddDays(-7);
        string unrelated = WriteFile("settings.json", """{"retention":7}""", old);
        string incomplete = WriteFile("syncing.json", """{"message":""", old);
        string notJson = WriteMessage("message.json.tmp", old, old);
        Directory.CreateDirectory(Path.Combine(_inbox, "archive"));
        string nested = WriteMessage(Path.Combine("archive", "old.json"), old, old);

        TeamsInboxStartupResult result = TeamsInboxStartup.Scan(_inbox, LaunchTime, collectRecentMessages: true);

        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(incomplete));
        Assert.True(File.Exists(notJson));
        Assert.True(File.Exists(nested));
        Assert.Equal(0, result.RemovedFiles);
        Assert.Empty(result.RecentMessages);
    }

    [Fact]
    public void Scan_ContinuesWhenAnOldFileIsLocked()
    {
        DateTimeOffset old = LaunchTime.AddDays(-3);
        string locked = WriteMessage("locked.json", old, old);
        string available = WriteMessage("available.json", old, old);
        using var stream = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        TeamsInboxStartupResult result = TeamsInboxStartup.Scan(_inbox, LaunchTime, collectRecentMessages: false);

        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(available));
        Assert.Equal(1, result.RemovedFiles);
        Assert.Equal(1, result.UnavailableFiles);
    }

    [Fact]
    public void Scan_RemovesOldRecognizedMessagesWithoutForwardableText()
    {
        string old = WriteMessage("system-event.json", LaunchTime.AddDays(-3), LaunchTime, "");

        TeamsInboxStartupResult result = TeamsInboxStartup.Scan(_inbox, LaunchTime, collectRecentMessages: true);

        Assert.False(File.Exists(old));
        Assert.Equal(1, result.RemovedFiles);
        Assert.Empty(result.RecentMessages);
    }

    private string WriteMessage(
        string name,
        DateTimeOffset? sent,
        DateTimeOffset written,
        string body = "Synthetic Teams message") =>
        WriteFile(name, JsonSerializer.Serialize(new
        {
            message = new
            {
                id = name,
                chatId = "test-chat",
                createdDateTime = sent,
                body = new { contentType = "text", content = body }
            }
        }), written);

    private string WriteFile(string name, string content, DateTimeOffset written)
    {
        string path = Path.Combine(_inbox, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, written.UtcDateTime);
        return path;
    }
}
