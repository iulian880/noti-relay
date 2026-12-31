namespace NotiRelay;

/// <summary>
/// Closed while the user has pressed Stop sending. Closing it stops sending before the next
/// notification (a request already in flight finishes). Thread-safe; platform-neutral so it is
/// unit-tested on any OS.
/// </summary>
public sealed class SendingGate
{
    private readonly AsyncSignal _opened = new();
    private volatile bool _closed;

    public bool IsOpen => !_closed;

    public void Close() => _closed = true;

    public void Open()
    {
        _closed = false;
        _opened.Set();
    }

    internal async Task WaitUntilOpenAsync(CancellationToken cancellationToken)
    {
        while (!IsOpen)
            await _opened.WaitAsync(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Ignores a repeat of the same action inside a short window, so a double-click on
/// Stop sending does not stop and immediately resume.
/// </summary>
public sealed class ActionDebounce
{
    private readonly TimeSpan _window;
    private DateTime _lastAcceptedUtc = DateTime.MinValue;

    public ActionDebounce(TimeSpan window) => _window = window;

    public bool TryAccept(DateTime nowUtc)
    {
        if (nowUtc - _lastAcceptedUtc < _window)
            return false;

        _lastAcceptedUtc = nowUtc;
        return true;
    }
}
