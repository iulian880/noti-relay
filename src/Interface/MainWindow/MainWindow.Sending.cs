using System.Windows.Threading;

namespace NotiRelay;

// Stop and Resume sending, and the questions about notifications from before: at launch, when
// sending resumes, and when OneDrive brings in old Teams messages later.
public partial class MainWindow
{
    // Closed while the user has pressed Stop sending.
    private readonly SendingGate _sendingGate = new();
    private readonly ActionDebounce _sendingToggleDebounce = new(TimeSpan.FromMilliseconds(700));
    private bool _resumeInProgress;

    // Notifications from before this start wait in the queue until it is answered.
    private bool _launchQuestionPending = true;

    // Older Teams messages that show up after launch are asked about once the inbox has
    // been quiet for a few seconds, so a OneDrive sync burst gives one question, not many.
    private readonly DispatcherTimer _olderTeamsTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    // One question at a time.
    private bool _promptOpen;

    // Closed by Quit or by Windows shutting down: not an answer, so everything is kept.
    private bool ClosingDown => _isShuttingDown || _sessionEnding;

    // ==================== STOP / RESUME ====================

    private async Task ToggleSendingAsync()
    {
        if (_isShuttingDown || !_sendingToggleDebounce.TryAccept(DateTime.UtcNow))
            return;

        if (_sendingGate.IsOpen)
            await StopSendingAsync();
        else
            await ResumeSendingAsync();
    }

    private async Task StopSendingAsync()
    {
        _sendingGate.Close();
        await RefreshDeliveryAsync();
        UpdateState();

        int waiting = _delivery?.Pending.Count ?? 0;
        AddLog($"Sending stopped. {NotificationsCount(waiting)} waiting.");
    }

    private async Task ResumeSendingAsync()
    {
        if (_resumeInProgress)
            return;

        _resumeInProgress = true;

        try
        {
            PendingSnapshot waiting = await _deliveryQueue.GetPendingSnapshotAsync();

            if (waiting.Ids.Count > 0)
            {
                DateTime? oldestLocal = waiting.OldestCreatedUtc is { } created
                    ? DateTime.SpecifyKind(created, DateTimeKind.Utc).ToLocalTime()
                    : null;

                bool send = Ask(MissedMessages.ResumePrompt(
                    MissedMessages.DescribeWaiting(waiting.Ids.Count, oldestLocal, DateTime.Now)));

                if (ClosingDown)
                    return;

                if (!send &&
                    !await DiscardQueuedAsync(waiting.Ids, "collected while sending was stopped"))
                {
                    AddLog("Sending stays stopped so they are not sent. Press Resume sending to try again.");
                    return;
                }

                // Some may still be on hold from the question at launch: this answer covers them.
                if (send)
                    await _deliveryQueue.ReleaseHeldAsync();
            }

            _sendingGate.Open();
            AddLog("Sending resumed.");
            await RefreshDeliveryAsync();
            UpdateState();
        }
        catch (Exception ex)
        {
            AddLog("Could not resume sending: " + ex.Message, ex);
        }
        finally
        {
            _resumeInProgress = false;
        }
    }

    // Turning a source off only stops new ones; say so when the queue is still sending.
    private async Task HintWaitingAfterSourceStopAsync()
    {
        if (!_sendingGate.IsOpen)
            return;

        try
        {
            int waiting = await _deliveryQueue.GetPendingCountAsync();
            if (waiting > 0)
                AddLog($"{NotificationsCount(waiting)} still waiting to be sent. Press Stop sending to hold them.");
        }
        catch (Exception ex)
        {
            DebugTrace.Detail("Could not count waiting notifications", ex);
        }
    }

    private async Task<bool> RetryEarlierAsync(string id)
    {
        bool scheduled = await _deliveryWorker.RetryEarlierAsync(id, _startupCancellation.Token);
        await RefreshDeliveryAsync();
        return scheduled;
    }

    // ==================== MISSED WHILE THE APP WAS CLOSED ====================

    private async Task<PendingSnapshot> SnapshotQueueAsync()
    {
        try
        {
            return await _deliveryQueue.GetPendingSnapshotAsync();
        }
        catch (Exception ex)
        {
            AddLog("Could not read the delivery queue: " + ex.Message, ex);
            return PendingSnapshot.Empty;
        }
    }

    // Asked at launch when anything old would be sent: unsent queue items from before,
    // Teams messages and Outlook toasts missed while closed. Only these wait for the answer.
    private async Task AskAboutBacklogAtLaunchAsync(PendingSnapshot backlog)
    {
        try
        {
            // Read now, not when monitoring started: also covers files read in the meantime.
            IReadOnlyList<MissedTeamsMessage> heldTeams = _teamsInboxWatcher.UndecidedHeld();

            int queuedCount = backlog.Ids.Count;
            int teamsCount = heldTeams.Count;
            int outlookCount = _missedOutlook.Count;

            if (queuedCount + teamsCount + outlookCount == 0 || _isShuttingDown)
                return;

            DateTimeOffset? queuedOldest = backlog.OldestCreatedUtc is { } created
                ? new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc))
                : null;

            DateTimeOffset? oldest = heldTeams
                .Select(missed => (DateTimeOffset?)missed.SortTimeUtc)
                .Concat(_missedOutlook.Select(toast => (DateTimeOffset?)toast.CreatedAt))
                .Append(queuedOldest)
                .Min();

