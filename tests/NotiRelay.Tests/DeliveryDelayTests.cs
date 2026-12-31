using NotiRelay;
using Xunit;

/// <summary>How long a notification can wait after ntfy.sh is able to take it again.</summary>
public class DeliveryDelayTests
{
    private static readonly DateTime T0 = new(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AfterAnOutage_TheNextAttemptComesWithinHalfAMinute()
    {
        var outage = new DeliveryOutage();
        DateTime now = T0;
        TimeSpan longest = TimeSpan.Zero;

        // One hour without network: the connection can return right after any failed attempt.
        while (now < T0.AddHours(1))
        {
            outage.RecordFailure("could not reach ntfy.sh", 1, now);
            TimeSpan pause = outage.PausedUntilUtc - now;
            longest = pause > longest ? pause : longest;
            now = outage.PausedUntilUtc;
        }

        Assert.True(longest <= TimeSpan.FromSeconds(30), $"waited {longest.TotalSeconds} s after recovery");
    }
}
