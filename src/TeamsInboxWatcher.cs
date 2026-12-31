
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace NotiRelay;

public sealed class TeamsInboxWatcher
{
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ChangeDebounce = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan FileStabilityDelay = TimeSpan.FromMilliseconds(250);
    private const int MaxChangedPaths = 1000;

    // A file that still cannot be parsed after this many attempts (about one minute)
    // is skipped instead of retried forever.
    internal const int MaxProcessingAttempts = 10;

    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(6);

    private readonly DeliveryQueue _queue;
    private readonly Func<string> _topicProvider;
    private readonly Action<string> _log;
    private readonly Action? _onOlderHeld;
    private readonly AsyncSignal _inboxChanged = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _changesLock = new();
    private HashSet<string> _changedPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _rescanRequested;

    private readonly ProcessedMessages _processed;
    private readonly ProtectedFile _baselineFile;
    private readonly HashSet<string> _baselineFileNames;

    private readonly Dictionary<string, FileState> _fileStates =
        new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cancellation;
    private Task? _workerTask;
    private string _inboxPath = string.Empty;

    // Messages from before monitoring started, held until the user answers: found at
    // launch, or read later (OneDrive still syncing, PC woke up). Thread-safe.
    private readonly HeldTeamsMessages _held = new();
    private bool _heldTopicWarningShown;

    // Counted during one inbox scan, reported once after it.
    private int _scanHeld;
    private int _scanSkipped;

    public string? RecoveryWarning { get; private set; }

    /// <summary>How long one file may take to read before the others go ahead.</summary>
    internal TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(3);

    internal Func<string, Task<string>> ReadFile { get; init; } = path => File.ReadAllTextAsync(path);

    /// <param name="onOlderHeld">
    /// Called on the worker thread when old messages were held after monitoring started,
    /// so the UI can ask about them.
    /// </param>
    internal TeamsInboxWatcher(
        string stateDirectory,
        IByteProtection protection,
        DeliveryQueue queue,
        Func<string> topicProvider,
        Action<string> log,
        Action? onOlderHeld = null)
    {
        _queue = queue;
        _topicProvider = topicProvider;
        _log = log;
        _onOlderHeld = onOlderHeld;

        Directory.CreateDirectory(stateDirectory);

        _processed = new ProcessedMessages(stateDirectory, protection);
        RecoveryWarning = _processed.RecoveryWarning;
        _baselineFile = new ProtectedFile(Path.Combine(stateDirectory, "teams-inbox-baseline.dat"), protection);
        _baselineFileNames = LoadBaselineFileNames();
    }

    /// <summary>
    /// Applies startup retention and returns recent unprocessed messages for the launch question.
    /// Call before starting monitoring.
    /// </summary>
    internal IReadOnlyList<MissedTeamsMessage> PrepareAtStartup(
        string inboxPath,
        DateTimeOffset launchTime,
        bool collectMissed,
        CancellationToken cancellationToken)
    {
        if (_workerTask is not null)
        {
            throw new InvalidOperationException(
                "Stop Teams monitoring before preparing the inbox.");
        }

        // On the first run, Start baselines the files retained by the cleanup.
        TeamsInboxStartupResult scan = TeamsInboxStartup.Scan(
            inboxPath, launchTime, collectMissed && _baselineFile.Exists, cancellationToken);
        if (scan.RemovedFiles > 0)
        {
            Report($"Teams inbox cleanup removed {scan.RemovedFiles} message file(s) older than 48 hours.");
        }

        if (scan.UnavailableFiles > 0)
        {
            Report($"Teams inbox cleanup left {scan.UnavailableFiles} file(s) that were unavailable or changing.");
        }

        return MissedMessages.SelectUnsent(
            scan.RecentMessages.Where(file => (file.Message.CreatedAt ?? file.FileTimeUtc) < launchTime),
            _baselineFileNames,
            _processed.Keys);
    }

    /// <summary>Held messages from before that the user has not answered yet, oldest first.</summary>
    public IReadOnlyList<MissedTeamsMessage> UndecidedHeld() => _held.Undecided();

    /// <summary>
    /// Records the user's answer. Yes sends exactly <paramref name="askedKeys"/>; No skips
    /// everything held and every old message still to arrive in this run. The worker
    /// applies it on its own thread at the start of its next loop.
    /// </summary>
    public void ResolveHeld(bool send, IEnumerable<string> askedKeys)
    {
        _held.Resolve(send, askedKeys);
        _inboxChanged.Set();
    }

