using System.Diagnostics;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace NotiRelay;

/// <summary>An Outlook notification that appeared while NotiRelay was closed.</summary>
internal sealed record MissedOutlookToast(
    string Text, DateTimeOffset CreatedAt, DateTimeOffset DetectedAtUtc, string QueueId);

/// <summary>
/// Queues new Outlook notifications shown by Windows. Windows offers desktop apps no event for
/// this (NotificationChanged fails with "Element not found"), so the list is read every 2 s, in
/// the background. When Windows answers slowly the pause grows, so reading never takes more than
/// about 2% of the time.
/// </summary>
internal sealed class OutlookToastWatcher
{
    private static readonly TimeSpan ShortestPause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(10);
    private const int PausePerReadTime = 50;
    private const int MaxTextLength = 2500;

    private readonly DeliveryQueue _queue;
    private readonly Func<string> _getTopic;
    private readonly Action<string, Exception?> _log;
    private readonly Action _onForwarded;

    private readonly HashSet<uint> _seen = [];
    private UserNotificationListener? _listener;
    private CancellationTokenSource? _cancellation;
    private Task _loop = Task.CompletedTask;
    private string? _lastError;

    /// <param name="onForwarded">Called in the background after a notification was queued.</param>
    public OutlookToastWatcher(
        DeliveryQueue queue, Func<string> getTopic, Action<string, Exception?> log, Action onForwarded)
    {
        _queue = queue;
        _getTopic = getTopic;
        _log = log;
        _onForwarded = onForwarded;
    }

    /// <summary>Asks Windows for access to notifications if needed. Call on the UI thread.</summary>
    public async Task<UserNotificationListenerAccessStatus> RequestAccessAsync()
    {
        _listener ??= UserNotificationListener.Current;

        UserNotificationListenerAccessStatus access = _listener.GetAccessStatus();

        return access == UserNotificationListenerAccessStatus.Allowed
            ? access
            : await _listener.RequestAccessAsync();
    }

    /// <summary>
    /// Starts watching. What is already on screen is not forwarded; the Outlook ones newer than
    /// <paramref name="missedSince"/> are returned so the user can be asked about them.
    /// </summary>
    public async Task<(int Existing, List<MissedOutlookToast> Missed)> StartAsync(DateTimeOffset? missedSince)
    {
        UserNotificationListener listener = _listener
            ?? throw new InvalidOperationException("Request notification access first.");

        Stop();
        await _loop;

        IReadOnlyList<UserNotification> current = await listener.GetNotificationsAsync(NotificationKinds.Toast);
        DateTimeOffset detectedAtUtc = DateTimeOffset.UtcNow;
        var missed = new List<MissedOutlookToast>();

        _seen.Clear();
        _lastError = null;

        foreach (UserNotification toast in current)
        {
            _seen.Add(toast.Id);

            if (MissedMessages.IsMissedOutlook(toast.CreationTime, missedSince) &&
                TryReadOutlook(toast) is { } text)
            {
                missed.Add(new MissedOutlookToast(text, toast.CreationTime, detectedAtUtc, QueueId(toast)));
            }
        }

        _cancellation = new CancellationTokenSource();
        CancellationToken token = _cancellation.Token;
        _loop = Task.Run(() => RunAsync(listener, token));

        return (current.Count, missed);
    }

    public void Stop()
    {
        _cancellation?.Cancel();
        _cancellation = null;
    }

    private async Task RunAsync(UserNotificationListener listener, CancellationToken cancellationToken)
    {
        TimeSpan pause = ShortestPause;

        while (true)
        {
            try
            {
                await Task.Delay(pause, cancellationToken);

                var watch = Stopwatch.StartNew();
                IReadOnlyList<UserNotification> toasts =
                    await listener.GetNotificationsAsync(NotificationKinds.Toast);
                DateTimeOffset detectedAtUtc = DateTimeOffset.UtcNow;

                pause = TimeSpan.FromMilliseconds(Math.Clamp(
                    watch.Elapsed.TotalMilliseconds * PausePerReadTime,
                    ShortestPause.TotalMilliseconds, LongestPause.TotalMilliseconds));

                foreach (UserNotification toast in toasts)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (_seen.Contains(toast.Id))
                        continue;

                    if (TryReadOutlook(toast) is { } text)
                        await ForwardAsync(toast, text, detectedAtUtc);

                    // Only now: a failed save is tried again on the next read.
                    _seen.Add(toast.Id);
                }

                _lastError = null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Said once, not every 2 s.
                if (ex.Message != _lastError)
                    _log("Windows notification detection/queue error: " + ex.Message, ex);

                _lastError = ex.Message;
            }
        }
    }

    private async Task ForwardAsync(UserNotification toast, string text, DateTimeOffset detectedAtUtc)
    {
        bool added = await _queue.EnqueueAsync(
            QueueId(toast),
            text,
            "OUTLOOK",
            "urgent",
            _getTopic(),
            new DeliveryOrigin(NotificationCategory.Outlook, detectedAtUtc, toast.CreationTime));

        _onForwarded();

        _log(added
            ? "Outlook notification saved to delivery queue."
            : "Outlook notification already exists in delivery queue.", null);
    }

    private static string QueueId(UserNotification toast) =>
        $"{toast.Id}:{toast.CreationTime.UtcDateTime.Ticks}";

    // Null for other apps and for notifications without readable text. Teams messages come from
    // the OneDrive inbox, not from here.
    private static string? TryReadOutlook(UserNotification toast)
    {
        try
        {
            string app = toast.AppInfo?.DisplayInfo?.DisplayName ?? string.Empty;

            if (!app.Contains("Outlook", StringComparison.OrdinalIgnoreCase))
                return null;

            NotificationBinding? binding = toast.Notification?.Visual?
                .GetBinding(KnownNotificationBindings.ToastGeneric);

            if (binding is null)
                return null;

            string text = string.Join('\n', binding.GetTextElements()
                .Select(element => element.Text?.Trim())
                .Where(line => !string.IsNullOrWhiteSpace(line)));

            if (text.Length == 0)
                return null;

            return text.Length > MaxTextLength ? text[..MaxTextLength] + "… [truncated]" : text;
        }
        catch (Exception ex)
        {
            DebugTrace.Detail("A Windows notification could not be read", ex);
            return null;
        }
    }
}
