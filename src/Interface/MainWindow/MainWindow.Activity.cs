using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;

namespace NotiRelay;

// The activity log on screen and the debug log on disk.
public partial class MainWindow
{
    private const int MaxLogEntries = 150;

    // Newest first.
    private readonly System.Collections.ObjectModel.ObservableCollection<LogEntry> _activity = [];

    // Masked wherever they appear in the debug log.
    private IReadOnlyList<string> _debugTopics = [];

    // Whether a write failure was already shown on screen.
    private bool _debugWriteWarned;

    private void InitActivity()
    {
        ActivityList.ItemsSource = _activity;
        HookUnhandledExceptionsIntoDebugLog();
        DebugSwitch.Flipped += (_, _) =>
        {
            if (DebugSwitch.IsChecked == true)
                StartDebugLog("turned on in the window");
            else
                StopDebugLog();
        };

        // It stays on across restarts, so startup (when the queue is flushed) is captured.
        if (_settings.DebugLoggingEnabled)
            StartDebugLog("NotiRelay started with the debug log on");
        else
            ShowDebugState();
    }

    // Any thread.
    private void AddLog(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            OnWindowThread(() => AddLog(message));
            return;
        }

        // Error messages can contain a proxy address with its user and password.
        message = DebugReport.HideUrlCredentials(message);
        ShowInActivity(message);
        MirrorToDebugLog(message);
    }

    // Same line on screen; the debug log also gets the full error (cause chain, stack trace).
    private void AddLog(string message, Exception ex)
    {
        if (!Dispatcher.CheckAccess())
        {
            OnWindowThread(() => AddLog(message, ex));
            return;
        }

        AddLog(message);
        DebugTrace.Detail("Error details for the line above:", ex);
    }

    // Any thread.
    private void LogFromOutlook(string message, Exception? ex)
    {
        if (ex is null)
            AddLog(message);
        else
            AddLog(message, ex);
    }

    private void ShowInActivity(string message)
    {
        _activity.Insert(0, new LogEntry(DateTime.Now, message));
        while (_activity.Count > MaxLogEntries)
            _activity.RemoveAt(_activity.Count - 1);
    }

    private async void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Copied oldest first, so it reads like a log file.
            System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, _activity.Reverse()));
        }
        catch (Exception ex)
        {
            // The clipboard can be briefly locked by another application.
            AddLog("Could not copy the log: " + ex.Message, ex);
            return;
        }

        CopyLogButton.Content = "Copied";
        await Task.Delay(1500);
        CopyLogButton.Content = "Copy";
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => _activity.Clear();

    // ==================== DEBUG LOG ====================

    private void ShowDebugFile_Click(object sender, RoutedEventArgs e)
    {
        if (DebugTrace.File?.FilePath is not { } path)
            return;

        try
        {
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        }
        catch (Exception ex)
        {
            AddLog("Could not open File Explorer: " + ex.Message, ex);
        }
    }

    private void StartDebugLog(string reason)
    {
        string? exeFolder = Path.GetDirectoryName(Environment.ProcessPath);

        // Next to the app, where it is easy to find; the data folder when that is read-only.
        var folders = new List<string>();
        if (!string.IsNullOrEmpty(exeFolder))
            folders.Add(exeFolder);
        folders.Add(AppData.Folder);

        DebugLogFile? file = DebugLogFile.OpenForTopics(folders, () => _debugTopics, out string? error);

        if (file is null)
        {
            ShowDebugState();
            AddLog("The debug log could not start: " + error);
            return;
        }

        DebugTrace.Attach(file);
        _debugWriteWarned = false;

        DebugTrace.Line(DebugReport.SessionHeader(
            reason, GetAppVersion(), Environment.ProcessPath, file.FilePath));
        DebugTrace.Line(DebugSettingsSummary());
        DebugTrace.Line(ActivitySnapshot());

        RememberDebugLog(true);
        ShowDebugState();
        AddLog("Debug log on: " + file.FilePath);

        _ = RunNetworkCheckAsync();
    }

    private void StopDebugLog()
    {
        string? path = DebugTrace.File?.FilePath;

        DebugTrace.Line("=== Debug log turned off ===");
        DebugTrace.Detach();

        RememberDebugLog(false);
        ShowDebugState();
        AddLog("Debug log off. The file stays at " + path);
    }

    private void RememberDebugLog(bool on)
    {
        if (_settings.DebugLoggingEnabled == on)
            return;

        _settings.DebugLoggingEnabled = on;
        SaveSettings("the debug log setting");
    }

    private void ShowDebugState()
    {
        DebugLogFile? file = DebugTrace.File;
        DebugSwitch.Show(file is not null);
        ShowDebugFileButton.Visibility = file is null ? Visibility.Collapsed : Visibility.Visible;
        DebugDescription.Text = file is null
            ? "Writes everything that happens to a file, for finding out why something does not work."
            : "Writing to " + Path.GetFileName(file.FilePath) +
              ". Topics are masked; read it before you share it.";
        DebugDescription.ToolTip = file?.FilePath;
    }

    private void MirrorToDebugLog(string message)
    {
        if (DebugTrace.Line(message))
        {
            _debugWriteWarned = false;
            return;
        }

        if (_debugWriteWarned)
            return;

        // Shown once, straight on screen (not through AddLog, which would try the file again).
        _debugWriteWarned = true;
        ShowInActivity("The debug log could not be written: " + DebugTrace.File?.LastError);
    }

    private string DebugSettingsSummary()
    {
        string topic = _mainTopic is not null
            ? DebugLogFile.MaskTopic(_mainTopic) + (NtfyTopic.IsWeak(_mainTopic) ? " (short)" : string.Empty)
            : _settings.HasStoredTopic
                ? "saved but cannot be decrypted on this Windows account"
                : "not set";

        string teamsFolder = string.IsNullOrWhiteSpace(_settings.TeamsInboxPath)
            ? "not set"
            : _settings.TeamsInboxPath +
              (Directory.Exists(_settings.TeamsInboxPath) ? string.Empty : " (folder not found)");

        string lastActive = _previousActiveUtc is { } when
            ? when.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : "never";

        string startWithWindows;
        try
        {
            startWithWindows = StartupManager.IsEnabled() ? "yes" : "no";
        }
        catch (Exception ex)
        {
            startWithWindows = "unknown (" + ex.Message + ")";
        }

        return string.Join(Environment.NewLine,
        [
            "Settings:",
            "  ntfy topic: " + topic,
            "  Teams inbox folder: " + teamsFolder,
            "  Start with Windows: " + startWithWindows,
            "  Sources: " + string.Join(", ", NotificationTopics.All.Select(source =>
                $"{source} {(_running.Contains(source) ? "running" : IsRemembered(source) ? "on, not running" : "off")}")),
            "  Topics: " + string.Join(", ", NotificationTopics.All.Select(category =>
                $"{category} = " +
                (_settings.TryGetCategoryTopic(category, out string own)
                    ? DebugLogFile.MaskTopic(own)
                    : _settings.HasStoredCategoryTopic(category) ? "unreadable, main" : "main"))),
            "  Last active before this start: " + lastActive,
            "  ntfy request timeout: " + _httpClient.Timeout.TotalSeconds + " s",
            "  Sending: " + (!_sendingGate.IsOpen
                ? "stopped by the user"
                : _launchQuestionPending
                    ? "on; old notifications wait for the launch question"
                    : "on")
        ]);
    }

    private string ActivitySnapshot() => _activity.Count == 0
        ? "Activity on screen: (empty)"
        : "Activity on screen so far (oldest first):" + Environment.NewLine +
          string.Join(Environment.NewLine, _activity.Reverse().Select(entry => "  " + entry));

    private async Task RunNetworkCheckAsync()
    {
        try
        {
            int waiting = await _deliveryQueue.GetPendingCountAsync();
            DebugTrace.Line($"Delivery queue: {waiting} waiting.");

            // Proxy auto-detection can block for seconds, so the whole check runs off the UI thread.
            NetworkProbeResult result = await Task.Run(
                () => NetworkProbe.CreateDefault(_httpClient).RunAsync(CancellationToken.None));

            DebugTrace.Line(string.Join(Environment.NewLine, result.Lines));
            AddLog("Network check: " + result.Summary + " Details are in the debug log.");
        }
        catch (Exception ex)
        {
            AddLog("Network check could not run: " + ex.Message, ex);
        }
    }

    private static void HookUnhandledExceptionsIntoDebugLog()
    {
        // Only recorded; what happens after these errors does not change.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                DebugTrace.Detail("Unhandled exception (NotiRelay is closing)", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
            DebugTrace.Detail("Unobserved background task exception", e.Exception);

        System.Windows.Application.Current.DispatcherUnhandledException += (_, e) =>
            DebugTrace.Detail("Unhandled exception on the UI thread", e.Exception);
    }
}
