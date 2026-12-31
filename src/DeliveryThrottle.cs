using System.Globalization;

namespace NotiRelay;

/// <summary>
/// Paces sending after ntfy.sh answers 429 (Too Many Requests): ntfy allows a burst and then
/// about one message every few seconds, so the worker keeps the item, joins what is waiting and
/// sends one message every 5 s until nothing is due. ntfy usually says how long to wait
/// (Retry-After); without that the wait doubles up to 5 minutes. One log line when slow mode
/// starts and one when it ends. Used only by the delivery worker loop.
/// </summary>
public sealed class DeliveryThrottle
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan LongestGuess = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestAnnounced = TimeSpan.FromHours(1);

    // ntfy's own pace is one message every 5 s; a much longer wait is the daily limit.
    private static readonly TimeSpan DailyLimitWait = TimeSpan.FromMinutes(2);

    private int _consecutiveLimited;
    private bool _dailyLimitLogged;

    public bool IsActive { get; private set; }

    /// <summary>The worker sends nothing before this moment.</summary>
    public DateTime NextSendUtc { get; private set; } = DateTime.MinValue;

    /// <summary>Records a 429. Returns a log line when slow mode starts, otherwise null.</summary>
    public string? RecordRateLimited(int pendingCount, DateTime nowUtc, TimeSpan? retryAfter = null)
    {
        _consecutiveLimited++;

        double guess = Math.Min(
            LongestGuess.TotalSeconds,
            Interval.TotalSeconds * Math.Pow(2, Math.Min(_consecutiveLimited - 1, 16)));

        double wait = retryAfter is { } announced
            ? Math.Clamp(announced.TotalSeconds, 1, LongestAnnounced.TotalSeconds)
            : guess;

        NextSendUtc = nowUtc.AddSeconds(wait);

        bool started = !IsActive;
        IsActive = true;

        if (retryAfter > DailyLimitWait)
        {
            if (_dailyLimitLogged)
                return null;

            _dailyLimitLogged = true;

            string until = (nowUtc + retryAfter.Value).ToLocalTime()
                .ToString("d MMM HH:mm", CultureInfo.InvariantCulture);

            return "ntfy.sh daily limit reached for this internet connection (429). " +
                   $"It accepts notifications again around {until}; {pendingCount} waiting.";
        }

        return started
            ? "ntfy.sh is limiting how fast notifications can be sent (429). " +
              $"Joining them and sending every {Interval.TotalSeconds:0} s; {pendingCount} waiting."
            : null;
    }

    /// <summary>True during a wait longer than the usual pace, such as the daily limit.</summary>
    internal bool CanRetryEarlier(DateTime nowUtc) => NextSendUtc - nowUtc > Interval;

    /// <summary>
    /// Allows one attempt now: the user asked, the network changed or the PC woke up. ntfy counts
    /// per internet connection, so another one may have messages left.
    /// </summary>
    internal bool TryRetryEarlier(DateTime nowUtc)
    {
        if (!CanRetryEarlier(nowUtc))
            return false;

        NextSendUtc = nowUtc;
        return true;
    }

    /// <summary>Records a delivery: while slow, the next one waits its turn.</summary>
    public void RecordSent(DateTime nowUtc)
    {
        _consecutiveLimited = 0;

        if (IsActive)
            NextSendUtc = nowUtc + Interval;
    }

    /// <summary>
    /// Nothing is due any more. Returns a log line when that ends slow mode. An item that waits
    /// for its own retry does not keep new notifications slow.
    /// </summary>
    public string? RecordIdle()
    {
        if (!IsActive)
            return null;

        IsActive = false;
        _dailyLimitLogged = false;
        NextSendUtc = DateTime.MinValue;

        return "All waiting notifications sent; back to normal speed.";
    }
}
