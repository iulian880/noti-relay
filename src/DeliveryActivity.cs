namespace NotiRelay;

/// <summary>Source timestamps captured before a notification enters the persistent queue.</summary>
public sealed record DeliveryOrigin(
    NotificationCategory Source,
    DateTimeOffset? DetectedAtUtc,
    DateTimeOffset? OriginalAtUtc = null);

public sealed record QueuedNotification
{
    public string Id { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Priority { get; init; } = "urgent";
    public string Topic { get; init; } = string.Empty;

    public DateTime CreatedAtUtc { get; init; }
    public DateTime NextAttemptUtc { get; init; }
    public DeliveryOrigin? Origin { get; init; }

    public int Attempts { get; init; }
    public string LastError { get; init; } = string.Empty;
}

internal sealed record PendingDelivery(
    string Id,
    NotificationCategory? Source,
    DateTimeOffset QueuedAtUtc,
    DateTimeOffset NextAttemptUtc,
    int FailedAttempts,
    string LastError,
    bool OnHold = false);

internal sealed record DeliveryMeasurement(
    NotificationCategory? Source,
    DateTimeOffset AcceptedAtUtc,
    TimeSpan? SourceToDetection,
    TimeSpan? DetectionToQueue,
    TimeSpan? QueueToRequest,
    TimeSpan Http,
    TimeSpan? DetectionToAcceptance);

internal sealed record DeliveryActivitySnapshot(
    IReadOnlyList<PendingDelivery> Pending,
    IReadOnlyList<DeliveryMeasurement> Recent,
    string? ActiveId,
    bool SavingConfirmation,
    bool SendingHeld,
    DateTimeOffset? TransportReadyAtUtc,
    string? TransportDelayReason,
    bool CanRetryTransport = false);

internal static class DeliveryActivity
{
    public static PendingDelivery Pending(QueuedNotification item, bool onHold = false) =>
        new(item.Id ?? string.Empty, SourceOf(item), AsUtc(item.CreatedAtUtc), AsUtc(item.NextAttemptUtc),
            item.Attempts, DebugLogFile.Redact(item.LastError ?? string.Empty, item.Topic),
            onHold);

    public static DeliveryMeasurement Measure(
        QueuedNotification item,
        DateTimeOffset requestAtUtc,
        DateTimeOffset acceptedAtUtc,
        TimeSpan httpElapsed)
    {
        DateTimeOffset? queued = item.CreatedAtUtc == default ? null : AsUtc(item.CreatedAtUtc);
        DateTimeOffset? detected = item.Origin?.DetectedAtUtc;

        return new DeliveryMeasurement(
            SourceOf(item), acceptedAtUtc,
            Between(item.Origin?.OriginalAtUtc, detected),
            Between(detected, queued),
            Between(queued, requestAtUtc),
            httpElapsed,
            Between(detected, acceptedAtUtc));
    }

    public static DateTimeOffset AsUtc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));

    private static TimeSpan? Between(DateTimeOffset? earlier, DateTimeOffset? later) =>
        earlier is { } start && later is { } end && end >= start ? end - start : null;

    private static NotificationCategory? SourceOf(QueuedNotification item)
    {
        if (item.Origin?.Source is { } source && Enum.IsDefined(source))
            return source;

        // Queues written by older versions have no origin metadata.
        string id = item.Id ?? string.Empty;
        if (id.StartsWith("teams:", StringComparison.Ordinal))
            return NotificationCategory.Teams;
        if (id.StartsWith("cal:", StringComparison.Ordinal))
            return NotificationCategory.Calendar;
        if (id.StartsWith("battery:", StringComparison.Ordinal))
            return NotificationCategory.Battery;

        int separator = id.IndexOf(':');
        return separator > 0 && uint.TryParse(id.AsSpan(0, separator), out _) &&
               long.TryParse(id.AsSpan(separator + 1), out _)
            ? NotificationCategory.Outlook
            : null;
    }
}
