namespace NotiRelay;

/// <summary>
/// While ntfy.sh is unreachable, the delivery worker pauses the whole queue instead of trying
/// (and logging) every waiting item in turn. One attempt per pause, the pause doubling from 2 s
/// up to 30 s, so a notification never waits longer than that once the connection is back. The
/// log gets one line when the outage starts or its reason changes, and one when it ends.
/// </summary>
public sealed class DeliveryOutage
{
    private readonly TimeSpan _firstPause;
    private readonly TimeSpan _longestPause;

    private int _failuresSinceReset;
    private string? _lastReason;

    public DeliveryOutage()
        : this(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30))
    {
    }

    internal DeliveryOutage(TimeSpan firstPause, TimeSpan longestPause)
    {
        _firstPause = firstPause;
        _longestPause = longestPause;
    }

    public DateTime PausedUntilUtc { get; private set; } = DateTime.MinValue;

    public bool IsActive => _lastReason is not null;

    internal string? LastReason => _lastReason;

    /// <summary>
    /// Ends the current pause: the user asked, the network changed or the PC woke up. Later
    /// pauses start short again. False when nothing is paused.
    /// </summary>
    internal bool TryRetryEarlier(DateTime nowUtc)
    {
        if (!IsActive)
            return false;

        _failuresSinceReset = 0;

        if (PausedUntilUtc <= nowUtc)
            return false;

        PausedUntilUtc = nowUtc;
        return true;
    }

    /// <summary>Returns a log line, or null when this failure adds nothing new.</summary>
    public string? RecordFailure(string reason, int pendingCount, DateTime nowUtc)
    {
        double pause = Math.Min(
            _longestPause.TotalSeconds,
            _firstPause.TotalSeconds * Math.Pow(2, Math.Min(_failuresSinceReset, 16)));

        _failuresSinceReset++;
        PausedUntilUtc = nowUtc.AddSeconds(pause);

        bool isNews = reason != _lastReason;
        _lastReason = reason;

        if (!isNews)
            return null;

        string waiting = pendingCount == 1
            ? "1 notification waiting"
            : $"{pendingCount} notifications waiting";

        return $"Delivery paused: {reason}. {waiting}; retrying automatically.";
    }

    /// <summary>Returns a log line when this success ends an outage.</summary>
    public string? RecordSuccess()
    {
        if (!IsActive)
            return null;

        _failuresSinceReset = 0;
        _lastReason = null;
        PausedUntilUtc = DateTime.MinValue;

        return "ntfy.sh reachable again; delivering waiting notifications.";
    }
}
