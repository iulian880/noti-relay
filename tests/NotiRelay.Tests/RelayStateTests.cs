using Xunit;

namespace NotiRelay.Tests;

public class RelayStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
    private static readonly NotificationCategory[] Two = [NotificationCategory.Battery, NotificationCategory.Teams];

    private static readonly DeliveryActivitySnapshot OneWaiting = DeliveryTextTests.Snapshot(
        [new PendingDelivery("a", NotificationCategory.Teams, Now, Now, 0, string.Empty)]);

    [Fact]
    public void AsksForATopicBeforeAnythingElse()
    {
        Assert.Equal("Connect your phone", State(hasTopic: false, stopped: true).Title);
        Assert.Equal("Enter your topic again", State(hasTopic: false, unreadable: true).Title);
        Assert.Equal(RelayMood.NotConnected, State(hasTopic: false).Mood);
    }

    [Fact]
    public void StoppedWinsOverRunningSourcesAndOutages()
    {
        RelayState state = State(stopped: true, delivery: OneWaiting with { TransportDelayReason = "offline" });

        Assert.Equal(RelayMood.Stopped, state.Mood);
        Assert.StartsWith("1 waiting on this PC.", state.Detail);
    }

    [Fact]
    public void AnOutageShowsOnlyWhenSomethingWaits()
    {
        Assert.Equal(RelayMood.Delayed, State(delivery: OneWaiting with { TransportDelayReason = "offline" }).Mood);
        Assert.Equal(RelayMood.Relaying,
            State(delivery: DeliveryTextTests.Snapshot([]) with { TransportDelayReason = "offline" }).Mood);
    }

    [Fact]
    public void RelayingNamesTheSourcesInAFixedOrder()
    {
        RelayState state = State();

        Assert.Equal(RelayMood.Relaying, state.Mood);
        Assert.Equal("New notifications from Teams and Battery are sent as they arrive.", state.Detail);
    }

    [Fact]
    public void WithoutSourcesThereIsNothingToRelay() =>
        Assert.Equal(RelayMood.Idle, State(running: []).Mood);

    [Fact]
    public void SaysItIsStartingOnlyUntilTheFirstSourceRuns()
    {
        Assert.Equal("Starting…", State(running: [], starting: true).Title);
        Assert.Equal(RelayMood.Relaying, State(starting: true).Mood);
    }

    [Fact]
    public void AMissingTeamsFolderIsNotTheSameAsEverySourceBeingOff()
    {
        Assert.Equal("Waiting for the Teams folder", State(running: [], awaitingFolder: true).Title);
        Assert.Equal(RelayMood.Relaying,
            State(running: [NotificationCategory.Battery], awaitingFolder: true).Mood);
    }

    private static RelayState State(
        bool hasTopic = true, bool unreadable = false, bool stopped = false,
        NotificationCategory[]? running = null, bool starting = false, bool awaitingFolder = false,
        DeliveryActivitySnapshot? delivery = null) =>
        RelayState.From(hasTopic, unreadable, stopped, running ?? Two, starting, awaitingFolder, delivery, Now);
}
