using System.Windows;

namespace NotiRelay;

// The Overview page's summary, and the same answer in the sidebar and on the tray icon.
public partial class MainWindow
{
    private RelayMood? _shownMood;

    private async Task RefreshDeliveryAsync()
    {
        if (_refreshing || _isShuttingDown)
            return;

        _refreshing = true;
        try
        {
            _delivery = await _deliveryWorker.GetActivityAsync(_startupCancellation.Token);
            if (_isShuttingDown)
                return;

            ShowDelivery(_delivery, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (_isShuttingDown || _sessionEnding)
        {
        }
        catch (Exception ex)
        {
            DeliveryPage.ShowError("Could not read the delivery queue.");
            DebugTrace.Detail("Could not read the delivery activity", ex);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void ShowDelivery(DeliveryActivitySnapshot delivery, DateTimeOffset now)
    {
        int waiting = delivery.Pending.Count;
        WaitingText.Text = waiting.ToString();
        LastSentText.Text = delivery.Recent.Count == 0 ? "—" : DeliveryText.Time(delivery.Recent[0].AcceptedAtUtc, now);
        TypicalText.Text = DeliveryText.Duration(DeliveryText.Typical(delivery.Recent));

        WaitingBadge.Text = waiting == 0 ? string.Empty : waiting.ToString();
        System.Windows.Automation.AutomationProperties.SetName(
            DeliveryItem, waiting == 0 ? "Delivery" : $"Delivery, {waiting} waiting");

        if (DeliveryPage.Visibility == Visibility.Visible)
            DeliveryPage.Show(delivery, now);

        UpdateState();
    }

    private void UpdateState()
    {
        RelayState state = RelayState.From(
            _mainTopic is not null, _settings.HasStoredTopic, !_sendingGate.IsOpen,
            _running, _startingSources, _awaitingTeamsFolder, _delivery, DateTimeOffset.UtcNow);

        StateTitle.Text = state.Title;
        StateDetail.Text = state.Detail;
        SidebarText.Text = state.Short;
        SidebarState.ToolTip = state.Detail;

        string trayText = "NotiRelay: " + state.Short.ToLowerInvariant();
        if (_trayIcon.Text != trayText)
            _trayIcon.Text = trayText;
        _traySendingItem.Text = _sendingGate.IsOpen ? "Stop sending" : "Resume sending";

        // Nothing to stop while every source is off, unless something is still waiting.
        StateButton.Visibility = state.Mood == RelayMood.Idle && _delivery is null or { Pending.Count: 0 }
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (_shownMood == state.Mood)
            return;

        bool changed = _shownMood is not null;
        _shownMood = state.Mood;

        (string glyph, string tile, string dot) = state.Mood switch
        {
            RelayMood.NotConnected => ("\uE8EA", "BlueTile", "SwitchOffBrush"),
            RelayMood.Relaying => ("\uE73E", "GreenTile", "SwitchOnBrush"),
            RelayMood.Delayed => ("\uE823", "OrangeTile", "OrangeTile"),
            RelayMood.Stopped => ("\uE769", "RedTile", "RedTile"),
            _ => ("\uE7E8", "GrayTile", "SwitchOffBrush")
        };
        StateGlyph.Text = glyph;
        StateTile.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, tile);
        SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dot);

        (string text, string style, string? tip) = state.Mood switch
        {
            RelayMood.NotConnected => ("Set up", "Primary", null),
            RelayMood.Stopped => ("Resume sending", "Primary",
                "If notifications are waiting, you choose whether to send or discard them."),
            _ => ("Stop sending", "Danger",
                "Nothing leaves this PC until you resume, including what is already waiting.")
        };
        StateButton.Content = text;
        StateButton.ToolTip = tip;
        StateButton.SetResourceReference(StyleProperty, style);

        if (changed)
            Motion.Appear(StateTile);
    }

    private async void StateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_mainTopic is null)
        {
            Navigation.SelectedIndex = ConnectionIndex;
            FocusTopicBox();
            return;
        }

        await ToggleSendingAsync();
    }
}
