using System.Net.Http;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NotiRelay;

/// <summary>
/// The app's one window, which also owns everything that runs behind it. Split by topic:
/// this file has the lifetime and the pages; the others have the sources, the ntfy connection,
/// sending and its questions, the activity log, and the tray icon.
/// </summary>
public partial class MainWindow : Window
{
    private readonly CancellationTokenSource _startupCancellation = new();
    private readonly HttpClient _httpClient = NtfyClient.CreateHttpClient();
    private readonly AppSettings _settings;

    private readonly DeliveryQueue _deliveryQueue;
    private readonly DeliveryWorker _deliveryWorker;
    private readonly TeamsInboxWatcher _teamsInboxWatcher;
    private readonly OutlookToastWatcher _outlookToasts;
    private readonly CalendarWatcher _calendarWatcher;
    private readonly BatteryWatcher _batteryWatcher;

    // Several network events come together; ntfy.sh is retried once they settle.
    private readonly DispatcherTimer _connectionTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    // When NotiRelay last ran, read before this run overwrites it: toasts newer than
    // this were missed while the app was closed.
    private readonly DateTimeOffset? _previousActiveUtc;
    private readonly DispatcherTimer _heartbeatTimer = new() { Interval = TimeSpan.FromMinutes(2) };
    private Task _periodicHeartbeat = Task.CompletedTask;
    private bool _heartbeatErrorLogged;

