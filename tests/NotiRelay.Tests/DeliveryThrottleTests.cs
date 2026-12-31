using NotiRelay;
using Xunit;

public class DeliveryThrottleTests
{
    private static readonly DateTime T0 = new(2026, 11, 14, 23, 49, 22, DateTimeKind.Utc);

    [Fact]
    public void FirstRateLimit_StartsSlowMode_WithOneLogLine()
    {
        var throttle = new DeliveryThrottle();

        string? line = throttle.RecordRateLimited(143, T0);

        Assert.True(throttle.IsActive);
        Assert.Equal(T0.AddSeconds(5), throttle.NextSendUtc);
        Assert.Equal(
            "ntfy.sh is limiting how fast notifications can be sent (429). " +
            "Joining them and sending every 5 s; 143 waiting.",
            line);
    }

    [Fact]
    public void WhileSlow_LimitsAreSilent_AndPaceStaysFiveSeconds()
    {
        var throttle = new DeliveryThrottle();
        throttle.RecordRateLimited(143, T0);

        throttle.RecordSent(T0.AddSeconds(5));
        Assert.Equal(T0.AddSeconds(10), throttle.NextSendUtc);

        Assert.Null(throttle.RecordRateLimited(142, T0.AddSeconds(5.1)));
        throttle.RecordSent(T0.AddSeconds(10));
        Assert.Equal(T0.AddSeconds(15), throttle.NextSendUtc);
    }

    [Fact]
    public void WithoutRetryAfter_ConsecutiveLimitsDoubleTheWait_UpToFiveMinutes()
    {
        var throttle = new DeliveryThrottle();

        foreach (int seconds in new[] { 5, 10, 20 })
        {
            throttle.RecordRateLimited(10, T0);
            Assert.Equal(T0.AddSeconds(seconds), throttle.NextSendUtc);
        }

        for (int i = 0; i < 20; i++)
            throttle.RecordRateLimited(10, T0);

        Assert.Equal(T0.AddSeconds(300), throttle.NextSendUtc);
    }

    [Fact]
    public void RetryAfter_IsUsedInsteadOfGuessing()
    {
        var throttle = new DeliveryThrottle();

        for (int i = 0; i < 10; i++)
            throttle.RecordRateLimited(10, T0, TimeSpan.FromSeconds(3));

        Assert.Equal(T0.AddSeconds(3), throttle.NextSendUtc);
    }

    [Fact]
    public void DailyLimit_IsExplainedOnce_AndCheckedAtLeastHourly()
    {
        var throttle = new DeliveryThrottle();
        string until = T0.AddHours(6).ToLocalTime().ToString("d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        string? line = throttle.RecordRateLimited(4, T0, TimeSpan.FromHours(6));

        Assert.Contains("daily limit", line);
        Assert.Contains(until, line);
        Assert.Equal(T0.AddHours(1), throttle.NextSendUtc);
        Assert.Null(throttle.RecordRateLimited(5, T0.AddHours(1), TimeSpan.FromHours(5)));
    }

    [Fact]
    public void AnEarlierTry_EndsALongWait_ButNotTheUsualPace()
    {
        var throttle = new DeliveryThrottle();
        throttle.RecordRateLimited(4, T0, TimeSpan.FromHours(6));

        Assert.True(throttle.CanRetryEarlier(T0));
        Assert.True(throttle.TryRetryEarlier(T0));
        Assert.Equal(T0, throttle.NextSendUtc);

        // Sent: the rest still go out at ntfy's pace.
        throttle.RecordSent(T0);

        Assert.False(throttle.TryRetryEarlier(T0));
        Assert.Equal(T0.AddSeconds(5), throttle.NextSendUtc);
    }

    [Fact]
    public void SuccessResetsTheDoubling()
    {
        var throttle = new DeliveryThrottle();
        throttle.RecordRateLimited(10, T0);
        throttle.RecordRateLimited(10, T0);
        throttle.RecordSent(T0);

        throttle.RecordRateLimited(9, T0);

        Assert.Equal(T0.AddSeconds(5), throttle.NextSendUtc);
    }

    [Fact]
    public void NothingDue_EndsSlowMode_WithOneLogLine()
    {
        var throttle = new DeliveryThrottle();
        throttle.RecordRateLimited(1, T0);
        throttle.RecordSent(T0.AddSeconds(5));

        Assert.Equal("All waiting notifications sent; back to normal speed.", throttle.RecordIdle());
        Assert.False(throttle.IsActive);
        Assert.Equal(DateTime.MinValue, throttle.NextSendUtc);
        Assert.Null(throttle.RecordIdle());
    }

    [Fact]
    public void NotSlow_SendIsUnpaced()
    {
        var throttle = new DeliveryThrottle();

        throttle.RecordSent(T0);

        Assert.Equal(DateTime.MinValue, throttle.NextSendUtc);
    }
}
