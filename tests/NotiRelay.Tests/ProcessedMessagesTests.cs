using System.Text.Json;
using NotiRelay;
using Xunit;

public sealed class ProcessedMessagesTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 31, 9, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();
    private readonly PlainProtection _protection = new();

    public void Dispose() => _folder.Dispose();

    private ProcessedMessages Open() => new(_folder.Path, _protection);

    private string FilePath => Path.Combine(_folder.Path, "teams-processed.dat");

    [Fact]
    public void KeysSurviveARestart_ForAWeek()
    {
        Open().Add(["a"], T0);
        Open().Add(["b"], T0.AddDays(6));
        Assert.True(Open().Contains("a"));

        Open().Add(["c"], T0.AddDays(8));

        Assert.Equal(["b", "c"], Open().Keys.Order());
    }

    [Fact]
    public void TheListFromOlderVersions_IsKept()
    {
        File.WriteAllText(FilePath, JsonSerializer.Serialize(new[] { "a", "b" }));

        ProcessedMessages processed = Open();
        processed.Add(["c"], DateTimeOffset.UtcNow);

        Assert.Null(processed.RecoveryWarning);
        Assert.Equal(["a", "b", "c"], Open().Keys.Order());
    }

    [Fact]
    public void FailedSave_RecordsNothing()
    {
        ProcessedMessages processed = Open();
        _protection.FailWrites = true;

        Assert.Throws<IOException>(() => processed.Add(["a"], T0));

        Assert.False(processed.Contains("a"));
    }

    [Fact]
    public void UnreadableFile_IsKeptAside()
    {
        File.WriteAllText(FilePath, "{broken");

        Assert.NotNull(Open().RecoveryWarning);
        Assert.Single(Directory.GetFiles(_folder.Path, "*.unreadable-*"));
    }
}
