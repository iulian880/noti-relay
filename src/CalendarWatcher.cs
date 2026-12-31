using System.IO;

namespace NotiRelay;

/// <summary>Where the meetings come from: Outlook, or a stand-in in tests.</summary>
internal interface ICalendarSource
{
    /// <summary>Why the last read returned null.</summary>
    string UnavailableReason { get; }

    /// <summary>Cheap: a value that changes when the calendar does; null when unavailable.</summary>
    string? ReadFingerprint();

    /// <summary>Expensive: meetings overlapping [fromLocal, toLocal); null when unavailable.</summary>
    IReadOnlyList<CalendarMeeting>? ReadMeetings(DateTime fromLocal, DateTime toLocal);
}

/// <summary>
/// Watches the classic Outlook calendar (today to +7 days) and queues: changes (new / moved /
/// cancelled), today's agenda once a day from 08:45, and a reminder 10 minutes before each
/// meeting. Reading all meetings makes Outlook itself stutter, so it is done only when a cheap
/// check says something changed, and every 10 minutes to be safe; reminders come from the last
/// read. The first read after start only records what exists. Everything goes through the
/// delivery queue, so Stop sending applies. The activity log never shows meeting titles.
/// </summary>
public sealed class CalendarWatcher
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan FullReadInterval = TimeSpan.FromMinutes(10);

    // Used when Outlook cannot tell cheaply whether something changed.
    internal static readonly TimeSpan BlindReadInterval = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan ReminderLead = TimeSpan.FromMinutes(10);
    public static readonly TimeOnly AgendaTime = new(8, 45);
    public const int WindowDays = 7;

    private readonly DeliveryQueue _queue;
    private readonly Func<string> _getTopic;
    private readonly Action<string> _log;
    private readonly ICalendarSource _source;
    private readonly string _statePath;
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _cancellation;
    private Task? _task;

    // Used only by the scan loop.
    private IReadOnlyList<CalendarMeeting>? _meetings;
    private DateTime _windowStart;
    private string? _fingerprint;
    private DateTime _nextCheck;
    private DateTime _nextFullRead;
    private bool _suspiciouslyEmpty;
    private bool _fingerprintFailed;
    private string? _lastStatus;
    private CalendarState? _state;

    internal CalendarWatcher(
        string stateDirectory,
        ICalendarSource source,
        DeliveryQueue queue,
        Func<string> getTopic,
        Action<string> log)
    {
        _source = source;
        _queue = queue;
        _getTopic = getTopic;
        _log = log;
        _statePath = Path.Combine(stateDirectory, "calendar-state.json");
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
                return _task is not null;
        }
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_task is not null)
                return;

            _cancellation = new CancellationTokenSource();
            CancellationToken token = _cancellation.Token;

            _meetings = null;
            _lastStatus = null;
            _task = Task.Run(() => RunAsync(token));
        }
    }

    public async Task StopAsync()
    {
        Task? task;
        CancellationTokenSource? cancellation;

        lock (_lifecycleLock)
        {
            task = _task;
            cancellation = _cancellation;
            _task = null;
            _cancellation = null;
        }

        if (task is null)
            return;

        cancellation?.Cancel();

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected.
        }
        finally
        {
            cancellation?.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ScanOnceAsync(DateTime.Now);
            }
            catch (Exception ex)
            {
                DebugTrace.Detail("Outlook calendar read failed", ex);
                ReportStatus("could not read the Outlook calendar (" + ex.GetType().Name +
                             "). Retrying.");
            }

            try
            {
                await Task.Delay(TickInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task ScanOnceAsync(DateTime now)
    {
        _state ??= CalendarState.Load(_statePath);

        var origin = new DeliveryOrigin(NotificationCategory.Calendar, DateTimeOffset.UtcNow);

        if (await RefreshAsync(now, origin) is not { } meetings)
            return;

        CalendarState state = _state!;
        bool changed = false;

        if (CalendarNotifications.IsAgendaDue(now, state.LastAgendaDate, AgendaTime))
        {
            IReadOnlyList<CalendarMeeting> agenda = CalendarNotifications.AgendaMeetings(meetings, now);

            if (agenda.Count > 0)
            {
                await EnqueueAsync(
                    $"cal:agenda:{now:yyyyMMdd}",
                    CalendarNotifications.AgendaBody(agenda),
                    CalendarNotifications.AgendaTitle(agenda.Count, now, AgendaTime),
                    // Android delays lower priorities while the phone is idle.
                    "high",
                    origin);

                _log($"Calendar: today's agenda queued ({agenda.Count} entries).");
            }

            state.LastAgendaDate = DateOnly.FromDateTime(now);
            changed = true;
        }

        foreach (CalendarMeeting meeting in CalendarNotifications.DueReminders(
                     meetings, now, ReminderLead, state.WasReminderSent))
        {
            string key = CalendarNotifications.ReminderKey(meeting);

            await EnqueueAsync(
                "cal:reminder:" + key,
                CalendarNotifications.ReminderBody(meeting),
                CalendarNotifications.ReminderTitle(meeting, now),
                "urgent",
                origin);

            state.MarkReminderSent(key, DateTime.UtcNow);
            changed = true;

            _log("Calendar: meeting reminder queued.");
        }

        int before = state.SentReminders.Count;
        state.Prune(DateTime.UtcNow);
        changed |= state.SentReminders.Count != before;

        if (changed)
        {
            try
            {
                state.Save();
            }
            catch (Exception ex)
            {
                DebugTrace.Detail("Could not save the calendar state", ex);
            }
        }
    }

    // The meetings to work with, read again from Outlook only when needed. Null when Outlook
    // is not available or its answer cannot be trusted yet.
    private async Task<IReadOnlyList<CalendarMeeting>?> RefreshAsync(DateTime now, DeliveryOrigin origin)
    {
        DateTime from = now.Date;
        bool current = _meetings is not null && _windowStart == from;

        if (current && IsAhead(_nextCheck, now, CheckInterval))
            return _suspiciouslyEmpty ? null : _meetings;

        string? fingerprint = TryReadFingerprint();

        if (fingerprint is null && !_fingerprintFailed)
        {
            ReportStatus(_source.UnavailableReason + " Waiting for it.");
            return null;
        }

        _nextCheck = now + CheckInterval;

        if (current && !_suspiciouslyEmpty && fingerprint == _fingerprint &&
            IsAhead(_nextFullRead, now, FullReadInterval))
        {
            return _meetings;
        }

        DateTime to = from.AddDays(WindowDays);
        IReadOnlyList<CalendarMeeting>? meetings = _source.ReadMeetings(from, to);

        if (meetings is null)
        {
            _nextCheck = now;
            ReportStatus(_source.UnavailableReason + " Waiting for it.");
            return null;
        }

        ReportStatus($"watching the Outlook calendar (next {WindowDays} days).");
        DebugTrace.Line($"Outlook calendar read: {meetings.Count} entries.");

        // An empty read right after a full one is more likely Outlook starting or closing
        // than a cleared calendar; keeping the last read avoids a burst of "new meeting"
        // notifications when the entries come back.
        _suspiciouslyEmpty = meetings.Count == 0 && _meetings is { Count: > 0 };

        if (_suspiciouslyEmpty)
        {
            DebugTrace.Line("Outlook calendar returned no entries; keeping the previous read.");
            return null;
        }

        if (_meetings is not null)
        {
            foreach (CalendarChange change in CalendarNotifications.Diff(
                         _meetings, meetings, now, _windowStart.AddDays(WindowDays)))
            {
                await EnqueueAsync(
                    $"cal:{change.Kind}:{change.Meeting.Key}:{DateTime.UtcNow.Ticks}",
                    CalendarNotifications.ChangeBody(change, now),
                    CalendarNotifications.ChangeTitle(change),
                    "high",
                    origin);

                _log($"Calendar: meeting {change.Kind.ToString().ToLowerInvariant()}, notification queued.");
            }
        }

        _meetings = meetings;
        _windowStart = from;
        _fingerprint = fingerprint;
        _nextFullRead = now + (_fingerprintFailed ? BlindReadInterval : FullReadInterval);
        return meetings;
    }

    private string? TryReadFingerprint()
    {
        try
        {
            string? fingerprint = _source.ReadFingerprint();
            _fingerprintFailed = false;
            return fingerprint;
        }
        catch (Exception ex)
        {
            DebugTrace.Detail("Outlook cannot say whether the calendar changed; reading it all", ex);
            _fingerprintFailed = true;
            return null;
        }
    }

    // Local time jumps at the clock change; a moment too far ahead is not waited for.
    private static bool IsAhead(DateTime moment, DateTime now, TimeSpan atMost) =>
        moment > now && moment - now <= atMost;

    private Task EnqueueAsync(string id, string body, string title, string priority, DeliveryOrigin origin) =>
        _queue.EnqueueAsync(id, body, title, priority, _getTopic(), origin);

    // One line per change of status, not one per scan.
    private void ReportStatus(string status)
    {
        if (status == _lastStatus)
            return;

        _lastStatus = status;
        _log("Calendar: " + status);
    }
}