            string details = MissedMessages.Describe(
                queuedCount,
                teamsCount,
                outlookCount,
                oldest?.LocalDateTime,
                DateTime.Now);

            AddLog("Not sent yet: " + details + ". They wait until you answer; new ones are sent.");

            bool send = Ask(MissedMessages.LaunchPrompt(details));
            if (ClosingDown)
                return;

            // No also covers older Teams messages OneDrive syncs later in this run;
            // Yes covers only those listed, later ones get their own question.
            _teamsInboxWatcher.ResolveHeld(send, heldTeams.Select(missed => missed.Key));

            await ResolveMissedOutlookAsync(send);

            if (send)
            {
                await _deliveryQueue.ReleaseHeldAsync();
            }
            else if (queuedCount > 0 && !await DiscardQueuedAsync(backlog.Ids, "from before"))
            {
                // Better held than sent against the user's answer.
                AddLog("They stay unsent; you will be asked again at the next start.");
            }

            AddLog(send
                ? "You chose to send them; they go out oldest first."
                : "You chose to start from now; only new messages are relayed.");
        }
        catch (Exception ex)
        {
            AddLog("Could not finish with the notifications from before: " + ex.Message, ex);
        }
        finally
        {
            if (!ClosingDown)
            {
                _launchQuestionPending = false;

                // Held while the launch question was open, or after a Yes that did not list them.
                if (_teamsInboxWatcher.UndecidedHeld().Count > 0)
                    ScheduleOlderTeamsQuestion();
            }
        }
    }

    // Worker thread: older Teams messages were held after monitoring started.
    private void OnOlderTeamsHeld() => OnWindowThread(ScheduleOlderTeamsQuestion);

    private void ScheduleOlderTeamsQuestion()
    {
        if (_isShuttingDown)
            return;

        // Restarted on every new batch: asked once the inbox has been quiet for a moment.
        _olderTeamsTimer.Stop();
        _olderTeamsTimer.Start();
    }

    // Older Teams messages that the launch question did not cover (OneDrive synced them
    // later, the source was turned on by hand, or the PC woke up). They stay out of the
    // queue until the user answers, so nothing else waits for this question.
    private void AskAboutOlderTeams()
    {
        _olderTeamsTimer.Stop();

        if (ClosingDown)
            return;

        // Another question is open or the launch question is still to come: ask afterwards.
        if (_promptOpen || _launchQuestionPending)
        {
            ScheduleOlderTeamsQuestion();
            return;
        }

        try
        {
            IReadOnlyList<MissedTeamsMessage> held = _teamsInboxWatcher.UndecidedHeld();
            if (held.Count == 0)
                return;

            string details = MissedMessages.Describe(
                0, held.Count, 0, held[0].SortTimeUtc.LocalDateTime, DateTime.Now);

            AddLog("Not sent yet: " + details + ". They wait until you answer; new ones are sent.");

            bool send = Ask(MissedMessages.OlderTeamsPrompt(details));
            if (ClosingDown)
                return;

            _teamsInboxWatcher.ResolveHeld(send, held.Select(missed => missed.Key));

            AddLog(send
                ? "You chose to send the older Teams messages; they go out oldest first."
                : "You chose to skip the older Teams messages; only new messages are relayed.");

            if (_teamsInboxWatcher.UndecidedHeld().Count > 0)
                ScheduleOlderTeamsQuestion();
        }
        catch (Exception ex)
        {
            AddLog("Could not ask about the older Teams messages: " + ex.Message, ex);
        }
    }

    private bool Ask(PromptText prompt)
    {
        _promptOpen = true;

        try
        {
            return MissedMessagesDialog.Ask(prompt);
        }
        finally
        {
            _promptOpen = false;
        }
    }

    private async Task<bool> DiscardQueuedAsync(IReadOnlyList<string> ids, string what)
    {
        try
        {
            int removed = await _deliveryQueue.RemoveAsync(ids);
            AddLog($"Discarded {NotificationsCount(removed)} {what}.");
            return true;
        }
        catch (Exception ex)
        {
            AddLog("Could not discard the waiting notifications: " + ex.Message, ex);
            return false;
        }
    }

    private async Task ResolveMissedOutlookAsync(bool send)
    {
        if (_missedOutlook.Count == 0)
            return;

        MissedOutlookToast[] toasts = _missedOutlook.OrderBy(toast => toast.CreatedAt).ToArray();
        _missedOutlook = [];

        if (!send)
        {
            AddLog($"Missed Outlook notifications skipped: {toasts.Length}.");
            return;
        }

        try
        {
            RequireTopic();
            string topic = _settings.GetTopicFor(NotificationCategory.Outlook);
            DateTime nowLocal = DateTime.Now;

            foreach (MissedOutlookToast toast in toasts)
            {
                await _deliveryQueue.EnqueueAsync(
                    toast.QueueId,
                    MissedMessages.Body(toast.Text, toast.CreatedAt.LocalDateTime, nowLocal),
                    MissedMessages.Title("OUTLOOK"),
                    "urgent",
                    topic,
                    new DeliveryOrigin(NotificationCategory.Outlook, toast.DetectedAtUtc, toast.CreatedAt));
            }

            AddLog($"Missed Outlook notifications queued: {toasts.Length}.");
        }
        catch (Exception ex)
        {
            AddLog("Could not queue the missed Outlook notifications: " + ex.Message, ex);
        }
    }

    private static string NotificationsCount(int count) =>
        count == 1 ? "1 notification" : $"{count} notifications";
}
