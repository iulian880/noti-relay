using System.IO;
using Windows.UI.Notifications.Management;

namespace NotiRelay;

// The four sources. Each has one switch, and what it shows is what is remembered: on starts the
// source and every later launch starts it again, off stops it for good.
public partial class MainWindow
{
    // Changed on the window's thread only.
    private readonly HashSet<NotificationCategory> _running = [];
    private readonly HashSet<NotificationCategory> _changing = [];

    // At launch, until the sources left on have had their turn.
    private bool _startingSources;

    // Teams is on, but its folder was not there at launch. It starts once the folder is back.
    private bool _awaitingTeamsFolder;

    private List<MissedOutlookToast> _missedOutlook = [];

    private SourceRow RowOf(NotificationCategory source) => source switch
    {
        NotificationCategory.Teams => TeamsRow,
        NotificationCategory.Outlook => OutlookRow,
        NotificationCategory.Calendar => CalendarRow,
        _ => BatteryRow
    };

    private bool IsOn(NotificationCategory source) =>
        _running.Contains(source) || (source == NotificationCategory.Teams && _awaitingTeamsFolder);

    private void InitSources()
    {
        foreach (NotificationCategory source in NotificationTopics.All)
            RowOf(source).Flipped += Source_Flipped;

        ShowTeamsFolder();
    }

    private async void Source_Flipped(object? sender, EventArgs e)
    {
        var row = (SourceRow)sender!;
        NotificationCategory source = row.Category;

        // Still busy with the previous change: put the switch back.
        if (_isShuttingDown || _changing.Contains(source))
        {
            row.Show(!row.IsOn);
            return;
        }

        if (row.IsOn)
            await TurnOnAsync(source);
        else
            await TurnOffAsync(source);
    }

    // The user turned it on.
    private async Task TurnOnAsync(NotificationCategory source)
    {
        if (source == NotificationCategory.Teams &&
            string.IsNullOrWhiteSpace(_settings.TeamsInboxPath) && !AskForTeamsFolder())
        {
            TeamsRow.Show(false);
            return;
        }

        if (await StartSourceAsync(source))
        {
            Remember(source, on: true);
            AddLog($"{source} turned on.");
        }
    }

    // The user turned it off.
    private async Task TurnOffAsync(NotificationCategory source)
    {
        SourceRow row = RowOf(source);
        _changing.Add(source);
        try
        {
            await StopSourceAsync(source);
            _running.Remove(source);
            if (source == NotificationCategory.Teams)
                _awaitingTeamsFolder = false;
            Remember(source, on: false);
            row.Say(string.Empty);
            AddLog($"{source} turned off.");
            await HintWaitingAfterSourceStopAsync();
        }
        catch (Exception ex)
        {
            row.Say("Could not turn it off: " + ex.Message, StatusKind.Error);
            AddLog($"{source} could not be turned off: " + ex.Message, ex);
        }
        finally
        {
            _changing.Remove(source);
            row.Show(IsOn(source));
            UpdateState();
        }
    }

    /// <summary>Starts a source and shows the result in its row. False when it did not start.</summary>
    private async Task<bool> StartSourceAsync(NotificationCategory source, Func<Task>? start = null)
    {
        SourceRow row = RowOf(source);
        if (_running.Contains(source))
            return true;
        if (_isShuttingDown || _sessionEnding || !_changing.Add(source))
            return false;

        row.Show(true);
        row.Say(string.Empty);

        try
        {
            SaveEnteredTopicIfAny();
            RequireTopic();

            Task starting = (start ?? (() => BeginSourceAsync(source)))();

            // Most start at once; a word about the wait only when there is one.
            if (await Task.WhenAny(starting, Task.Delay(400)) != starting)
                row.Say("Starting…");
            await starting;

            if (_isShuttingDown || _sessionEnding)
                return false;

            _running.Add(source);
            if (source == NotificationCategory.Teams)
                _awaitingTeamsFolder = false;
            if (row.Status == "Starting…")
                row.Say(string.Empty);
            return true;
        }
        catch (OperationCanceledException) when (_isShuttingDown || _sessionEnding)
        {
            return false;
        }
        catch (Exception ex)
        {
            row.Say(ex.Message, StatusKind.Error);
            AddLog($"{source} did not start: " + ex.Message, ex);
            return false;
        }
        finally
        {
            _changing.Remove(source);
            row.Show(IsOn(source));
            UpdateState();
        }
    }

