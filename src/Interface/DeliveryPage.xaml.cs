using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace NotiRelay;

/// <summary>What is waiting to be sent, and where the time went for what was sent.</summary>
public partial class DeliveryPage : System.Windows.Controls.UserControl
{
    private readonly ObservableCollection<WaitingRow> _waiting = [];
    private readonly ObservableCollection<SentRow> _sent = [];
    private string? _notice;
    private DateTime _noticeUntilUtc;

    public DeliveryPage()
    {
        InitializeComponent();
        WaitingList.ItemsSource = _waiting;
        SentList.ItemsSource = _sent;
        Views.SelectionChanged += (_, _) => ShowSelectedView();
        Views.SelectedIndex = 0;
    }

    /// <summary>Asks for an earlier attempt; false when there is nothing to bring forward.</summary>
    internal Func<string, Task<bool>>? RetryEarlier { get; set; }

    /// <summary>Asks to try ntfy.sh again now instead of at the end of the pause.</summary>
    internal Action? RetryConnection { get; set; }

    internal void Show(DeliveryActivitySnapshot snapshot, DateTimeOffset now)
    {
        // An answer to "Try now" stays readable for a few seconds.
        StateText.Text = _notice is not null && DateTime.UtcNow < _noticeUntilUtc
            ? _notice
            : DeliveryText.State(snapshot, now);
        TryNowButton.Visibility = VisibleIf(
            snapshot.CanRetryTransport && !snapshot.SendingHeld && snapshot.Pending.Any(item => !item.OnHold));

        Update(_waiting, snapshot.Pending.Select(item => WaitingRow.From(item, snapshot, now)).ToArray());
        Update(_sent, snapshot.Recent.Select(sent => SentRow.From(sent, now)).ToArray());
        ShowSelectedView();
    }

    internal void ShowError(string text) => StateText.Text = text;

    private void ShowSelectedView()
    {
        bool sent = Views.SelectedIndex == 1;
        WaitingList.Visibility = VisibleIf(!sent);
        WaitingEmpty.Visibility = VisibleIf(!sent && _waiting.Count == 0);
        SentList.Visibility = VisibleIf(sent);
        SentEmpty.Visibility = VisibleIf(sent && _sent.Count == 0);
        TimingHeaders.Visibility = VisibleIf(sent && _sent.Count > 0);
    }

    private void TryNow_Click(object sender, RoutedEventArgs e) => RetryConnection?.Invoke();

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        var button = (System.Windows.Controls.Button)sender;
        if (RetryEarlier is null || button.Tag is not string id)
            return;

        button.IsEnabled = false;
        try
        {
            Notice(await RetryEarlier(id)
                ? "Trying again now."
                : "This one is already being sent, or waits for an answer from you.");
        }
        catch (Exception ex)
        {
            Notice("Could not save the retry. Check that this disk is not full, then try again.");
            DebugTrace.Detail("Could not schedule a delivery retry", ex);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void Notice(string text)
    {
        _notice = text;
        _noticeUntilUtc = DateTime.UtcNow.AddSeconds(4);
        StateText.Text = text;
    }

    // Only the rows that changed are replaced, so the scroll position and the selection stay.
    private static void Update<T>(ObservableCollection<T> shown, IReadOnlyList<T> rows) where T : IEquatable<T>
    {
        for (int index = 0; index < rows.Count; index++)
        {
            if (index == shown.Count)
                shown.Add(rows[index]);
            else if (!shown[index].Equals(rows[index]))
                shown[index] = rows[index];
        }

        while (shown.Count > rows.Count)
            shown.RemoveAt(shown.Count - 1);
    }

    private static Visibility VisibleIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
