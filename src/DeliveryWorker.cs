using System.Diagnostics;
using System.Net.Http;

namespace NotiRelay;

/// <summary>
/// Sends queued notifications to ntfy.sh, one at a time and each as soon as it is queued. When
/// many wait, or ntfy asks to slow down, it joins them (see DeliveryBatch).
/// </summary>
public sealed class DeliveryWorker
{
    private static readonly TimeSpan BackoffRecheckInterval = TimeSpan.FromSeconds(15);
    private const int RecentDeliveryLimit = 30;
    private const int OutageProbeItems = 5;

    private readonly DeliveryQueue _queue;
    private readonly HttpClient _httpClient;
    private readonly Action<string> _log;
    private readonly SendingGate _gate;

    private readonly CancellationTokenSource _cancellation = new();
    private readonly object _lifecycleLock = new();

    private readonly object _activityLock = new();
    private readonly DeliveryOutage _outage;
    private readonly DeliveryThrottle _throttle = new();
    private readonly AsyncSignal _retryRequested = new();
    private readonly Queue<DeliveryMeasurement> _recent = new();
    private string? _activeId;
    private bool _savingConfirmation;

    // Used only by the worker loop. Items whose last attempt looked like an outage: during the
    // outage another item is tried first, so one bad item cannot block the rest.
    private readonly HashSet<string> _failedInOutage = new(StringComparer.Ordinal);

    // After ntfy refuses a joined message, its items are sent one by one to find the bad one.
    private int _sendSingly;

    private Task? _workerTask;
    private bool _started;

    private DateTime TransportReadyUtc => _outage.PausedUntilUtc > _throttle.NextSendUtc
        ? _outage.PausedUntilUtc
        : _throttle.NextSendUtc;

    public DeliveryWorker(
        DeliveryQueue queue,
        HttpClient httpClient,
        Action<string> log,
        SendingGate gate)
        : this(queue, httpClient, log, gate, new DeliveryOutage())
    {
    }

    internal DeliveryWorker(
        DeliveryQueue queue,
        HttpClient httpClient,
        Action<string> log,
        SendingGate gate,
        DeliveryOutage outage)
    {
        _queue = queue;
        _httpClient = httpClient;
        _log = log;
        _gate = gate;
        _outage = outage;
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_started)
                return;

