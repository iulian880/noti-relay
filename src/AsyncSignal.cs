namespace NotiRelay;

/// <summary>Coalesces notifications for one consumer, including signals sent before it waits.</summary>
internal sealed class AsyncSignal
{
    private readonly SemaphoreSlim _pending = new(0, 1);

    public void Set()
    {
        lock (_pending)
        {
            if (_pending.CurrentCount == 0)
                _pending.Release();
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _pending.WaitAsync(timeout, cancellationToken);
}
