using System.Text.Json;
using NotiRelay;
using Xunit;

public class DeliveryActivityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Measure_ReportsEveryStageThroughHttpAcceptance()
    {
        var item = new QueuedNotification
        {
            CreatedAtUtc = T0.AddSeconds(3).UtcDateTime,
            Origin = new DeliveryOrigin(NotificationCategory.Teams, T0.AddSeconds(2), T0)
        };

        DeliveryMeasurement result = DeliveryActivity.Measure(
            item, T0.AddSeconds(10), T0.AddMilliseconds(10_200), TimeSpan.FromMilliseconds(200));

        Assert.Equal(NotificationCategory.Teams, result.Source);
        Assert.Equal(TimeSpan.FromSeconds(2), result.SourceToDetection);
        Assert.Equal(TimeSpan.FromSeconds(1), result.DetectionToQueue);
        Assert.Equal(TimeSpan.FromSeconds(7), result.QueueToRequest);
        Assert.Equal(TimeSpan.FromMilliseconds(200), result.Http);
        Assert.Equal(TimeSpan.FromMilliseconds(8_200), result.DetectionToAcceptance);
    }

    [Theory]
    [InlineData("teams:conversation:message", NotificationCategory.Teams)]
    [InlineData("cal:agenda:20261211", NotificationCategory.Calendar)]
    [InlineData("battery:10:100", NotificationCategory.Battery)]
    [InlineData("7:638042976000000000", NotificationCategory.Outlook)]
    [InlineData("unknown", null)]
    public void LegacyQueueItem_PreservesAvailableTimingAndIdentifiesKnownSources(
        string id, NotificationCategory? expected)
    {
        string json = JsonSerializer.Serialize(new { Id = id, CreatedAtUtc = T0.UtcDateTime });
        QueuedNotification item = JsonSerializer.Deserialize<QueuedNotification>(json)!;

        DeliveryMeasurement result = DeliveryActivity.Measure(
            item, T0.AddSeconds(3), T0.AddSeconds(4), TimeSpan.FromSeconds(1));

        Assert.Equal(expected, result.Source);
        Assert.Null(result.SourceToDetection);
        Assert.Null(result.DetectionToQueue);
        Assert.Equal(TimeSpan.FromSeconds(3), result.QueueToRequest);
        Assert.Null(result.DetectionToAcceptance);
    }

    [Fact]
    public void Measure_LeavesImpossibleClockDurationsUnavailable()
    {
        var item = new QueuedNotification
        {
            CreatedAtUtc = T0.AddSeconds(5).UtcDateTime,
            Origin = new DeliveryOrigin(NotificationCategory.Outlook, T0.AddSeconds(6), T0.AddSeconds(10))
        };

        DeliveryMeasurement result = DeliveryActivity.Measure(
            item, T0.AddSeconds(3), T0.AddSeconds(4), TimeSpan.FromSeconds(1));

        Assert.Null(result.SourceToDetection);
        Assert.Null(result.DetectionToQueue);
        Assert.Null(result.QueueToRequest);
        Assert.Null(result.DetectionToAcceptance);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Http);
    }

    [Fact]
    public void Pending_HidesTheTopicAndProxyCredentialsInTheError()
    {
        var item = new QueuedNotification
        {
            Id = "teams:chat:message",
            Topic = "example-sensitive-topic",
            Attempts = 2,
            NextAttemptUtc = T0.AddMinutes(1).UtcDateTime,
            LastError = "http://user:example-secret@proxy.example could not reach https://ntfy.sh/example-sensitive-topic"
        };

        PendingDelivery result = DeliveryActivity.Pending(item);

        Assert.Equal(NotificationCategory.Teams, result.Source);
        Assert.Equal(T0.AddMinutes(1), result.NextAttemptUtc);
        Assert.Equal(2, result.FailedAttempts);
        Assert.Contains("proxy.example", result.LastError);
        Assert.DoesNotContain("example-secret", result.LastError);
        Assert.DoesNotContain(item.Topic, result.LastError);
    }
}