            if (_cancellation.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    "A stopped delivery worker cannot be restarted.");
            }

            _started = true;
            _workerTask = Task.Run(() => ProcessQueueAsync(_cancellation.Token));
        }

        Report("Delivery worker started.");
    }

    // Backward-compatible cancellation request.
    // New application shutdown code should use StopAsync().
    public void Stop()
    {
        _cancellation.Cancel();
    }

    // Requests cancellation and waits until the worker has actually stopped.
    public async Task StopAsync()
    {
        Task? workerTask;

        lock (_lifecycleLock)
        {
            _cancellation.Cancel();
            workerTask = _workerTask;
        }

        if (workerTask is not null)
        {
            try
            {
                await workerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }
    }

    internal async Task<DeliveryActivitySnapshot> GetActivityAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<PendingDelivery> pending = await _queue.GetPendingDeliveriesAsync(cancellationToken);

        lock (_activityLock)
        {
            DateTime nowUtc = DateTime.UtcNow;
            DateTime readyUtc = TransportReadyUtc;
            DateTimeOffset? readyAt = readyUtc > nowUtc ? DeliveryActivity.AsUtc(readyUtc) : null;
            // Also set while an attempt is under way in an outage: it is not over until one succeeds.
            string? reason = readyAt.HasValue && _throttle.NextSendUtc > _outage.PausedUntilUtc
                ? "ntfy.sh rate limit reached (429)"
                : _outage.LastReason;

            return new DeliveryActivitySnapshot(
                pending, _recent.Reverse().ToArray(), _activeId, _savingConfirmation,
                !_gate.IsOpen, readyAt, reason,
                CanRetryTransport: _throttle.NextSendUtc > nowUtc
                    ? _throttle.CanRetryEarlier(nowUtc)
                    : _outage.IsActive);
        }
    }

    internal async Task<bool> RetryEarlierAsync(string id, CancellationToken cancellationToken)
    {
        if (!_gate.IsOpen || _cancellation.IsCancellationRequested)
            return false;

        lock (_activityLock)
        {
            if (_activeId == id)
                return false;
        }

        bool scheduled = await _queue.ScheduleRetryEarlierAsync(id, cancellationToken);
        return TryEndPause() || scheduled;
    }

    /// <summary>
    /// The network changed or the PC woke up: if ntfy.sh was unreachable or refused more messages,
    /// try again now instead of at the end of the pause.
    /// </summary>
    public void ConnectionMayBeBack() => TryEndPause();

    private bool TryEndPause()
    {
        lock (_activityLock)
        {
            DateTime nowUtc = DateTime.UtcNow;
            bool outageEnded = _outage.TryRetryEarlier(nowUtc);
            bool limitEnded = _throttle.TryRetryEarlier(nowUtc);
            if (!outageEnded && !limitEnded)
                return false;
        }

        _retryRequested.Set();
        return true;
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ProcessNextAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                DebugTrace.Detail("Delivery worker error", ex);
                Report($"Delivery worker error: {ex.GetType().Name}");

                try
                {
                    await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        Report("Delivery worker stopped.");
    }

    // One step: wait for what holds sending, or send what is next.
    private async Task ProcessNextAsync(CancellationToken cancellationToken)
    {
        TimeSpan remaining;
        lock (_activityLock)
            remaining = TransportReadyUtc - DateTime.UtcNow;

        if (remaining > TimeSpan.Zero)
        {
            // Recheck long pauses periodically in case the clock changes or the PC sleeps.
            await _retryRequested.WaitAsync(Shorter(remaining, BackoffRecheckInterval), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!_gate.IsOpen)
        {
            await _gate.WaitUntilOpenAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var (due, nextRetryUtc) = await _queue.GetDueAsync(cancellationToken).ConfigureAwait(false);

        if (due.Count == 0)
        {
            string? normalSpeed;
            lock (_activityLock)
                normalSpeed = _throttle.RecordIdle();

            if (normalSpeed is not null)
                Report(normalSpeed);

            TimeSpan wait = nextRetryUtc is { } retryUtc
                ? Shorter(retryUtc - DateTime.UtcNow, BackoffRecheckInterval)
                : Timeout.InfiniteTimeSpan;

            await _queue.WaitForChangeAsync(wait, cancellationToken).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<QueuedNotification> batch = ChooseBatch(due);

        if (!_gate.IsOpen)
            return;

        await SendAsync(batch, cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyList<QueuedNotification> ChooseBatch(IReadOnlyList<QueuedNotification> due)
    {
        QueuedNotification oldest = due[0];

        if (_outage.IsActive)
        {
            // Try with a single item, preferably one of the oldest that has not failed yet.
            return [due.Take(OutageProbeItems).FirstOrDefault(item => !_failedInOutage.Contains(item.Id)) ?? oldest];
        }

        // An item that failed in an outage goes alone: if it fails again, only it is at fault.
        if (_failedInOutage.Contains(oldest.Id))
            return [oldest];

        if (_sendSingly > 0)
        {
            _sendSingly--;
            return [oldest];
        }

        return DeliveryBatch.Next(
            due.Where(item => !_failedInOutage.Contains(item.Id)).ToList(), join: _throttle.IsActive);
    }

    private async Task SendAsync(IReadOnlyList<QueuedNotification> batch, CancellationToken cancellationToken)
    {
        lock (_activityLock)
            _activeId = batch[0].Id;

        DateTimeOffset requestAtUtc = DateTimeOffset.UtcNow;
        var watch = Stopwatch.StartNew();

        try
        {
            var (title, body, priority) = DeliveryBatch.Compose(batch);

            await new NtfyClient(batch[0].Topic, _httpClient)
                .SendMessageAsync(body, title, priority, cancellationToken).ConfigureAwait(false);

            await CompleteAsync(batch, requestAtUtc, watch.Elapsed, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Everything stays in the saved queue and is offered on the next start.
            throw;
        }
        catch (Exception ex)
        {
            await HandleFailureAsync(batch, ex, watch.ElapsedMilliseconds).ConfigureAwait(false);
        }
        finally
        {
            lock (_activityLock)
            {
                _activeId = null;
                _savingConfirmation = false;
            }
        }
    }

    private async Task CompleteAsync(
        IReadOnlyList<QueuedNotification> batch,
        DateTimeOffset requestAtUtc,
        TimeSpan httpElapsed,
        CancellationToken cancellationToken)
    {
        DateTimeOffset acceptedAtUtc = DateTimeOffset.UtcNow;

        lock (_activityLock)
        {
            foreach (QueuedNotification item in batch)
            {
                if (_recent.Count == RecentDeliveryLimit)
                    _recent.Dequeue();
                _recent.Enqueue(DeliveryActivity.Measure(item, requestAtUtc, acceptedAtUtc, httpElapsed));
            }

            _savingConfirmation = true;
        }

        await SaveDeliveryConfirmationAsync(batch, cancellationToken).ConfigureAwait(false);

        foreach (QueuedNotification item in batch)
            _failedInOutage.Remove(item.Id);

        DebugTrace.Line(
            $"Delivered {batch.Count} queue item(s) from {batch[0].Id} in {httpElapsed.TotalMilliseconds:0} ms " +
            $"(attempt {batch[0].Attempts + 1}).");

        string? recovered;
        lock (_activityLock)
        {
            recovered = _outage.RecordSuccess();
            _throttle.RecordSent(DateTime.UtcNow);
        }

        if (recovered is not null)
            Report(recovered);

        int pending = await _queue.GetPendingCountAsync().ConfigureAwait(false);

        Report(batch.Count == 1
            ? $"Notification delivered successfully. Pending: {pending}."
            : $"{batch.Count} notifications delivered together. Pending: {pending}.");
    }

    private async Task HandleFailureAsync(IReadOnlyList<QueuedNotification> batch, Exception ex, long elapsedMs)
    {
        QueuedNotification first = batch[0];
        string reason = DebugLogFile.Redact(NtfyErrors.Describe(ex), first.Topic);
        bool outage = NtfyErrors.IsOutage(ex);

        DebugTrace.Detail(
            $"Delivery of {batch.Count} queue item(s) from {first.Id} failed after {elapsedMs} ms " +
            $"(affects the whole queue: {outage})",
            ex);

        if (NtfyErrors.IsRateLimit(ex))
        {
            // Not the message's fault: keep it first in line and slow down.
            int waiting = await _queue.GetPendingCountAsync().ConfigureAwait(false);
            string? slowDown;
            lock (_activityLock)
            {
                slowDown = _throttle.RecordRateLimited(
                    waiting, DateTime.UtcNow, (ex as NtfyRateLimitException)?.RetryAfter);
            }

            if (slowDown is not null)
                Report(slowDown);

            return;
        }

        // Failing again right after another item went through means it is this item, unless there
        // was no connection at all: then the network was lost again.
        bool onlyThisItem = !_outage.IsActive && batch.Count == 1 && _failedInOutage.Contains(first.Id) &&
                            !NtfyErrors.IsUnreachable(ex);

        if (outage && !onlyThisItem)
        {
            foreach (QueuedNotification item in batch)
                _failedInOutage.Add(item.Id);

            // One line when the outage starts or changes, not one per attempt.
            int waiting = await _queue.GetPendingCountAsync().ConfigureAwait(false);
            string? line;
            lock (_activityLock)
                line = _outage.RecordFailure(reason, waiting, DateTime.UtcNow);

            if (line is not null)
                Report(line);

            DebugTrace.Line($"Delivery paused until {_outage.PausedUntilUtc.ToLocalTime():HH:mm:ss}.");
            return;
        }

        if (batch.Count > 1)
        {
            _sendSingly = batch.Count;
            Report($"Joined delivery rejected: {reason}. Sending the {batch.Count} notifications one by one.");
            return;
        }

        await _queue.MarkFailedAsync(first.Id, reason).ConfigureAwait(false);
        Report($"Delivery rejected (attempt {first.Attempts + 1}): {reason}. Retrying later.");
    }

    private async Task SaveDeliveryConfirmationAsync(
        IReadOnlyList<QueuedNotification> batch, CancellationToken cancellationToken)
    {
        string[] ids = batch.Select(item => item.Id).ToArray();

        while (true)
        {
            try
            {
                await _queue.RemoveAsync(ids).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                // ntfy already accepted the message. Retry the local write only.
                DebugTrace.Detail("Could not save confirmation of delivery", ex);
                Report("Notification sent; could not save its delivery status locally. Retrying the save.");
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static TimeSpan Shorter(TimeSpan wait, TimeSpan limit) =>
        TimeSpan.FromMilliseconds(Math.Clamp(wait.TotalMilliseconds, 1, limit.TotalMilliseconds));

    private void Report(string message)
    {
        try
        {
            _log(message);
        }
        catch
        {
            // Logging must never stop notification delivery.
        }
    }
}
