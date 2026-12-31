using Xunit;

namespace NotiRelay.Tests;

public class DeliveryTextTests
{
    // Noon, local time: "today" stays today in any time zone the tests run in.
    private static readonly DateTimeOffset Now = new DateTimeOffset(new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Local)).ToUniversalTime();

    [Fact]
    public void TimeShowsTheDateOnlyForAnotherDay()
    {
        Assert.Equal("11:59:30", DeliveryText.Time(Now.AddSeconds(-30), Now));
        Assert.Equal("Dec 17, 12:00", DeliveryText.Time(Now.AddDays(-2), Now));
        Assert.Equal("—", DeliveryText.Time(DateTimeOffset.MinValue, Now));
    }

    [Theory]
    [InlineData(0.713, "713 ms")]
    [InlineData(0.9996, "1.0 s")]
    [InlineData(59.96, "1 min 00 s")]
    [InlineData(3599.8, "1 h 00 min")]
    [InlineData(2.14, "2.1 s")]
    [InlineData(75, "1 min 15 s")]
    [InlineData(7380, "2 h 03 min")]
    public void DurationUsesAReadableUnit(double seconds, string expected) =>
        Assert.Equal(expected, DeliveryText.Duration(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void UnknownDurationIsADash() => Assert.Equal("—", DeliveryText.Duration(null));

    [Fact]
    public void TypicalTimeIgnoresOneThatWaitedOutAnOutage()
    {
        Assert.Null(DeliveryText.Typical([]));
        Assert.Null(DeliveryText.Typical([Sent(null)]));
        Assert.Equal(TimeSpan.FromSeconds(2),
            DeliveryText.Typical([Sent(1), Sent(4000), Sent(null), Sent(2)]));
    }

    [Theory]
    [InlineData("could not reach ntfy.sh: refused.", "Could not reach ntfy.sh: refused.", "Could not reach ntfy.sh.")]
    [InlineData("ntfy.sh rate limit reached (429)", "ntfy.sh rate limit reached (429).", "ntfy.sh rate limit reached (429).")]
    [InlineData(" ", "Something went wrong.", "Something went wrong.")]
    public void ReasonsBecomeSentences(string reason, string sentence, string brief)
    {
        Assert.Equal(sentence, DeliveryText.Sentence(reason));
        Assert.Equal(brief, DeliveryText.Brief(reason));
    }

    [Theory]
    [InlineData("Teams", "Teams")]
    [InlineData("Teams|Battery", "Teams and Battery")]
    [InlineData("Teams|Outlook|Battery", "Teams, Outlook and Battery")]
    public void ListsReadAsText(string names, string expected) =>
        Assert.Equal(expected, DeliveryText.List(names.Split('|')));

    [Fact]
    public void OutageStaysVisibleWhileAnAttemptIsUnderWay()
    {
        DeliveryActivitySnapshot paused = Snapshot([Waiting("a")], readyAt: Now.AddSeconds(8), reason: "could not reach ntfy.sh");
        DeliveryActivitySnapshot trying = paused with { TransportReadyAtUtc = null, ActiveId = "a" };

        Assert.Equal("Could not reach ntfy.sh. Trying again at 12:00:08.", DeliveryText.State(paused, Now));
        Assert.Equal("Could not reach ntfy.sh. Trying again…", DeliveryText.State(trying, Now));
        Assert.Equal("Waiting", WaitingRow.From(paused.Pending[0], paused, Now).Status);
        Assert.Equal("Sending…", WaitingRow.From(trying.Pending[0], trying, Now).Status);
    }

    [Fact]
    public void QueueStateCoversTheQuietCases()
    {
        Assert.StartsWith("Nothing is waiting", DeliveryText.State(Snapshot([]), Now));
        Assert.StartsWith("Sending is stopped", DeliveryText.State(Snapshot([Waiting("a")], held: true), Now));
        Assert.StartsWith("Older notifications wait", DeliveryText.State(Snapshot([Waiting("a") with { OnHold = true }]), Now));
        Assert.Equal("Ready to send.", DeliveryText.State(Snapshot([Waiting("a")]), Now));
        Assert.Equal("Next attempt at 12:01:00.",
            DeliveryText.State(Snapshot([Waiting("a") with { NextAttemptUtc = Now.AddMinutes(1) }]), Now));
    }

    [Fact]
    public void OnlyANotificationThatFailedAndWaitsCanBeRetriedAlone()
    {
        PendingDelivery failed = Waiting("a") with
        {
            FailedAttempts = 2, LastError = "ntfy.sh answered 403 (Forbidden)", NextAttemptUtc = Now.AddMinutes(1)
        };
        DeliveryActivitySnapshot snapshot = Snapshot([failed]);
        WaitingRow row = WaitingRow.From(failed, snapshot, Now);

        Assert.True(row.CanRetry);
        Assert.Equal("Next try 12:01:00", row.Status);
        Assert.Equal("Queued 11:58:00 · 2 failed attempts · ntfy.sh answered 403 (Forbidden)", row.Detail);

        Assert.False(WaitingRow.From(Waiting("a"), snapshot, Now).CanRetry);
        Assert.False(WaitingRow.From(failed, snapshot with { SendingHeld = true }, Now).CanRetry);
        Assert.False(WaitingRow.From(failed, snapshot with { ActiveId = "a" }, Now).CanRetry);
        Assert.False(WaitingRow.From(failed, snapshot with { CanRetryTransport = true }, Now).CanRetry);
    }

    [Fact]
    public void SentRowAddsUpTheTimeOnThisPc()
    {
        var sent = new DeliveryMeasurement(
            NotificationCategory.Outlook, Now, null,
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(400), null);

        SentRow row = SentRow.From(sent, Now);

        Assert.Equal(("Outlook notifications", "Sent 12:00:00"), (row.Title, row.SentAt));
        Assert.Equal(("—", "350 ms", "400 ms"), (row.BeforePc, row.OnPc, row.ToNtfy));
    }

    private static PendingDelivery Waiting(string id) =>
        new(id, NotificationCategory.Teams, Now.AddMinutes(-2), Now.AddMinutes(-2), 0, string.Empty);

    private static DeliveryMeasurement Sent(double? seconds) =>
        new(NotificationCategory.Teams, Now, null, null, null, TimeSpan.Zero,
            seconds is { } value ? TimeSpan.FromSeconds(value) : null);

    internal static DeliveryActivitySnapshot Snapshot(
        PendingDelivery[] pending, bool held = false, DateTimeOffset? readyAt = null, string? reason = null) =>
        new(pending, [], null, false, held, readyAt, reason);
}