    // Keeps the numbers on screen current; runs only while the window is visible.
    private readonly DispatcherTimer _refreshTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(1)
    };
    private DeliveryActivitySnapshot? _delivery;
    private bool _refreshing;

    private bool _isShuttingDown;
    private bool _allowExit;
    private bool _released;

    // Windows is signing out or shutting down: a prompt closed by the system is not the
    // user's "No", so nothing is discarded and sending is not reopened.
    private bool _sessionEnding;

    public MainWindow(AppSettings settings)
    {
        _settings = settings;
        _previousActiveUtc = settings.LastActiveUtc;

        InitializeComponent();
        WindowFrame.Apply(this, titleHeight: 56, MaximizeButton);
        FitToWorkArea();

        _deliveryQueue = new DeliveryQueue(AppData.Folder, AppData.Protection);
        _deliveryWorker = new DeliveryWorker(_deliveryQueue, _httpClient, AddLog, _sendingGate);

        _outlookToasts = new OutlookToastWatcher(
            _deliveryQueue,
            () => _settings.GetTopicFor(NotificationCategory.Outlook),
            LogFromOutlook,
            () => Dispatcher.BeginInvoke(new Action(() => _ = SaveHeartbeatAsync())));

        _calendarWatcher = new CalendarWatcher(
            AppData.Folder,
            new OutlookCalendarReader(),
            _deliveryQueue,
            () => _settings.GetTopicFor(NotificationCategory.Calendar),
            AddLog);

        _batteryWatcher = new BatteryWatcher(
            _deliveryQueue,
            () => _settings.GetTopicFor(NotificationCategory.Battery),
            AddLog,
            ShowBatteryStatus);

        _teamsInboxWatcher = new TeamsInboxWatcher(
            AppData.Folder,
            AppData.Protection,
            _deliveryQueue,
            () => _settings.GetTopicFor(NotificationCategory.Teams),
            AddLog,
            OnOlderTeamsHeld);

        CreateTrayIcon();
        InitTopics();
        InitSources();
        InitSettingsPage();
        InitActivity();

        _olderTeamsTimer.Tick += (_, _) => AskAboutOlderTeams();
        _connectionTimer.Tick += (_, _) =>
        {
            _connectionTimer.Stop();
            _deliveryWorker.ConnectionMayBeBack();
        };
        _refreshTimer.Tick += async (_, _) => await RefreshDeliveryAsync();

        // Record that NotiRelay is running (every 2 minutes, on every forwarded toast, on exit
        // and when Windows signs out), so the next launch knows what was missed.
        _heartbeatTimer.Tick += (_, _) =>
        {
            if (!_isShuttingDown && !_sessionEnding && _periodicHeartbeat.IsCompleted)
                _periodicHeartbeat = SaveHeartbeatAsync();
        };
        _heartbeatTimer.Start();

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        System.Windows.Application.Current.SessionEnding += OnWindowsSessionEnding;

        StateChanged += OnStateChanged;
        IsVisibleChanged += OnVisibleChanged;
        DeliveryPage.RetryEarlier = RetryEarlierAsync;
        DeliveryPage.RetryConnection = () =>
        {
            _deliveryWorker.ConnectionMayBeBack();
            _ = RefreshDeliveryAsync();
        };
        Navigation.SelectionChanged += (_, _) => ShowSelectedPage();
        Navigation.SelectedIndex = OverviewIndex;

        UpdateState();
        ReportLoadWarnings();
    }

    /// <summary>
    /// Starts relaying. Separate from showing the window: started with Windows, NotiRelay lives
    /// in the tray and the window is not created on screen until someone opens it.
    /// </summary>
    public async void Start()
    {
        DateTimeOffset launchTime = DateTimeOffset.UtcNow;
        CancellationToken cancellationToken = _startupCancellation.Token;

        // Notifications left from the previous run wait in the queue for the launch question;
        // new ones are sent right away.
        _deliveryWorker.Start();

        // Snapshot the old queue before starting any producers.
        PendingSnapshot backlog = await SnapshotQueueAsync();
        if (cancellationToken.IsCancellationRequested)
            return;

        await StartRememberedSourcesAsync(launchTime, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
            return;

        await AskAboutBacklogAtLaunchAsync(backlog);
    }

    private void ReportLoadWarnings()
    {
        AddLog("NotiRelay started.");

        if (!string.IsNullOrWhiteSpace(_settings.LoadWarning))
            AddLog("Settings: " + _settings.LoadWarning);

        if (!string.IsNullOrWhiteSpace(_deliveryQueue.RecoveryWarning))
            AddLog("Delivery queue: " + _deliveryQueue.RecoveryWarning);

        if (!string.IsNullOrWhiteSpace(_teamsInboxWatcher.RecoveryWarning))
            AddLog("Teams inbox: " + _teamsInboxWatcher.RecoveryWarning);
    }

    // ==================== PAGES ====================

    private const int OverviewIndex = 0;
    private const int ConnectionIndex = 1;
    private const int DeliveryIndex = 2;

    // No transition: moving between pages is too frequent for one.
    private void ShowSelectedPage()
    {
        (string Name, UIElement Page)[] pages =
        [
            ("Overview", OverviewPage),
            ("Connection", ConnectionPage),
            ("Delivery", DeliveryPage),
            ("Activity", ActivityPage),
            ("Settings", SettingsPage)
        ];

        // Clicking the selected entry with Ctrl would leave nothing selected.
        if (Navigation.SelectedIndex < 0)
        {
            Navigation.SelectedIndex = OverviewIndex;
            return;
        }

        for (int index = 0; index < pages.Length; index++)
            pages[index].Page.Visibility = index == Navigation.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;

        PageHeading.Text = pages[Navigation.SelectedIndex].Name;
        if (Navigation.SelectedIndex == DeliveryIndex)
            _ = RefreshDeliveryAsync();
    }

    private void InitSettingsPage()
    {
        VersionText.Text = "NotiRelay " + GetAppVersion();

        System.Windows.Controls.RadioButton option = _settings.Theme switch
        {
            ThemeChoice.Light => LightTheme,
            ThemeChoice.Dark => DarkTheme,
            _ => AutoTheme
        };
        option.IsChecked = true;
        AutoTheme.Checked += (_, _) => ChooseTheme(ThemeChoice.Auto);
        LightTheme.Checked += (_, _) => ChooseTheme(ThemeChoice.Light);
        DarkTheme.Checked += (_, _) => ChooseTheme(ThemeChoice.Dark);

        StartupSwitch.Show(StartupManager.IsEnabled());
        StartupSwitch.Flipped += StartWithWindows_Flipped;
        ShowStartupStatus(null);
    }

    private void ChooseTheme(ThemeChoice choice)
    {
        Appearance.Choose(choice);
        _settings.Theme = choice;
        SaveSettings("the appearance");
    }

    private void StartWithWindows_Flipped(object? sender, EventArgs e)
    {
        bool enable = StartupSwitch.IsChecked == true;

        try
        {
            if (enable)
                StartupManager.Enable();
            else
                StartupManager.Disable();

            ShowStartupStatus(null);
            AddLog(enable ? "Start with Windows turned on." : "Start with Windows turned off.");
        }
        catch (Exception ex)
        {
            StartupSwitch.Show(!enable);
            ShowStartupStatus("Could not change it: " + ex.Message);
            AddLog("Could not change Start with Windows: " + ex.Message, ex);
        }
    }

    private void ShowStartupStatus(string? error)
    {
        SetStatus(StartupStatus, error ?? "Opens in the notification area when you sign in.",
            error is null ? StatusKind.Neutral : StatusKind.Error);
    }

    /// <summary>Saves a choice already in effect; failing to remember it does not undo it.</summary>
    private void SaveSettings(string what)
    {
        try
        {
            _settings.Save();
        }
        catch (Exception ex)
        {
            AddLog($"Could not remember {what}: " + ex.Message, ex);
        }
    }

    private static void SetStatus(System.Windows.Controls.TextBlock target, string text, StatusKind kind)
    {
        target.Text = text;
        // A reference, not a colour: it has to follow the theme.
        target.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, kind switch
        {
            StatusKind.Success => "SuccessBrush",
            StatusKind.Warning => "WarningBrush",
            StatusKind.Error => "DangerBrush",
            _ => "MutedBrush"
        });
    }

    private static string GetAppVersion() =>
        Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
        ?? "1.0";

    // ==================== NETWORK, SLEEP, SIGN-OUT ====================

    private void OnNetworkChanged(object? sender, EventArgs e) => ConnectionMayBeBack();

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            ConnectionMayBeBack();
    }

    // Any thread.
    private void ConnectionMayBeBack() => OnWindowThread(() =>
    {
        _connectionTimer.Stop();
        if (!_isShuttingDown)
            _connectionTimer.Start();
    });

    /// <summary>Queues work for the window's thread, unless the app is already closing down.</summary>
    private void OnWindowThread(Action action)
    {
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Dispatcher.BeginInvoke(action);
    }

    private void OnWindowsSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        _sessionEnding = true;
        _startupCancellation.Cancel();
        // Windows expects this callback to finish before ending the session.
        _ = SaveHeartbeatAsync(flushSynchronously: true);
    }

    private async Task SaveHeartbeatAsync(bool flushSynchronously = false)
    {
        try
        {
            _settings.LastActiveUtc = DateTimeOffset.UtcNow;
            if (flushSynchronously)
                _settings.Save();
            else
                await _settings.SaveAsync();
        }
        catch (Exception ex)
        {
            if (_heartbeatErrorLogged)
                return;

            _heartbeatErrorLogged = true;
            AddLog("Could not record when NotiRelay last ran: " + ex.Message, ex);
        }
    }

    // ==================== WINDOW ====================

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Quit_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
            Hide();

        MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        System.Windows.Automation.AutomationProperties.SetName(
            MaximizeButton, WindowState == WindowState.Maximized ? "Restore" : "Maximize");
    }

    private async void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            _refreshTimer.Start();
            await RefreshDeliveryAsync();
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    /// <summary>Keeps the window on screen on small or scaled displays.</summary>
    private void FitToWorkArea()
    {
        Rect workArea = SystemParameters.WorkArea;
        Height = Math.Max(MinHeight, Math.Min(Height, workArea.Height));
        Width = Math.Max(MinWidth, Math.Min(Width, workArea.Width));
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowExit)
        {
            e.Cancel = true;
            Hide();
            ShowTrayHintOnce();
            return;
        }

        base.OnClosing(e);
    }

    // ==================== EXIT ====================

    private async void ExitApplication()
    {
        if (_isShuttingDown || _allowExit)
            return;

        _isShuttingDown = true;
        _startupCancellation.Cancel();
        Hide();

        _heartbeatTimer.Stop();
        _connectionTimer.Stop();
        _olderTeamsTimer.Stop();
        Task finalHeartbeat = SaveHeartbeatAsync();

        AddLog("NotiRelay is closing.");

        // Sources first, so nothing is added while the worker finishes what it is sending.
        _outlookToasts.Stop();
        await StopQuietlyAsync("Teams", _teamsInboxWatcher.StopAsync);
        await StopQuietlyAsync("Battery", _batteryWatcher.StopAsync);
        await StopQuietlyAsync("Calendar", _calendarWatcher.StopAsync);
        await StopQuietlyAsync("Delivery", _deliveryWorker.StopAsync);
        _running.Clear();

        await finalHeartbeat;
        DebugTrace.Line("=== NotiRelay exiting ===");

        _allowExit = true;
        Release();
        System.Windows.Application.Current.Shutdown();
    }

    private async Task StopQuietlyAsync(string name, Func<Task> stop)
    {
        try
        {
            await stop();
        }
        catch (Exception ex)
        {
            AddLog($"{name} did not stop cleanly: {ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    // Windows signing out closes the window without ExitApplication.
    protected override void OnClosed(EventArgs e)
    {
        Release();
        base.OnClosed(e);
    }

    private void Release()
    {
        if (_released)
            return;

        _released = true;
        _refreshTimer.Stop();
        _outlookToasts.Stop();

        _trayIcon.Visible = false;
        _trayIcon.ContextMenuStrip?.Dispose();
        _trayIcon.Dispose();
        _trayImage.Dispose();

        _httpClient.Dispose();
        System.Windows.Application.Current.SessionEnding -= OnWindowsSessionEnding;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _startupCancellation.Dispose();
    }
}
