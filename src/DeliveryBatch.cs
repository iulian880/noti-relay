using System.Globalization;
using System.Text;

namespace NotiRelay;

/// <summary>
/// Joins waiting notifications into one ntfy message when they pile up. ntfy.sh accepts a burst
/// of 60 messages, then one every 5 s, and 250 a day, so sending a backlog one by one kept new
/// messages waiting for minutes. Normally every notification still goes out on its own, at once.
/// </summary>
internal static class DeliveryBatch
{
    /// <summary>From this many waiting notifications on, they are joined.</summary>
    public const int BacklogSize = 10;

    // ntfy turns a message over 4,096 bytes into an attachment.
    internal const int MaxBodyBytes = 3800;
    private const int MaxItems = 50;

    private static readonly string[] Priorities = ["min", "low", "default", "high", "urgent"];

    /// <summary>
    /// What to send next out of the notifications that are due, oldest first: one, or as many for
    /// the same topic as fit in a message.
    /// </summary>
    public static IReadOnlyList<QueuedNotification> Next(IReadOnlyList<QueuedNotification> due, bool join)
    {
        if (due.Count == 0)
            return [];

        QueuedNotification first = due[0];
        var batch = new List<QueuedNotification> { first };

        if (!join && due.Count < BacklogSize)
            return batch;

        int bytes = Encoding.UTF8.GetByteCount(Line(first));

        foreach (QueuedNotification item in due.Skip(1))
        {
            if (!string.Equals(item.Topic, first.Topic, StringComparison.Ordinal))
                continue;

            bytes += 1 + Encoding.UTF8.GetByteCount(Line(item));

            if (bytes > MaxBodyBytes || batch.Count == MaxItems)
                break;

            batch.Add(item);
        }

        return batch;
    }

    public static (string Title, string Body, string Priority) Compose(IReadOnlyList<QueuedNotification> batch)
    {
        if (batch.Count == 1)
            return (batch[0].Title, batch[0].Message, batch[0].Priority);

        bool sameTitle = batch.All(item => item.Title == batch[0].Title);

        return (
            sameTitle ? $"{batch[0].Title} ({batch.Count})" : $"{batch.Count} notifications",
            string.Join('\n', batch.Select(Line)),
            batch.MaxBy(item => Array.IndexOf(Priorities, item.Priority))!.Priority);
    }

    // Joined notifications arrive late, so each line says when it was written. Missed ones
    // already carry their time in the text.
    private static string Line(QueuedNotification item)
    {
        if (MissedMessages.IsMissedTitle(item.Title))
            return $"{item.Title}: {item.Message}";

        DateTime written = item.Origin?.OriginalAtUtc?.LocalDateTime
            ?? DeliveryActivity.AsUtc(item.CreatedAtUtc).LocalDateTime;

        return $"{written.ToString("HH:mm", CultureInfo.InvariantCulture)} {item.Title}: {item.Message}";
    }
}
