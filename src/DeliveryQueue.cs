using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace NotiRelay;

/// <summary>The queue at one moment: item ids and the oldest item's creation time.</summary>
public sealed record PendingSnapshot(IReadOnlyList<string> Ids, DateTime? OldestCreatedUtc)
{
    public static readonly PendingSnapshot Empty = new(Array.Empty<string>(), null);
}

/// <summary>
/// Notifications waiting to be sent, saved encrypted after every change. Items left from the
/// previous run start on hold until the user answers the launch question; they never delay
/// notifications that arrive meanwhile.
/// </summary>
public sealed class DeliveryQueue
{
    private const int MaxPendingItems = 500;

    private readonly ProtectedFile _file;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncSignal _changed = new();
    private readonly HashSet<string> _onHold;

    private List<QueuedNotification> _items;

    public string? RecoveryWarning { get; private set; }

    internal DeliveryQueue(string directory, IByteProtection protection)
    {
        Directory.CreateDirectory(directory);

        _file = new ProtectedFile(Path.Combine(directory, "delivery-queue.dat"), protection);
        _items = LoadQueue();
        _onHold = _items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
    }

    private List<QueuedNotification> LoadQueue()
    {
        if (!_file.Exists)
            return [];

        try
        {
            return _file.Read(plain => JsonSerializer.Deserialize<List<QueuedNotification>>(plain)) ?? [];
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            RecoveryWarning =
                "The previous delivery queue could not be read. " +
                "The original file was preserved as " + _file.SetAside() +
                ". Pending notifications were not recovered.";

            return [];
        }
    }

    public async Task<bool> EnqueueAsync(
        string id,
        string message,
        string title,
        string priority,
        string topic,
        DeliveryOrigin? origin = null)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Queue ID cannot be empty.");

        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("Message cannot be empty.");

        if (string.IsNullOrWhiteSpace(topic))
            throw new ArgumentException("Topic cannot be empty.");

        bool added = await ChangeAsync(items =>
        {
            if (items.Any(item => item.Id == id))
                return null;

            if (items.Count >= MaxPendingItems)
            {
                throw new InvalidOperationException(
                    "Delivery queue is full. Pending notifications were not discarded.");
            }

            DateTime now = DateTime.UtcNow;

            return [.. items, new QueuedNotification
            {
                Id = id,
                Message = message,
                Title = title,
                Priority = priority,
                Topic = topic,
                CreatedAtUtc = now,
                NextAttemptUtc = now,
                Origin = origin
            }];
        }).ConfigureAwait(false);

        if (added)
            _changed.Set();

        return added;
    }

    /// <summary>Waits until something new may be due: added, released or rescheduled.</summary>
    internal Task WaitForChangeAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _changed.WaitAsync(timeout, cancellationToken);

    /// <summary>
    /// Notifications that can be sent now, oldest first, or when the next one will be due.
    /// Items on hold are left out.
    /// </summary>
    internal async Task<(IReadOnlyList<QueuedNotification> Due, DateTime? NextRetryUtc)> GetDueAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            DateTime now = DateTime.UtcNow;
            var sendable = _items.Where(item => !_onHold.Contains(item.Id)).ToList();
            var due = sendable
                .Where(item => item.NextAttemptUtc <= now)
                .OrderBy(item => item.CreatedAtUtc)
                .ToList();

            DateTime? nextRetryUtc = due.Count == 0 && sendable.Count > 0
                ? sendable.Min(item => item.NextAttemptUtc)
                : null;

            return (due, nextRetryUtc);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task MarkSentAsync(string id) => RemoveAsync([id]);

    /// <summary>ntfy refused this item: it is tried again later, without holding back the others.</summary>
    public Task MarkFailedAsync(string id, string error) => ChangeAsync(items =>
    {
        int index = items.FindIndex(item => item.Id == id);

        if (index < 0)
            return null;

        int attempts = items[index].Attempts + 1;

        string safeError = string.IsNullOrWhiteSpace(error)
            ? "Delivery failed."
            : error[..Math.Min(error.Length, 200)];

        return Replace(items, index, items[index] with
        {
            Attempts = attempts,
            NextAttemptUtc = DateTime.UtcNow.AddSeconds(Math.Min(300, 5 * Math.Pow(2, attempts - 1))),
            LastError = safeError
        });
    });

    public async Task<int> GetPendingCountAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            return _items.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<IReadOnlyList<PendingDelivery>> GetPendingDeliveriesAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return _items
                .OrderBy(item => item.CreatedAtUtc)
                .Select(item => DeliveryActivity.Pending(item, _onHold.Contains(item.Id)))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<bool> ScheduleRetryEarlierAsync(string id, CancellationToken cancellationToken)
    {
        bool scheduled = await ChangeAsync(items =>
        {
            int index = items.FindIndex(item => item.Id == id);
            DateTime now = DateTime.UtcNow;

            return index < 0 || items[index].Attempts == 0 || items[index].NextAttemptUtc <= now
                ? null
                : Replace(items, index, items[index] with { NextAttemptUtc = now });
        }, cancellationToken).ConfigureAwait(false);

        if (scheduled)
            _changed.Set();

        return scheduled;
    }

    public async Task<PendingSnapshot> GetPendingSnapshotAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_items.Count == 0)
                return PendingSnapshot.Empty;

            return new PendingSnapshot(
                _items.Select(item => item.Id).ToList(),
                _items.Min(item => item.CreatedAtUtc));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The user chose to send what was left from the previous run.</summary>
    public async Task ReleaseHeldAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            _onHold.Clear();
        }
        finally
        {
            _gate.Release();
        }

        _changed.Set();
    }

    /// <summary>Removes the listed items that are still queued; returns how many were removed.</summary>
    public async Task<int> RemoveAsync(IReadOnlyCollection<string> ids)
    {
        var wanted = new HashSet<string>(ids, StringComparer.Ordinal);
        int removed = 0;

        await ChangeAsync(items =>
        {
            var kept = items.Where(item => !wanted.Contains(item.Id)).ToList();
            removed = items.Count - kept.Count;
            return removed == 0 ? null : kept;
        }).ConfigureAwait(false);

        return removed;
    }

    private static List<QueuedNotification> Replace(
        List<QueuedNotification> items, int index, QueuedNotification item)
    {
        var updated = new List<QueuedNotification>(items) { [index] = item };
        return updated;
    }

    /// <summary>
    /// Saves the list returned by <paramref name="change"/> and only then makes it current, so a
    /// failed write changes nothing. Null means there is nothing to change. Runs off the calling
    /// thread: encryption and file replacement can block, and callers include the window.
    /// </summary>
    private async Task<bool> ChangeAsync(
        Func<List<QueuedNotification>, List<QueuedNotification>?> change,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (change(_items) is not { } updated)
                return false;

            await Task.Run(
                () => _file.Write(JsonSerializer.SerializeToUtf8Bytes(updated)),
                CancellationToken.None).ConfigureAwait(false);

            _items = updated;
            _onHold.IntersectWith(updated.Select(item => item.Id));
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
