using System.Windows;
using System.Windows.Input;

namespace NotiRelay;

// The ntfy topic, the optional topic per kind of notification, and Send test.
public partial class MainWindow
{
    private readonly Dictionary<NotificationCategory, TopicRow> _topicRows = [];

    // The saved topic; null when there is none or it cannot be decrypted.
    private string? _mainTopic;
    private bool _topicRevealed;
    private bool _isTesting;

    private void InitTopics()
    {
        foreach (NotificationCategory category in NotificationTopics.All)
        {
            var row = new TopicRow(category);
            row.UseMain += UseMainTopic;
            _topicRows[category] = row;
            TopicRows.Children.Add(row);
        }

        RefreshTopic();
        ShowSavedTopic();
        RefreshCategoryTopics();
        SeparateTopics.IsExpanded = NotificationTopics.All.Any(_settings.HasStoredCategoryTopic);
    }

    private void SaveTopic_Click(object sender, RoutedEventArgs e) => SaveTopicFromInput();

    private void Topic_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        SaveTopicFromInput();
    }

    private void Topic_Changed(object sender, RoutedEventArgs e) =>
        TopicHint.Visibility = EnteredTopic.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private string EnteredTopic => _topicRevealed ? TopicPlainBox.Text : TopicBox.Password;

    private void FocusTopicBox() => Dispatcher.BeginInvoke(() =>
    {
        if (_topicRevealed)
            TopicPlainBox.Focus();
        else
            TopicBox.Focus();
    });

    private void RevealTopic_Click(object sender, RoutedEventArgs e)
    {
        string entered = EnteredTopic;
        _topicRevealed = !_topicRevealed;

        TopicBox.Password = _topicRevealed ? string.Empty : entered;
        TopicPlainBox.Text = _topicRevealed ? entered : string.Empty;
        TopicPlainBox.CaretIndex = TopicPlainBox.Text.Length;
        TopicBox.Visibility = _topicRevealed ? Visibility.Collapsed : Visibility.Visible;
        TopicPlainBox.Visibility = _topicRevealed ? Visibility.Visible : Visibility.Collapsed;
        RevealTopicButton.Content = _topicRevealed ? "\uED1A" : "\uE7B3";
        RevealTopicButton.ToolTip = _topicRevealed ? "Hide what you typed" : "Show what you typed";

        Topic_Changed(sender, e);
        FocusTopicBox();
    }

    private void SaveTopicFromInput()
    {
        string entered = EnteredTopic;

        if (string.IsNullOrWhiteSpace(entered))
        {
            SetStatus(TopicStatus,
                _mainTopic is null
                    ? "Type your ntfy topic first."
                    : "A topic is already saved. To change it, type the new one.",
                _mainTopic is null ? StatusKind.Error : StatusKind.Neutral);
            FocusTopicBox();
            return;
        }

        try
        {
            string topic = SaveEnteredTopicIfAny()!;

            if (NtfyTopic.IsWeak(topic))
            {
                SetStatus(TopicStatus,
                    $"Saved, but {topic.Length} characters are easy to guess. Use at least {NtfyTopic.WeakBelowLength}.",
                    StatusKind.Warning);
            }
            else
            {
                ShowSavedTopic();
            }

            AddLog("ntfy topic saved.");
        }
        catch (Exception ex)
        {
            // Validation and write errors leave the previously saved topic untouched.
            SetStatus(TopicStatus,
                ex is InvalidOperationException ? ex.Message : "Could not save the topic: " + ex.Message,
                StatusKind.Error);
            AddLog("ntfy topic not saved: " + ex.Message, ex);
            FocusTopicBox();
        }
    }

    /// <summary>Shows what is really stored: nothing, a readable topic (masked), or an unreadable one.</summary>
    private void ShowSavedTopic()
    {
        if (!string.IsNullOrWhiteSpace(_settings.LoadWarning) && !_settings.HasStoredTopic)
            SetStatus(TopicStatus, _settings.LoadWarning, StatusKind.Error);
        else if (_mainTopic is not null)
            SetStatus(TopicStatus, $"Saved: {NtfyTopic.Mask(_mainTopic)}. Encrypted for this Windows account.", StatusKind.Success);
        else if (_settings.HasStoredTopic)
            SetStatus(TopicStatus, "The saved topic can't be read on this Windows account. Type it again.", StatusKind.Error);
        else
            SetStatus(TopicStatus, "Nothing saved yet.", StatusKind.Neutral);
    }

    /// <summary>
    /// Saves the topic typed in the box, if any. The value is normalised (an ntfy.sh link
    /// becomes the bare topic) and validated before anything is written, so an invalid
    /// entry throws <see cref="InvalidOperationException"/> and the saved topic stays as it was.
    /// Returns the saved topic, or null when the box is empty.
    /// </summary>
    private string? SaveEnteredTopicIfAny()
    {
        if (string.IsNullOrWhiteSpace(EnteredTopic))
            return null;

        string topic = NtfyTopic.Normalize(EnteredTopic);
        ValidateTopic(topic);
        bool wasConnected = _mainTopic is not null;
        _settings.SaveTopic(topic);

        TopicBox.Clear();
        TopicPlainBox.Clear();
        RefreshTopic();
        ShowSavedTopic();

        // Sources left on had no topic to send to at launch.
        if (!wasConnected)
            _ = StartWaitingSourcesAsync();
        return topic;
    }

    /// <summary>Returns the saved topic or throws a message the user can act on.</summary>
    private string RequireTopic()
    {
        if (_mainTopic is null)
        {
            throw new InvalidOperationException(_settings.HasStoredTopic
                ? "The saved ntfy topic can't be read on this Windows account. Type it again under Connection."
                : "Connect your phone first: save an ntfy topic under Connection.");
        }

        ValidateTopic(_mainTopic);
        return _mainTopic;
    }

    private static void ValidateTopic(string topic)
    {
        if (NtfyTopic.Validate(topic) is { } error)
            throw new InvalidOperationException(error);
    }

    private void RefreshTopic()
    {
        _mainTopic = _settings.TryGetTopic(out string saved) ? saved : null;
        RefreshMaskedTopics();
        UpdateState();
    }

    // Every configured topic is masked in the debug log.
    private void RefreshMaskedTopics()
    {
        IEnumerable<string> topics = _settings.GetCategoryTopics().Values;
        if (_mainTopic is not null)
            topics = topics.Prepend(_mainTopic);

        _debugTopics = topics.Distinct(StringComparer.Ordinal).ToArray();
    }

    // ==================== SEND TEST ====================

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (_isTesting || _isShuttingDown)
            return;

        _isTesting = true;
        TestButton.IsEnabled = false;
        SetStatus(TestStatus, "Sending…", StatusKind.Neutral);

        try
        {
            SaveEnteredTopicIfAny();

            // One test per distinct topic, titled with the notification types that use it.
            IReadOnlyList<TopicTarget> targets =
                NotificationTopics.DistinctTargets(RequireTopic(), _settings.GetCategoryTopics());

            foreach (TopicTarget target in targets)
            {
                await new NtfyClient(target.Topic, _httpClient).SendMessageAsync(
                    "Test reușit! NotiRelay comunică cu ntfy.",
                    NotificationTopics.TestTitle(target),
                    "high");
            }

            SetStatus(TestStatus,
                targets.Count == 1
                    ? "Sent. It should be on your phone within a few seconds."
                    : $"Sent to {targets.Count} topics. Each title says which notifications use it.",
                StatusKind.Success);
            AddLog(targets.Count == 1 ? "Test notification sent." : $"Test sent to {targets.Count} topics.");
        }
        catch (Exception ex)
        {
            SetStatus(TestStatus,
                ex is InvalidOperationException ? ex.Message : "Not sent. " + DeliveryText.Sentence(NtfyErrors.Describe(ex)),
                StatusKind.Error);
            AddLog("Test not sent: " + ex.Message, ex);
        }
        finally
        {
            _isTesting = false;
            TestButton.IsEnabled = true;
        }
    }

    // ==================== TOPIC PER KIND OF NOTIFICATION ====================

    private void SaveCategoryTopics_Click(object sender, RoutedEventArgs e)
    {
        var saved = new List<string>();

        foreach (var (category, row) in _topicRows)
        {
            string topic = NtfyTopic.Normalize(row.Entered);
            if (topic.Length == 0)
                continue;

            string name = NotificationTopics.DisplayName(category);

            try
            {
                ValidateTopic(topic);
                _settings.SaveCategoryTopic(category, topic);
                row.Clear();
                saved.Add(name);
            }
            catch (Exception ex)
            {
                RefreshCategoryTopics();
                ShowCategoryStatus($"{name}: {ex.Message}", StatusKind.Error);
                AddLog($"ntfy topic for {name} not saved: " + ex.Message, ex);
                row.FocusBox();
                return;
            }
        }

        RefreshCategoryTopics();

        if (saved.Count == 0)
        {
            ShowCategoryStatus("Type a topic in one of the rows first.", StatusKind.Warning);
            return;
        }

        ShowCategoryStatus($"Saved for {DeliveryText.List(saved)}.", StatusKind.Success);
        AddLog($"ntfy topic saved for {DeliveryText.List(saved)}.");
    }

    private void UseMainTopic(NotificationCategory category)
    {
        string name = NotificationTopics.DisplayName(category);

        try
        {
            _settings.SaveCategoryTopic(category, null);
            RefreshCategoryTopics();
            ShowCategoryStatus($"{name}: back to the main topic.", StatusKind.Neutral);
            AddLog($"{name} use the main ntfy topic again.");
        }
        catch (Exception ex)
        {
            ShowCategoryStatus($"{name}: could not change the topic. {ex.Message}", StatusKind.Error);
            AddLog($"ntfy topic for {name} not changed: " + ex.Message, ex);
        }
    }

    private void RefreshCategoryTopics()
    {
        foreach (var (category, row) in _topicRows)
        {
            bool own = _settings.TryGetCategoryTopic(category, out string topic);
            row.ShowSaved(own ? topic : null, unreadable: !own && _settings.HasStoredCategoryTopic(category));
        }

        RefreshMaskedTopics();
    }

    private void ShowCategoryStatus(string text, StatusKind kind)
    {
        CategoryTopicsStatus.Visibility = Visibility.Visible;
        SetStatus(CategoryTopicsStatus, text, kind);
    }
}
