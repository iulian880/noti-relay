using System.Diagnostics;
using System.Net.Http;

namespace NotiRelay;

public sealed class DeliveryWorker
{
    private static readonly TimeSpan BackoffRecheckInterval = TimeSpan.FromSeconds(15);

    private readonly DeliveryQueue _queue;
    private readonly HttpClient _httpClient;
    private readonly Action<string> _log;
    private readonly SendingGate _gate;

    private readonly CancellationTokenSource _cancellation = new();
    private readonly object _lifecycleLock = new();

    // Used only by the worker loop.
    private readonly DeliveryOutage _outage = new();
    private readonly DeliveryThrottle _throttle = new();

    private Task? _workerTask;
    private bool _started;

    public DeliveryWorker(
        DeliveryQueue queue,
        HttpClient httpClient,
        Action<string> log,
        SendingGate gate)
    {
        _queue = queue;
        _httpClient = httpClient;
        _log = log;
        _gate = gate;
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
            _workerTask = ProcessQueueAsync(_cancellation.Token);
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

    private async Task ProcessQueueAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    DateTime nextSendUtc = _outage.PausedUntilUtc > _throttle.NextSendUtc
                        ? _outage.PausedUntilUtc
                        : _throttle.NextSendUtc;
                    TimeSpan remaining = nextSendUtc - DateTime.UtcNow;

                    if (remaining > TimeSpan.Zero)
                    {
                        // Recheck long pauses periodically in case the clock changes or the PC sleeps.
                        await Task.Delay(
                            remaining < BackoffRecheckInterval ? remaining : BackoffRecheckInterval,
                            cancellationToken);
                        continue;
                    }

                    if (!_gate.IsOpen)
                    {
                        await _gate.WaitUntilOpenAsync(cancellationToken);
                        continue;
                    }

                    var (item, nextRetryUtc) = await _queue.GetNextAttemptAsync(cancellationToken);

                    if (item is null)
                    {
                        TimeSpan wait = Timeout.InfiniteTimeSpan;
                        if (nextRetryUtc is { } retryUtc)
                        {
                            double milliseconds = (retryUtc - DateTime.UtcNow).TotalMilliseconds;
                            wait = TimeSpan.FromMilliseconds(
                                Math.Clamp(milliseconds, 1, BackoffRecheckInterval.TotalMilliseconds));
                        }

                        await _queue.WaitForEnqueueAsync(wait, cancellationToken);
                        continue;
                    }

                    if (!_gate.IsOpen)
                        continue;

                    var watch = Stopwatch.StartNew();

                    try
                    {
                        var client = new NtfyClient(
                            item.Topic,
                            _httpClient);

                        await client.SendMessageAsync(
                            item.Message,
                            item.Title,
                            item.Priority,
                            cancellationToken);

                        await SaveDeliveryConfirmationAsync(item.Id, cancellationToken);

                        DebugTrace.Line(
                            $"Delivered queue item {item.Id} in {watch.ElapsedMilliseconds} ms " +
                            $"(attempt {item.Attempts + 1}).");

                        string? recovered = _outage.RecordSuccess();

                        if (recovered is not null)
                            Report(recovered);

                        int pending =
                            await _queue.GetPendingCountAsync();

                        Report(
                            $"Notification delivered successfully. " +
                            $"Pending: {pending}.");

                        string? normalSpeed = _throttle.RecordSent(pending, DateTime.UtcNow);

                        if (normalSpeed is not null)
                            Report(normalSpeed);
                    }
                    catch (OperationCanceledException)
                        when (cancellationToken.IsCancellationRequested)
                    {
                        // Keep the item in the persistent queue.
                        // It can be retried after the next application start.
                        break;
                    }
                    catch (Exception ex)
                    {
                        int nextAttempt = item.Attempts + 1;
                        string reason = NtfyErrors.Describe(ex);

                        DebugTrace.Detail(
                            $"Delivery attempt {nextAttempt} for queue item {item.Id} failed " +
                            $"after {watch.ElapsedMilliseconds} ms " +
                            $"(affects the whole queue: {NtfyErrors.IsOutage(ex)})",
                            ex);

                        if (NtfyErrors.IsRateLimit(ex))
                        {
                            // Not the message's fault: keep it first in line and slow down.
                            string? slowDown = _throttle.RecordRateLimited(
                                await _queue.GetPendingCountAsync(),
                                DateTime.UtcNow);

                            if (slowDown is not null)
                                Report(slowDown);

                            continue;
                        }

                        await _queue.MarkFailedAsync(item.Id, reason);

                        if (NtfyErrors.IsOutage(ex))
                        {
                            // One line when the outage starts or changes, not one per item.
                            string? line = _outage.RecordFailure(
                                reason,
                                await _queue.GetPendingCountAsync(),
                                DateTime.UtcNow);

                            if (line is not null)
                                Report(line);

                            DebugTrace.Line(
                                "Delivery paused until " +
                                $"{_outage.PausedUntilUtc.ToLocalTime():HH:mm:ss}.");
                        }
                        else
                        {
                            Report(
                                $"Delivery rejected (attempt {nextAttempt}): {reason}. " +
                                "Retrying later.");
                        }
                    }
                }
                catch (OperationCanceledException)
                    when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    DebugTrace.Detail("Delivery worker error", ex);

                    Report(
                        $"Delivery worker error: {ex.GetType().Name}");

                    await Task.Delay(
                        5000,
                        cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            Report("Delivery worker stopped.");
        }
    }

    private async Task SaveDeliveryConfirmationAsync(string id, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await _queue.MarkSentAsync(id);
                return;
            }
            catch (Exception ex)
            {
                // ntfy already accepted the message. Retry the local write only.
                DebugTrace.Detail("Could not save confirmation of delivery", ex);
                Report("Notification sent; could not save its delivery status locally. Retrying the save.");
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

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