    public async Task StartAsync(
        string inboxPath,
        IReadOnlyList<MissedTeamsMessage>? held = null,
        DateTimeOffset? launchTime = null,
        CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_workerTask is not null)
                return;

            await Task.Run(
                () => PrepareMonitoring(inboxPath, held, launchTime, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            _cancellation = new CancellationTokenSource();
            CancellationToken workerToken = _cancellation.Token;
            _workerTask = Task.Run(() => RunAsync(workerToken));
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private void PrepareMonitoring(
        string inboxPath,
        IReadOnlyList<MissedTeamsMessage>? held,
        DateTimeOffset? launchTime,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(inboxPath))
            throw new ArgumentException("Teams inbox path is empty.");

        if (!Directory.Exists(inboxPath))
        {
            throw new DirectoryNotFoundException(
                "Teams inbox folder does not exist: " + inboxPath);
        }

        _inboxPath = Path.GetFullPath(inboxPath);

        // First run: ignore files from before startup, keeping arrivals during cleanup live.
        if (!_baselineFile.Exists)
        {
            string[] existingFiles = Directory.GetFiles(
                _inboxPath,
                "*.json",
                SearchOption.TopDirectoryOnly);

            int ignored = 0;
            foreach (string path in existingFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = new FileInfo(path);

                if (launchTime is { } started && info.LastWriteTimeUtc >= started.UtcDateTime)
                    continue;

                _baselineFileNames.Add(Path.GetFileName(path));
                ignored++;

                _fileStates[path] = new FileState(
                    info.Length,
                    info.LastWriteTimeUtc)
                {
                    Processed = true
                };
            }

            SaveBaselineFileNames();

            Report(
                $"Initial Teams inbox baseline created. " +
                $"Existing files ignored: {ignored}.");
        }
        else
        {
            // Restore the original baseline after application restart.
            foreach (string path in Directory.GetFiles(
                         _inboxPath,
                         "*.json",
                         SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_baselineFileNames.Contains(Path.GetFileName(path)))
                    continue;

                var info = new FileInfo(path);

                _fileStates[path] = new FileState(
                    info.Length,
                    info.LastWriteTimeUtc)
                {
                    Processed = true
                };
            }

            Report(
                $"Teams inbox baseline restored. " +
                $"Tracked existing files: {_baselineFileNames.Count}.");
        }

        // Anything written before this moment is from before: held, never sent unasked,
        // even when its file only appears later.
        _held.Start(launchTime ?? DateTimeOffset.UtcNow, held);
        _heldTopicWarningShown = false;

        if (held is { Count: > 0 })
        {
            Report(
                $"Teams messages missed while closed: {held.Count}. " +
                "Held until you answer.");
        }

        // Clear notifications from a previous monitoring run before watching this folder.
        TakeChanges();
        Report("Teams inbox monitoring started: " + _inboxPath);
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cancellation is null)
                return;

            _cancellation.Cancel();
            try
            {
                if (_workerTask is not null)
                    await _workerTask.ConfigureAwait(false);
            }
            finally
            {
                _cancellation.Dispose();
                _cancellation = null;
                _workerTask = null;

                // An unanswered question lapses and will be offered again on the next start.
                _held.Clear();
            }

            Report("Teams inbox monitoring stopped.");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using FileSystemWatcher? watcher = WatchInbox();
        TimeSpan interval = watcher is null ? PollInterval : ReconcileInterval;
        DateTime reconcileAtUtc = DateTime.MinValue;
        DateTime cleanupAtUtc = DateTime.UtcNow + CleanupInterval;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _processed.TrySave();
                await ApplyHeldDecisionAsync(cancellationToken);

                var (paths, rescan) = TakeChanges();
                DateTime now = DateTime.UtcNow;
                if (rescan || now >= reconcileAtUtc)
                {
                    IReadOnlyList<string>? changed = FindChangedFiles();
                    reconcileAtUtc = DateTime.UtcNow + (changed is null ? PollInterval : interval);
                    paths.UnionWith(changed ?? []);
                }

                foreach (var (path, state) in PendingFiles())
                {
                    if (state.ReadyAtUtc <= now)
                        paths.Add(path);
                }

                if (paths.Count > 0)
                    await ScanInboxAsync(paths, cancellationToken);

                if (now >= cleanupAtUtc)
                {
                    cleanupAtUtc = now + CleanupInterval;
                    RemoveOldFiles(now, cancellationToken);
                }

                DateTime nextCheckUtc = PendingFiles()
                    .Select(entry => entry.Value.ReadyAtUtc)
                    .DefaultIfEmpty(reconcileAtUtc)
                    .Min();
                if (reconcileAtUtc < nextCheckUtc)
                    nextCheckUtc = reconcileAtUtc;

                double milliseconds = (nextCheckUtc - DateTime.UtcNow).TotalMilliseconds;
                TimeSpan wait = TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 1, interval.TotalMilliseconds));

                DateTimeOffset pausedUtc = DateTimeOffset.UtcNow;

                // Coalesce bursts while the periodic reconciliation covers missed events.
                if (await _inboxChanged.WaitAsync(wait, cancellationToken))
                    await Task.Delay(ChangeDebounce, cancellationToken);

                NoticeSleep(pausedUtc, DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                DebugTrace.Detail("Teams inbox worker error", ex);

                Report(
                    "Teams inbox worker error: " +
                    ex.GetType().Name + ": " + ex.Message);

                try
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(5),
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        Report("Teams inbox worker stopped.");
    }

    private FileSystemWatcher? WatchInbox()
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(_inboxPath, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Created += (_, e) => TrackChange(e.FullPath);
            watcher.Changed += (_, e) => TrackChange(e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                TrackChange(e.OldFullPath);
                TrackChange(e.FullPath);
            };
            watcher.Deleted += (_, e) => TrackChange(e.FullPath);
            watcher.Error += (_, _) => RequestRescan();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or System.ComponentModel.Win32Exception)
        {
            watcher?.Dispose();
            DebugTrace.Detail("Teams folder events unavailable; using periodic scans", ex);
            return null;
        }
    }

    private void TrackChange(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            return;

        lock (_changesLock)
        {
            if (_rescanRequested)
                return;

            _changedPaths.Add(path);
            if (_changedPaths.Count > MaxChangedPaths)
            {
                _changedPaths.Clear();
                _rescanRequested = true;
            }
        }

        _inboxChanged.Set();
    }

    private void RequestRescan()
    {
        lock (_changesLock)
        {
            _changedPaths.Clear();
            _rescanRequested = true;
        }

        _inboxChanged.Set();
    }

    private (HashSet<string> Paths, bool Rescan) TakeChanges()
    {
        lock (_changesLock)
        {
            var changes = (_changedPaths, _rescanRequested);
            _changedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _rescanRequested = false;
            return changes;
        }
    }

    // The PC slept through the scan pause. What was written shortly before it woke up is still
    // news and is sent; older messages that sync only now are asked about first.
    private void NoticeSleep(DateTimeOffset pausedUtc, DateTimeOffset resumedUtc)
    {
        if (!MissedMessages.SleptBetween(pausedUtc, resumedUtc))
            return;

        _held.MoveCutoff(resumedUtc - MissedMessages.StillNews);

        Report(
            $"Teams monitoring resumed after about {FormatGap(resumedUtc - pausedUtc)} " +
            $"(the PC slept). Teams messages older than {MissedMessages.StillNews.TotalMinutes:0} " +
            "minutes are held until you answer.");
    }

    private static string FormatGap(TimeSpan gap) =>
        gap.TotalHours >= 1
            ? $"{(int)gap.TotalHours} h {gap.Minutes} min"
            : $"{Math.Max(1, (int)gap.TotalMinutes)} min";

    private async Task ApplyHeldDecisionAsync(CancellationToken cancellationToken)
    {
        DecidedTeamsMessages decided = _held.Decided();

        if (decided.ToSkip.Count > 0)
        {
            // Record the keys, not just the file names: a later OneDrive touch on a
            // skipped file must not send it after all.
            _processed.Add(decided.ToSkip.Select(missed => missed.Key).ToArray(), DateTimeOffset.UtcNow);
            _held.Remove(decided.ToSkip.Select(missed => missed.Key));

            Report($"Missed Teams messages skipped: {decided.ToSkip.Count}.");
        }

        if (decided.ToSend.Count == 0)
            return;

        string topic = _topicProvider();

        if (string.IsNullOrWhiteSpace(topic))
        {
            if (!_heldTopicWarningShown)
            {
                _heldTopicWarningShown = true;
                Report("Missed Teams messages are waiting: ntfy topic is not configured.");
            }

            return;
        }

        DateTime nowLocal = DateTime.Now;
        int queued = 0;

        // Oldest first; keys are recorded one by one so a failure part-way never
        // sends the same message twice when the worker retries.
        foreach (MissedTeamsMessage missed in decided.ToSend)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_processed.Contains(missed.Key))
            {
                TeamsInboxMessage message = missed.Message;

                string sender = string.IsNullOrWhiteSpace(message.SenderName)
                    ? "Unknown sender"
                    : message.SenderName.Trim();

                await _queue.EnqueueAsync(
                    "teams:" + missed.Key,
                    MissedMessages.Body(message.Text, missed.SortTimeUtc.LocalDateTime, nowLocal),
                    MissedMessages.Title(sender),
                    "high",
                    topic,
                    new DeliveryOrigin(NotificationCategory.Teams, message.DetectedAtUtc, message.CreatedAt));

                _processed.Add([missed.Key], DateTimeOffset.UtcNow);
                queued++;
            }

            _held.Remove(new[] { missed.Key });
        }

        Report($"Missed Teams messages queued: {queued}.");
    }

    private IEnumerable<KeyValuePair<string, FileState>> PendingFiles() =>
        _fileStates.Where(entry => !entry.Value.Processed && !_held.ContainsFile(Path.GetFileName(entry.Key)));

    // Files that are new or differ from what was last seen, or null when the folder cannot be
    // read. One listing gives size and time for all files; asking for each file separately is
    // about 25 times slower and grows with every message in the folder.
    private IReadOnlyList<string>? FindChangedFiles()
    {
        try
        {
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var changed = new List<string>();

            foreach (FileInfo file in new DirectoryInfo(_inboxPath)
                         .EnumerateFiles("*.json", SearchOption.TopDirectoryOnly))
            {
                present.Add(file.FullName);

                if (!_fileStates.TryGetValue(file.FullName, out FileState? state) ||
                    state.Length != file.Length || state.LastWriteTimeUtc != file.LastWriteTimeUtc)
                {
                    changed.Add(file.FullName);
                }
            }

            foreach (string oldPath in _fileStates.Keys.Where(path => !present.Contains(path)).ToList())
                _fileStates.Remove(oldPath);

            return changed;
        }
        catch (Exception ex)
        {
            DebugTrace.Detail("Cannot scan Teams inbox", ex);
            Report("Cannot scan Teams inbox: " + ex.Message);
            return null;
        }
    }

    // The 48-hour cleanup done at launch, repeated for a PC that runs for days.
    private void RemoveOldFiles(DateTime nowUtc, CancellationToken cancellationToken)
    {
        DateTime cutoff = nowUtc - TeamsInboxStartup.KeepFor;
        List<string> old = _fileStates
            .Where(entry => entry.Value.Processed && entry.Value.LastWriteTimeUtc < cutoff &&
                            !_held.ContainsFile(Path.GetFileName(entry.Key)))
            .Select(entry => entry.Key)
            .ToList();

        if (old.Count == 0)
            return;

        int removed = TeamsInboxStartup.Scan(
            _inboxPath, new DateTimeOffset(nowUtc), collectRecentMessages: false, cancellationToken, old).RemovedFiles;

        if (removed > 0)
            Report($"Teams inbox cleanup removed {removed} message file(s) older than 48 hours.");
    }

    private async Task ScanInboxAsync(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        _scanHeld = 0;
        _scanSkipped = 0;

        foreach (string path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var info = new FileInfo(path);

                if (!info.Exists)
                {
                    _fileStates.Remove(path);
                    continue;
                }

                // From before monitoring started: waits for the user's answer.
                if (_held.ContainsFile(info.Name))
                    continue;

                if (!_fileStates.TryGetValue(path, out FileState? state))
                {
                    bool existedInBaseline =
                        _baselineFileNames.Contains(Path.GetFileName(path));

                    state = new FileState(
                        info.Length,
                        info.LastWriteTimeUtc)
                    {
                        Processed = existedInBaseline
                    };
                    _fileStates[path] = state;
                }

                // Detect changes during OneDrive synchronization.
                else if (state.Length != info.Length ||
                         state.LastWriteTimeUtc != info.LastWriteTimeUtc)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    if (state.Processed)
                        state.DetectedAtUtc = now;

                    state.Length = info.Length;
                    state.LastWriteTimeUtc = info.LastWriteTimeUtc;
                    state.StableAfterUtc = now.UtcDateTime + FileStabilityDelay;
                    state.Processed = false;
                    state.Reading = null;
                    state.ResetRetries();
                }

                // Two observations must be separated in time even during a burst of file events.
                if (state.Processed || state.ReadyAtUtc > DateTime.UtcNow)
                    continue;

                await ProcessFileAsync(
                    path,
                    state,
                    cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_fileStates.TryGetValue(path, out FileState? state))
                    state.ScheduleRetry(DateTime.UtcNow);

                DebugTrace.Detail(
                    $"Teams file processing error ({Path.GetFileName(path)})", ex);

                Report(
                    $"Teams file processing error " +
                    $"({Path.GetFileName(path)}): {ex.Message}");
            }
        }

        if (_scanSkipped > 0)
        {
            Report(
                $"Older Teams messages skipped (you chose to start from now): {_scanSkipped}.");
        }

        if (_scanHeld > 0)
        {
            Report(
                $"Older Teams messages found after start: {_scanHeld}. " +
                "Held until you answer.");

            try
            {
                _onOlderHeld?.Invoke();
            }
            catch
            {
                // The question is asked on the UI thread; a failure here must not stop the scan.
            }
        }

    }

    private async Task ProcessFileAsync(
        string path,
        FileState state,
        CancellationToken cancellationToken)
    {
        try
        {
            // OneDrive may still be downloading this file. The read goes on in the background
            // and is picked up later, so one slow file does not hold back the others.
            state.Reading ??= Task.Run(() => ReadFile(path), CancellationToken.None);
            Task<string> reading = state.Reading;
            await Task.WhenAny(reading, Task.Delay(ReadTimeout, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();

            if (!reading.IsCompleted)
            {
                RetryLater(state, "OneDrive is still downloading a file.", path, countAttempt: false);
                return;
            }

            state.Reading = null;
            string json = await reading;

            if (!TeamsMessageParser.TryParse(
                    json,
                    out TeamsInboxMessage? message,
                    out string error,
                    out TeamsInboxMessage? nothingToForward) ||
                message is null)
            {
                if (nothingToForward is not null)
                {
                    // Complete but empty (system event, deleted message...): record it
                    // once so it is not retried and logged again on every launch.
                    SkipPermanently(nothingToForward, error, state);
                    return;
                }

                RetryLater(state, error, path);
                return;
            }

            string messageKey = MissedMessages.MessageKey(message);

            if (_processed.Contains(messageKey))
            {
                state.Processed = true;
                return;
            }

            message = message with { DetectedAtUtc = state.DetectedAtUtc };

            // Written before monitoring started (OneDrive synced it late, or the PC slept):
            // never sent without asking.
            DateTimeOffset writtenUtc =
                message.CreatedAt ?? new DateTimeOffset(state.LastWriteTimeUtc);

            if (_held.IsFromBefore(writtenUtc))
            {
                HoldOrSkipOlder(path, messageKey, message, writtenUtc, state);
                return;
            }

            string topic = _topicProvider();

            if (string.IsNullOrWhiteSpace(topic))
            {
                // Configuration problem, not a bad file: keep waiting.
                RetryLater(
                    state,
                    "ntfy topic is not configured.",
                    path,
                    countAttempt: false);
                return;
            }

            string sender =
                string.IsNullOrWhiteSpace(message.SenderName)
                    ? "Unknown sender"
                    : message.SenderName.Trim();

            // Notification title: sender only.
            string title = sender;

            if (title.Length > 120)
                title = title[..120];

            // Notification body: message only.
            string payload = message.Text;

            bool added = await _queue.EnqueueAsync(
                "teams:" + messageKey,
                payload,
                title,
                "high",
                topic,
                new DeliveryOrigin(NotificationCategory.Teams, message.DetectedAtUtc, message.CreatedAt));

            // Persist processed ID after the durable queue operation.
            _processed.Add([messageKey], DateTimeOffset.UtcNow);

            state.Processed = true;
            state.ResetRetries();

            Report(added
                ? $"Teams message queued: {sender}. " +
                  $"Message ID: {message.MessageId}"
                : $"Teams message already exists in delivery queue: " +
                  message.MessageId);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DebugTrace.Detail(
                $"Teams file will be retried ({Path.GetFileName(path)})", ex);

            // Read and queue failures can recover while the file remains unchanged.
            // Only invalid content uses up the file's parsing attempts.
            RetryLater(
                state,
                ex.GetType().Name + ": " + ex.Message,
                path,
                countAttempt: false);
        }
    }

    private void HoldOrSkipOlder(
        string path,
        string messageKey,
        TeamsInboxMessage message,
        DateTimeOffset writtenUtc,
        FileState state)
    {
        state.ResetRetries();

        FromBeforeOutcome outcome = _held.Add(new MissedTeamsMessage(
            new[] { Path.GetFileName(path) },
            messageKey,
            message,
            writtenUtc));

        if (outcome == FromBeforeOutcome.Held)
        {
            // Left unprocessed: the scan skips held files, and once the answer is applied
            // the file is read again and found processed.
            _scanHeld++;
            return;
        }

        if (outcome != FromBeforeOutcome.Skip)
            return;

        _processed.Add([messageKey], DateTimeOffset.UtcNow);

        state.Processed = true;
        _scanSkipped++;
    }

    private void SkipPermanently(
        TeamsInboxMessage message,
        string reason,
        FileState state)
    {
        string messageKey = MissedMessages.MessageKey(message);

        state.Processed = true;
        state.ResetRetries();

        if (_processed.Contains(messageKey))
            return;

        _processed.Add([messageKey], DateTimeOffset.UtcNow);

        Report("Teams message skipped, nothing to forward: " + reason);
    }

    private void RetryLater(
        FileState state,
        string reason,
        string path,
        bool countAttempt = true)
    {
        if (countAttempt)
            state.FailedAttempts++;

        if (countAttempt &&
            state.FailedAttempts >= MaxProcessingAttempts)
        {
            // Give up on this file version; a later change to the file
            // (e.g. OneDrive finishing a sync) resets the state and retries.
            state.Processed = true;

            Report(
                $"Teams file skipped after {state.FailedAttempts} " +
                $"failed attempts ({Path.GetFileName(path)}): {reason}");

            return;
        }

        state.ScheduleRetry(DateTime.UtcNow);

        if (DateTime.UtcNow - state.LastErrorLoggedUtc <
            TimeSpan.FromSeconds(30))
        {
            return;
        }

        state.LastErrorLoggedUtc = DateTime.UtcNow;

        Report("Teams inbox retry scheduled: " + reason);
    }

    private HashSet<string> LoadBaselineFileNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!_baselineFile.Exists)
            return names;

        try
        {
            names.UnionWith(_baselineFile.Read(plain => JsonSerializer.Deserialize<string[]>(plain)) ?? []);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or IOException)
        {
            try
            {
                RecoveryWarning =
                    "Teams inbox baseline was unreadable. " +
                    "Original preserved as " + _baselineFile.SetAside() + ".";
            }
            catch (Exception moveException)
            {
                RecoveryWarning = "Teams inbox baseline recovery failed: " + moveException.Message;
            }
        }

        return names;
    }

    private void SaveBaselineFileNames() => _baselineFile.Write(
        JsonSerializer.SerializeToUtf8Bytes(
            _baselineFileNames.Order(StringComparer.OrdinalIgnoreCase).ToArray()));

    private void Report(string message)
    {
        try
        {
            _log(message);
        }
        catch
        {
            // Logging must never interrupt message ingestion.
        }
    }

    private sealed class FileState
    {
        public long Length { get; set; }
        public DateTime LastWriteTimeUtc { get; set; }
        public DateTimeOffset DetectedAtUtc { get; set; }
        public DateTime StableAfterUtc { get; set; }
        public bool Processed { get; set; }
        public DateTime RetryAfterUtc { get; set; }
        public DateTime LastErrorLoggedUtc { get; set; }
        public int FailedAttempts { get; set; }

        /// <summary>A read that has not finished yet.</summary>
        public Task<string>? Reading { get; set; }

        private int _retries;

        public DateTime ReadyAtUtc => StableAfterUtc > RetryAfterUtc ? StableAfterUtc : RetryAfterUtc;

        public FileState(long length, DateTime lastWriteTimeUtc)
        {
            Length = length;
            LastWriteTimeUtc = lastWriteTimeUtc;
            DetectedAtUtc = DateTimeOffset.UtcNow;
            StableAfterUtc = DetectedAtUtc.UtcDateTime + FileStabilityDelay;
        }

        /// <summary>Soon at first (OneDrive usually finishes within a second), then every 10 s.</summary>
        public void ScheduleRetry(DateTime nowUtc)
        {
            RetryAfterUtc = nowUtc.AddSeconds(Math.Min(10, 0.5 * Math.Pow(2, Math.Min(_retries, 10))));
            _retries++;
        }

        public void ResetRetries()
        {
            _retries = 0;
            FailedAttempts = 0;
            RetryAfterUtc = DateTime.MinValue;
        }
    }
}
