using System.Windows;
using System.Windows.Automation;

namespace NotiRelay;

/// <summary>The optional ntfy topic of one kind of notification.</summary>
public partial class TopicRow : System.Windows.Controls.UserControl
{
    public TopicRow(NotificationCategory category)
    {
        InitializeComponent();
        Category = category;
        string name = NotificationTopics.DisplayName(category);
        NameText.Text = name;
        AutomationProperties.SetName(Box, "ntfy topic for " + name);
        AutomationProperties.SetName(UseMainButton, "Send " + name + " to the main topic");
        UseMainButton.Click += (_, _) => UseMain?.Invoke(category);
    }

    public event Action<NotificationCategory>? UseMain;

    public NotificationCategory Category { get; }

    public string Entered => Box.Text;

    public void Clear() => Box.Clear();

    public void FocusBox() => Box.Focus();

    /// <summary>Shows what is saved, as the hint of the empty field.</summary>
    public void ShowSaved(string? topic, bool unreadable)
    {
        Look.SetHint(Box,
            topic is not null ? "Saved: " + NtfyTopic.Mask(topic)
            : unreadable ? "Can't be read on this account; the main topic is used"
            : "Main topic");
        UseMainButton.Visibility = topic is not null || unreadable ? Visibility.Visible : Visibility.Collapsed;
    }
}