    private Task BeginSourceAsync(NotificationCategory source)
    {
        switch (source)
        {
            case NotificationCategory.Teams:
                return BeginTeamsAsync();
            case NotificationCategory.Outlook:
                return BeginOutlookAsync(missedSince: null);
            case NotificationCategory.Calendar:
                _calendarWatcher.Start();
                break;
            default:
                _batteryWatcher.Start();
                break;
        }

        return Task.CompletedTask;
    }

    private Task StopSourceAsync(NotificationCategory source)
    {
        switch (source)
        {
            case NotificationCategory.Teams:
                return _teamsInboxWatcher.StopAsync();
            case NotificationCategory.Calendar:
                return _calendarWatcher.StopAsync();
            case NotificationCategory.Battery:
                return _batteryWatcher.StopAsync();
            default:
                _outlookToasts.Stop();
                return Task.CompletedTask;
        }
    }

    private bool IsRemembered(NotificationCategory source) => source switch
    {
        NotificationCategory.Teams => _settings.TeamsEnabled,
        NotificationCategory.Outlook => _settings.OutlookForwardingConfirmed,
        NotificationCategory.Calendar => _settings.CalendarEnabled,
        _ => _settings.BatteryAlertsEnabled
    };

    private void Remember(NotificationCategory source, bool on)
    {
        if (IsRemembered(source) == on)
            return;

        switch (source)
        {
            case NotificationCategory.Teams:
                _settings.TeamsEnabled = on;
                break;
            case NotificationCategory.Outlook:
                _settings.OutlookForwardingConfirmed = on;
                break;
            case NotificationCategory.Calendar:
                _settings.CalendarEnabled = on;
                break;
            default:
                _settings.BatteryAlertsEnabled = on;
                break;
        }

        SaveSettings($"that {source} is {(on ? "on" : "off")}");
    }

    // ==================== LAUNCH ====================

    private async Task StartRememberedSourcesAsync(DateTimeOffset launchTime, CancellationToken cancellationToken)
    {
        _startingSources = _mainTopic is not null && NotificationTopics.All.Any(IsRemembered);
        UpdateState();
        Task teams = StartRememberedTeamsAsync(launchTime, cancellationToken);

        // Without a topic the Overview page asks for one; the switches need no error of their own.
        if (_mainTopic is not null)
        {
            if (IsRemembered(NotificationCategory.Outlook))
                await StartSourceAsync(NotificationCategory.Outlook, () => BeginOutlookAsync(_previousActiveUtc));

            await teams;

            foreach (NotificationCategory source in new[] { NotificationCategory.Calendar, NotificationCategory.Battery })
            {
                if (IsRemembered(source) && !cancellationToken.IsCancellationRequested)
                    await StartSourceAsync(source);
            }
        }

        await teams;
        _startingSources = false;

        if (!cancellationToken.IsCancellationRequested)
        {
            UpdateState();
            if (_running.Count > 0)
                AddLog("Relaying from " + DeliveryText.List(_running.Order().Select(source => source.ToString()).ToArray()) + ".");
            else if (!_awaitingTeamsFolder)
                AddLog("No source is on.");
        }
    }

    // The topic was missing at launch and has just been saved.
    private async Task StartWaitingSourcesAsync()
    {
        foreach (NotificationCategory source in NotificationTopics.All)
        {
            bool needsFolder = source == NotificationCategory.Teams &&
                               string.IsNullOrWhiteSpace(_settings.TeamsInboxPath);
            if (IsRemembered(source) && !needsFolder)
                await StartSourceAsync(source);
        }
    }

