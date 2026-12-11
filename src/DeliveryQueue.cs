using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace NotiRelay;

/// <summary>The queue at one moment: item ids and the oldest item's creation time.</summary>
public sealed record PendingSnapshot(IReadOnlyList<string> Ids, DateTime? OldestCreatedUtc)
{
    public static readonly PendingSnapshot Empty = new(Array.Empty<string>(), null);
}

public sealed class DeliveryQueue
{
    private const int MaxPendingItems = 500;

    private readonly string _storagePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncSignal _enqueued = new();

    private List<QueuedNotification> _items;

    public string? RecoveryWarning { get; private set; }

    public DeliveryQueue()
    {
        string directory = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "NotiRelay");

        Directory.CreateDirectory(directory);

        _storagePath = Path.Combine(
            directory,
            "delivery-queue.dat");

        _items = LoadQueue();
    }

    private List<QueuedNotification> LoadQueue()
    {
        if (!File.Exists(_storagePath))
            return new List<QueuedNotification>();

        try
        {
            byte[] encrypted = File.ReadAllBytes(_storagePath);

            byte[] decrypted = ProtectedData.Unprotect(
                encrypted,
                null,
                DataProtectionScope.CurrentUser);

            try
            {
                return JsonSerializer.Deserialize<List<QueuedNotification>>(
                    decrypted) ?? new List<QueuedNotification>();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(decrypted);
            }
        }
        catch (Exception ex) when (
            ex is CryptographicException ||
            ex is JsonException ||
            ex is FormatException)
        {
            string backupPath = _storagePath +
                ".unreadable-" +
                DateTime.UtcNow.ToString("yyyyMMddHHmmss");

            File.Move(_storagePath, backupPath);

            RecoveryWarning =
                "The previous delivery queue could not be read. " +
                "The original file was preserved as " +
                Path.GetFileName(backupPath) +
                ". Pending notifications were not recovered.";

            return new List<QueuedNotification>();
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

        await _gate.WaitAsync();

        try
        {
            if (_items.Any(item => item.Id == id))
                return false;

            if (_items.Count >= MaxPendingItems)
            {
                throw new InvalidOperationException(
                    "Delivery queue is full. Pending notifications were not discarded.");
            }

            DateTime now = DateTime.UtcNow;
            var item = new QueuedNotification
            {
                Id = id,
                Message = message,
                Title = title,
                Priority = priority,
                Topic = topic,
                CreatedAtUtc = now,
                NextAttemptUtc = now,
                Origin = origin,
                Attempts = 0
            };

            _items.Add(item);

            try
            {
                await SaveQueueLockedAsync().ConfigureAwait(false);
            }
            catch
            {
                _items.Remove(item);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }

        _enqueued.Set();
        return true;
    }

    internal Task WaitForEnqueueAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _enqueued.WaitAsync(timeout, cancellationToken);

    internal async Task<(QueuedNotification? Item, DateTime? NextRetryUtc)> GetNextAttemptAsync(
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            DateTime now = DateTime.UtcNow;

            QueuedNotification? due = _items
                .Where(item => item.NextAttemptUtc <= now)
                .MinBy(item => item.CreatedAtUtc);

            DateTime? nextRetryUtc = due is null && _items.Count > 0
                ? _items.Min(item => item.NextAttemptUtc)
                : null;

            return (due, nextRetryUtc);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkSentAsync(string id)
    {
        await _gate.WaitAsync();

        try
        {
            int index = _items.FindIndex(item => item.Id == id);

            if (index < 0)
                return;

            var removed = _items[index];

            _items.RemoveAt(index);

            try
            {
                await SaveQueueLockedAsync().ConfigureAwait(false);
            }
            catch
            {
                _items.Insert(index, removed);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkFailedAsync(string id, string error)
    {
        await _gate.WaitAsync();

        try
        {
            int index = _items.FindIndex(item => item.Id == id);

            if (index < 0)
                return;

            var previous = _items[index];

            int attempts = previous.Attempts + 1;

            double delaySeconds = Math.Min(
                300,
                5 * Math.Pow(2, attempts - 1));

            string safeError = string.IsNullOrWhiteSpace(error)
                ? "Delivery failed."
                : error[..Math.Min(error.Length, 200)];

            var updated = previous with
            {
                Attempts = attempts,
                NextAttemptUtc = DateTime.UtcNow.AddSeconds(delaySeconds),
                LastError = safeError
            };

            _items[index] = updated;

            try
            {
                await SaveQueueLockedAsync().ConfigureAwait(false);
            }
            catch
            {
                _items[index] = previous;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> GetPendingCountAsync()
    {
        await _gate.WaitAsync();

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
        await _gate.WaitAsync(cancellationToken);

        try
        {
            return _items.OrderBy(item => item.CreatedAtUtc).Select(DeliveryActivity.Pending).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<bool> ScheduleRetryEarlierAsync(string id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            int index = _items.FindIndex(item => item.Id == id);
            DateTime now = DateTime.UtcNow;
            if (index < 0 || _items[index].Attempts == 0 || _items[index].NextAttemptUtc <= now)
                return false;

            QueuedNotification previous = _items[index];
            _items[index] = previous with { NextAttemptUtc = now };

            try
            {
                await SaveQueueLockedAsync().ConfigureAwait(false);
            }
            catch
            {
                _items[index] = previous;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }

        _enqueued.Set();
        return true;
    }

    public async Task<PendingSnapshot> GetPendingSnapshotAsync()
    {
        await _gate.WaitAsync();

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

    /// <summary>Removes the listed items that are still queued; returns how many were removed.</summary>
    public async Task<int> RemoveAsync(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0)
            return 0;

        var wanted = new HashSet<string>(ids, StringComparer.Ordinal);

        await _gate.WaitAsync();

        try
        {
            List<QueuedNotification> previous = _items;
            List<QueuedNotification> kept = _items
                .Where(item => !wanted.Contains(item.Id))
                .ToList();

            int removed = previous.Count - kept.Count;

            if (removed == 0)
                return 0;

            _items = kept;

            try
            {
                await SaveQueueLockedAsync().ConfigureAwait(false);
            }
            catch
            {
                _items = previous;
                throw;
            }

            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Keep the queue gate until the durable write or rollback finishes. Serialization,
    // DPAPI and file replacement can all block, including for callers on the WPF dispatcher.
    private Task SaveQueueLockedAsync() => Task.Run(SaveQueueLocked);

    private void SaveQueueLocked()
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(_items);

        byte[] encrypted = ProtectedData.Protect(
            plain,
            null,
            DataProtectionScope.CurrentUser);

        string temporaryPath = _storagePath + ".tmp";

        try
        {
            File.WriteAllBytes(temporaryPath, encrypted);

            File.Move(
                temporaryPath,
                _storagePath,
                overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(encrypted);

            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}
