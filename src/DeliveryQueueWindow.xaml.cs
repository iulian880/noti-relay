using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace NotiRelay;

public partial class DeliveryQueueWindow : Window
{
    private readonly DeliveryWorker _worker;
    private readonly DispatcherTimer _refreshTimer;
    private readonly CancellationTokenSource _windowCancellation = new();
    private PendingRow[] _pending = [];
    private LatencyRow[] _recent = [];
    private bool _refreshing;
    private bool _retrying;
    private bool _closed;

    public DeliveryQueueWindow(DeliveryWorker worker)
    {
        _worker = worker;
        InitializeComponent();
        PendingGrid.SelectionChanged += PendingSelection_Changed;

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _refreshTimer.Tick += RefreshTimer_Tick;
        Loaded += Window_Loaded;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Window_Loaded;
        _refreshTimer.Start();
        await RefreshAsync();
    }

    private async void RefreshTimer_Tick(object? sender, EventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_closed || _refreshing)
            return;

        _refreshing = true;
        CancellationToken cancellationToken = _windowCancellation.Token;
        try
        {
            DeliveryActivitySnapshot snapshot = await _worker.GetActivityAsync(cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return;

            Apply(snapshot);
            RefreshErrorText.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                RefreshErrorText.Text = "Could not read the delivery queue.";
                RefreshErrorText.Visibility = Visibility.Visible;
                DebugTrace.Detail("Could not read the delivery activity", ex);
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void Apply(DeliveryActivitySnapshot snapshot)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PendingCountText.Text = $"{snapshot.Pending.Count} pending";
        LastAcceptedText.Text = snapshot.Recent.Count == 0
            ? "No acceptance recorded this session."
            : $"Last accepted by ntfy · {FormatTimestamp(snapshot.Recent[0].AcceptedAtUtc)}";

        PendingRow[] pending = snapshot.Pending.Select(item => PendingRow.From(item, snapshot, now)).ToArray();
        PendingEmptyText.Visibility = pending.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_pending.SequenceEqual(pending))
        {
            string? selectedId = (PendingGrid.SelectedItem as PendingRow)?.Id;
            _pending = pending;
            PendingGrid.ItemsSource = _pending;
            if (selectedId is not null)
                PendingGrid.SelectedItem = _pending.FirstOrDefault(row => row.Id == selectedId);
        }

        QueueStateText.Text = StateText(snapshot, now);
        UpdateRetryButton();

        LatencyRow[] recent = snapshot.Recent.Select(LatencyRow.From).ToArray();
        LatencyEmptyText.Visibility = recent.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_recent.SequenceEqual(recent))
        {
            _recent = recent;
            LatencyGrid.ItemsSource = _recent;
        }
    }

    private static string StateText(DeliveryActivitySnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.SavingConfirmation)
            return "Accepted by ntfy · saving the confirmation";
        if (snapshot.ActiveId is not null)
            return "Sending a notification";
        if (snapshot.SendingHeld)
            return "Sending is on hold";
        if (snapshot.TransportReadyAtUtc is { } readyAt)
            return $"{snapshot.TransportDelayReason} · can send again at {FormatTimestamp(readyAt)}";
        if (snapshot.Pending.Count == 0)
            return "Ready for new notifications";

        PendingDelivery[] sendable = snapshot.Pending.Where(item => !item.OnHold).ToArray();
        if (sendable.Length == 0)
            return "Waiting for your answer about the old notifications · new ones are sent right away";

        DateTimeOffset next = sendable.Min(item => item.NextAttemptUtc);
        return next > now ? $"Next scheduled attempt · {FormatTimestamp(next)}" : "Ready to send";
    }

    private void PendingSelection_Changed(object sender, SelectionChangedEventArgs e) => UpdateRetryButton();

    private void UpdateRetryButton() =>
        RetryButton.IsEnabled = !_retrying && PendingGrid.SelectedItem is PendingRow { CanRetry: true };

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _retrying || PendingGrid.SelectedItem is not PendingRow { CanRetry: true } row)
            return;

        _retrying = true;
        UpdateRetryButton();
        CancellationToken cancellationToken = _windowCancellation.Token;

        try
        {
            bool scheduled = await _worker.RetryEarlierAsync(row.Id, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return;

            RetryFeedbackText.Text = scheduled
                ? "Retry scheduled."
                : "This retry is already due, in progress, or on hold.";
            await RefreshAsync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                RetryFeedbackText.Text = "Could not save the retry. Try again after checking local storage.";
                DebugTrace.Detail("Could not schedule a delivery retry", ex);
            }
        }
        finally
        {
            _retrying = false;
            if (!_closed)
                UpdateRetryButton();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _refreshTimer.Stop();
        _windowCancellation.Cancel();
        _windowCancellation.Dispose();
        base.OnClosed(e);
    }

    private static string FormatTimestamp(DateTimeOffset utc) =>
        utc == DateTimeOffset.MinValue ? "—" : utc.ToLocalTime().ToString("MMM d, HH:mm:ss");

    private static string FormatSource(NotificationCategory? source) =>
        source is { } category ? NotificationTopics.DisplayName(category) : "Unknown";

    private static string FormatDuration(TimeSpan? duration)
    {
        if (duration is not { } elapsed)
            return "—";

        return elapsed.TotalSeconds switch
        {
            < 1 => $"{elapsed.TotalMilliseconds:0} ms",
            < 60 => $"{elapsed.TotalSeconds:0.0} s",
            < 3600 => $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s",
            _ => $"{(int)elapsed.TotalHours}h {elapsed.Minutes:00}m"
        };
    }

    private sealed record PendingRow(
        string Id, string Source, string QueuedAt, int FailedAttempts,
        string NextAttempt, string State, bool CanRetry)
    {
        public static PendingRow From(PendingDelivery item, DeliveryActivitySnapshot snapshot, DateTimeOffset now)
        {
            bool active = item.Id == snapshot.ActiveId;
            DateTimeOffset next = snapshot.TransportReadyAtUtc is { } ready && ready > item.NextAttemptUtc
                ? ready
                : item.NextAttemptUtc;
            string nextAttempt = "—";
            if (!active)
                nextAttempt = snapshot.SendingHeld || item.OnHold ? "On hold" : next <= now ? "Ready" : FormatTimestamp(next);

            string state = item.LastError.Length == 0 ? "Queued" : item.LastError;
            if (active)
                state = snapshot.SavingConfirmation ? "Accepted · saving confirmation" : "Sending";

            return new PendingRow(
                item.Id, FormatSource(item.Source), FormatTimestamp(item.QueuedAtUtc), item.FailedAttempts,
                nextAttempt, state,
                !active && !snapshot.SendingHeld && !item.OnHold &&
                (snapshot.CanRetryTransport || (item.FailedAttempts > 0 && item.NextAttemptUtc > now)));
        }
    }

    private sealed record LatencyRow(
        string AcceptedAt, string Source, string SourceToDetection,
        string DetectionToQueue, string QueueWait, string Http, string LocalTotal)
    {
        public static LatencyRow From(DeliveryMeasurement measurement) =>
            new(
                FormatTimestamp(measurement.AcceptedAtUtc),
                FormatSource(measurement.Source),
                FormatDuration(measurement.SourceToDetection),
                FormatDuration(measurement.DetectionToQueue),
                FormatDuration(measurement.QueueToRequest),
                FormatDuration(measurement.Http),
                FormatDuration(measurement.DetectionToAcceptance));
    }
}