    // Tidies the inbox, sets aside what arrived while the app was closed, then starts watching.
    private async Task StartRememberedTeamsAsync(DateTimeOffset launchTime, CancellationToken cancellationToken)
    {
        string inboxPath = _settings.TeamsInboxPath;
        if (!_settings.TeamsEnabled || string.IsNullOrWhiteSpace(inboxPath))
            return;

        // The old files are removed even if there is no topic yet.
        bool collectMissed = _mainTopic is not null;
        IReadOnlyList<MissedTeamsMessage> missed = [];

        // The user must not start it from the switch in the meantime.
        _changing.Add(NotificationCategory.Teams);
        try
        {
            IReadOnlyList<MissedTeamsMessage>? prepared = await Task.Run(
                () => Directory.Exists(inboxPath)
                    ? _teamsInboxWatcher.PrepareAtStartup(inboxPath, launchTime, collectMissed, cancellationToken)
                    : null,
                cancellationToken);

            if (prepared is null)
            {
                _ = AwaitTeamsFolderAsync(inboxPath, launchTime, cancellationToken);
                return;
            }

            missed = prepared;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            AddLog("Could not prepare the Teams inbox: " + ex.Message, ex);
        }
        finally
        {
            _changing.Remove(NotificationCategory.Teams);
        }

        if (collectMissed && !cancellationToken.IsCancellationRequested &&
            string.Equals(inboxPath, _settings.TeamsInboxPath, StringComparison.OrdinalIgnoreCase))
        {
            await StartSourceAsync(NotificationCategory.Teams, () => BeginTeamsAsync(missed, launchTime));
        }
    }

