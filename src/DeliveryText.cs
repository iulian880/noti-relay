using System.Globalization;

namespace NotiRelay;

/// <summary>
/// Puts the state of the delivery queue into words. Platform-neutral, so it is unit-tested.
/// </summary>
internal static class DeliveryText
{
    private const string Unknown = "—";

    /// <summary>The time alone for today, with the date for any other day.</summary>
    public static string Time(DateTimeOffset utc, DateTimeOffset now)
    {
        if (utc == DateTimeOffset.MinValue)
            return Unknown;

        DateTimeOffset local = utc.ToLocalTime();
        return local.ToString(
            local.Date == now.ToLocalTime().Date ? "HH:mm:ss" : "MMM d, HH:mm", CultureInfo.InvariantCulture);
    }

    public static string Duration(TimeSpan? duration)
    {
        if (duration is not { } elapsed)
            return Unknown;

        // The limits are where the smaller unit would round up to a whole larger one.
        if (elapsed.TotalSeconds < 0.9995)
            return FormattableString.Invariant($"{elapsed.TotalMilliseconds:0} ms");
        if (elapsed.TotalSeconds < 59.95)
            return FormattableString.Invariant($"{elapsed.TotalSeconds:0.0} s");

        elapsed = TimeSpan.FromSeconds(Math.Round(elapsed.TotalSeconds));
        return elapsed.TotalHours < 1
            ? $"{elapsed.Minutes} min {elapsed.Seconds:00} s"
            : $"{(int)elapsed.TotalHours} h {elapsed.Minutes:00} min";
    }

    public static string Source(NotificationCategory? source) =>
        source is { } category ? NotificationTopics.DisplayName(category) : "Unknown source";

    /// <summary>
    /// The usual time from noticing a notification to ntfy accepting it. The median, so one that
    /// waited out an outage does not hide how fast the rest were.
    /// </summary>
    public static TimeSpan? Typical(IEnumerable<DeliveryMeasurement> recent)
    {
        TimeSpan[] times = recent
            .Select(measurement => measurement.DetectionToAcceptance)
            .OfType<TimeSpan>()
            .Order()
            .ToArray();

        return times.Length == 0 ? null : times[(times.Length - 1) / 2];
    }

    /// <summary>What the queue is doing right now.</summary>
    public static string State(DeliveryActivitySnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.SavingConfirmation)
            return "Accepted by ntfy. Saving the confirmation…";
        if (snapshot.SendingHeld && snapshot.ActiveId is null)
            return "Sending is stopped. Nothing leaves this PC until you resume.";
        if (snapshot.TransportDelayReason is { } reason && snapshot.Pending.Count > 0)
            return $"{Sentence(reason)} {NextTry(snapshot, now)}";
        if (snapshot.ActiveId is not null)
            return "Sending…";
        if (snapshot.Pending.Count == 0)
            return "Nothing is waiting. New notifications are sent as they arrive.";

        PendingDelivery[] sendable = snapshot.Pending.Where(item => !item.OnHold).ToArray();
        if (sendable.Length == 0)
            return "Older notifications wait for your answer. New ones are sent right away.";

        DateTimeOffset next = sendable.Min(item => item.NextAttemptUtc);
        return next > now ? $"Next attempt at {Time(next, now)}." : "Ready to send.";
    }

    /// <summary>When a paused queue goes on.</summary>
    public static string NextTry(DeliveryActivitySnapshot snapshot, DateTimeOffset now) =>
        snapshot.TransportReadyAtUtc is { } readyAt && snapshot.ActiveId is null
            ? $"Trying again at {Time(readyAt, now)}."
            : "Trying again…";

    /// <summary>
    /// Error texts are written to follow a colon: this makes one a sentence. ntfy.sh keeps its
    /// small letter, as it is a name.
    /// </summary>
    public static string Sentence(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
            return "Something went wrong.";
        if (!text.StartsWith("ntfy", StringComparison.Ordinal))
            text = char.ToUpperInvariant(text[0]) + text[1..];
        return text[^1] is '.' or '!' or '?' ? text : text + ".";
    }

    /// <summary>The reason without the technical detail Windows adds after a colon.</summary>
    public static string Brief(string reason) => Sentence(reason.Split(": ")[0]);

    /// <summary>"Teams, Outlook and Battery".</summary>
    public static string List(IReadOnlyList<string> names) => names.Count switch
    {
        0 => string.Empty,
        1 => names[0],
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1]
    };
}

/// <summary>A notification that has not been sent yet, as shown on the Delivery page.</summary>
/// <remarks>
/// CanRetry is for one notification ntfy refused. While ntfy.sh cannot be reached they all wait
/// for the same thing, so there the page offers one button for the whole queue instead.
/// </remarks>
internal sealed record WaitingRow(
    string Id, NotificationCategory? Category, string Title, string Detail, string Status, bool CanRetry)
{
    /// <summary>What a screen reader adds to the title.</summary>
    public string Summary => $"{Status}. {Detail}";

    public static WaitingRow From(PendingDelivery item, DeliveryActivitySnapshot snapshot, DateTimeOffset now)
    {
        bool active = item.Id == snapshot.ActiveId;
        DateTimeOffset next = snapshot.TransportReadyAtUtc is { } ready && ready > item.NextAttemptUtc
            ? ready
            : item.NextAttemptUtc;

        string status =
            active ? snapshot.SavingConfirmation ? "Accepted" : "Sending…"
            : snapshot.SendingHeld ? "Stopped"
            : item.OnHold ? "Needs your answer"
            : snapshot.TransportDelayReason is not null || next <= now ? "Waiting"
            : "Next try " + DeliveryText.Time(next, now);

        string detail = "Queued " + DeliveryText.Time(item.QueuedAtUtc, now);
        if (item.FailedAttempts > 0)
            detail += item.FailedAttempts == 1 ? " · 1 failed attempt" : $" · {item.FailedAttempts} failed attempts";
        if (item.LastError.Length > 0)
            detail += " · " + item.LastError;

        return new WaitingRow(
            item.Id, item.Source, DeliveryText.Source(item.Source), detail, status,
            !active && !snapshot.SendingHeld && !item.OnHold && !snapshot.CanRetryTransport &&
            item.FailedAttempts > 0 && item.NextAttemptUtc > now);
    }
}

/// <summary>A notification ntfy accepted, with where its time went.</summary>
internal sealed record SentRow(
    NotificationCategory? Category, string Title, string SentAt,
    string BeforePc, string OnPc, string ToNtfy, string Summary)
{
    public static SentRow From(DeliveryMeasurement sent, DateTimeOffset now)
    {
        TimeSpan? onPc = sent.DetectionToQueue is { } queueing && sent.QueueToRequest is { } waiting
            ? queueing + waiting
            : null;

        string summary = string.Join(Environment.NewLine,
            "Until this PC noticed it: " + DeliveryText.Duration(sent.SourceToDetection),
            "Reading and saving it here: " + DeliveryText.Duration(sent.DetectionToQueue),
            "Waiting in the queue, with pauses and retries: " + DeliveryText.Duration(sent.QueueToRequest),
            "Until ntfy accepted it: " + DeliveryText.Duration(sent.Http));

        return new SentRow(
            sent.Source, DeliveryText.Source(sent.Source), "Sent " + DeliveryText.Time(sent.AcceptedAtUtc, now),
            DeliveryText.Duration(sent.SourceToDetection), DeliveryText.Duration(onPc),
            DeliveryText.Duration(sent.Http), summary);
    }
}
