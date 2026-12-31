namespace NotiRelay;

internal enum RelayMood
{
    /// <summary>There is no topic to send to.</summary>
    NotConnected,

    /// <summary>Every source is off.</summary>
    Idle,
    Relaying,

    /// <summary>ntfy.sh cannot be reached or asked for a pause, or the only source on is not ready.</summary>
    Delayed,

    /// <summary>The user pressed Stop sending.</summary>
    Stopped
}

/// <summary>
/// The one answer to "is it working?", shown on the Overview page, in the sidebar and on the
/// tray icon. Platform-neutral, so it is unit-tested.
/// </summary>
internal sealed record RelayState(RelayMood Mood, string Title, string Detail, string Short)
{
    public static RelayState From(
        bool hasTopic,
        bool topicUnreadable,
        bool sendingStopped,
        IReadOnlyCollection<NotificationCategory> running,
        bool starting,
        bool awaitingTeamsFolder,
        DeliveryActivitySnapshot? delivery,
        DateTimeOffset now)
    {
        int waiting = delivery?.Pending.Count ?? 0;

        if (!hasTopic)
        {
            return topicUnreadable
                ? new(RelayMood.NotConnected, "Enter your topic again",
                    "The saved ntfy topic can't be read on this Windows account.", "Not connected")
                : new(RelayMood.NotConnected, "Connect your phone",
                    "Choose an ntfy topic here and subscribe to it on your phone.", "Not connected");
        }

        // Wins over the sources: nothing reaches the phone while it is on.
        if (sendingStopped)
        {
            return new(RelayMood.Stopped, "Sending is stopped",
                (waiting == 0 ? "Nothing is waiting. " : $"{waiting} waiting on this PC. ") +
                "New notifications are kept until you resume.",
                "Sending stopped");
        }

        if (waiting > 0 && delivery?.TransportDelayReason is { } reason)
        {
            return new(RelayMood.Delayed, "Waiting for ntfy.sh",
                $"{DeliveryText.Brief(reason)} {DeliveryText.NextTry(delivery, now)}",
                "Waiting for ntfy.sh");
        }

        // At launch, before the first source is ready: not yet "nothing to relay".
        if (running.Count == 0 && starting)
            return new(RelayMood.Idle, "Starting…", "Turning your sources on.", "Starting…");

        if (running.Count == 0 && awaitingTeamsFolder)
        {
            return new(RelayMood.Delayed, "Waiting for the Teams folder",
                "Check that OneDrive is running.", "Waiting for OneDrive");
        }

        if (running.Count == 0)
        {
            return new(RelayMood.Idle, "Nothing to relay yet",
                "Turn on a source below.", "All sources off");
        }

        string names = DeliveryText.List(running.Order().Select(source => source.ToString()).ToArray());
        return new(RelayMood.Relaying, "Relaying to your phone",
            $"New notifications from {names} are sent as they arrive.", "Relaying");
    }
}