    // Right after sign-in OneDrive may not have its folder ready yet. Giving up would leave Teams
    // silent until someone opened the window.
    private async Task AwaitTeamsFolderAsync(
        string inboxPath, DateTimeOffset launchTime, CancellationToken cancellationToken)
    {
        _awaitingTeamsFolder = true;
        TeamsRow.Show(true);
        TeamsRow.Say("The folder is not available. Teams starts by itself once OneDrive brings it back.",
            StatusKind.Warning);
        AddLog("Teams is waiting for its folder, which is not available.");
        UpdateState();

        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

                // Turned off, or given another folder, in the meantime.
                if (!_awaitingTeamsFolder ||
                    !string.Equals(inboxPath, _settings.TeamsInboxPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (_mainTopic is null || !await Task.Run(() => Directory.Exists(inboxPath), cancellationToken))
                    continue;

                // What was written before the launch is held, and the user is asked about it.
                if (await StartSourceAsync(NotificationCategory.Teams, () => BeginTeamsAsync(launchTime: launchTime)))
                {
                    AddLog("The Teams folder is back.");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // ==================== TEAMS ====================

    private async Task BeginTeamsAsync(
        IReadOnlyList<MissedTeamsMessage>? held = null, DateTimeOffset? launchTime = null)
    {
        // At launch this is done already. Turned on later, so weeks of old messages are not offered.
        if (held is null)
            await RemoveOldTeamsFilesAsync();

        await _teamsInboxWatcher.StartAsync(_settings.TeamsInboxPath, held, launchTime, _startupCancellation.Token);

        if (!string.IsNullOrWhiteSpace(_teamsInboxWatcher.RecoveryWarning))
            AddLog("Teams inbox: " + _teamsInboxWatcher.RecoveryWarning);
    }

    private async Task RemoveOldTeamsFilesAsync()
    {
        string inboxPath = _settings.TeamsInboxPath;
        CancellationToken cancellationToken = _startupCancellation.Token;

        try
        {
            await Task.Run(() =>
            {
                if (Directory.Exists(inboxPath))
                {
                    _teamsInboxWatcher.PrepareAtStartup(
                        inboxPath, DateTimeOffset.UtcNow, collectMissed: false, cancellationToken);
                }
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AddLog("Could not remove old files from the Teams inbox: " + ex.Message, ex);
        }
    }

    private async void ChooseFolder_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        string previous = _settings.TeamsInboxPath;
        if (_isShuttingDown || _changing.Contains(NotificationCategory.Teams) || !AskForTeamsFolder())
            return;

        bool changed = !string.Equals(previous, _settings.TeamsInboxPath, StringComparison.OrdinalIgnoreCase);

        // Choosing the first folder is the last step of setting Teams up, so it also starts it.
        if (string.IsNullOrWhiteSpace(previous) && _mainTopic is not null)
        {
            await TurnOnAsync(NotificationCategory.Teams);
        }
        else if (changed && IsOn(NotificationCategory.Teams))
        {
            await StopQuietlyAsync("Teams", _teamsInboxWatcher.StopAsync);
            _running.Remove(NotificationCategory.Teams);
            _awaitingTeamsFolder = false;
            await StartSourceAsync(NotificationCategory.Teams);
        }
    }

    /// <summary>Lets the user pick the synced folder and saves it. False when cancelled or not saved.</summary>
    private bool AskForTeamsFolder()
    {
        string previous = _settings.TeamsInboxPath;

        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the synced Teams inbox folder" };
        if (Directory.Exists(previous))
            dialog.InitialDirectory = previous;

        if (dialog.ShowDialog(this) != true)
            return false;

        try
        {
            _settings.TeamsInboxPath = dialog.FolderName;
            _settings.Save();
            TeamsRow.Say(string.Empty);
            AddLog("Teams inbox folder: " + dialog.FolderName);
            return true;
        }
        catch (Exception ex)
        {
            _settings.TeamsInboxPath = previous;
            TeamsRow.Say("Could not save the folder: " + ex.Message, StatusKind.Error);
            AddLog("Could not save the Teams inbox folder: " + ex.Message, ex);
            return false;
        }
        finally
        {
            ShowTeamsFolder();
        }
    }

    // The end of the path tells folders apart, so that is the part shown.
    private void ShowTeamsFolder()
    {
        string path = _settings.TeamsInboxPath;
        bool chosen = !string.IsNullOrWhiteSpace(path);

        ChooseFolderButton.Content = chosen ? "Change…" : "Choose folder…";
        FolderText.Text = chosen ? ShortPath(path) : string.Empty;
        FolderText.ToolTip = chosen ? path : null;
    }

    private static string ShortPath(string path)
    {
        string[] parts = path.TrimEnd('\\', '/').Split('\\', '/');
        return parts.Length <= 3 ? path : "…\\" + string.Join('\\', parts[^2..]);
    }

    // ==================== OUTLOOK ====================

    /// <summary>
    /// Existing notifications are not forwarded. At launch, the Outlook ones that appeared after
    /// <paramref name="missedSince"/> are kept aside for the "send what you missed?" question.
    /// </summary>
    private async Task BeginOutlookAsync(DateTimeOffset? missedSince)
    {
        UserNotificationListenerAccessStatus access = await _outlookToasts.RequestAccessAsync();
        if (access != UserNotificationListenerAccessStatus.Allowed)
        {
            throw new InvalidOperationException(
                "Windows does not let NotiRelay read notifications. Allow it in Windows Settings › " +
                "Privacy & security › Notifications, then turn this on again.");
        }

        (int existing, _missedOutlook) = await _outlookToasts.StartAsync(missedSince);
        DebugTrace.Line($"Outlook: {existing} notifications were already there and are not forwarded.");
    }

    // ==================== BATTERY ====================

    // Called by the battery watcher from a background thread.
    private void ShowBatteryStatus(string text) => OnWindowThread(() =>
    {
        if (_running.Contains(NotificationCategory.Battery) || _changing.Contains(NotificationCategory.Battery))
            BatteryRow.Say(text);
    });
}
