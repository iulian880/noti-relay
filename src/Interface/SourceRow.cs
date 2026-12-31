using System.Windows;
using System.Windows.Controls;

namespace NotiRelay;

public enum StatusKind { Neutral, Success, Warning, Error }

/// <summary>
/// One source of notifications: icon, name, what it does, how it is doing, and a switch.
/// Content is optional and goes under the description.
/// </summary>
public sealed class SourceRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty = Property(nameof(Title), string.Empty);
    public static readonly DependencyProperty DescriptionProperty = Property(nameof(Description), string.Empty);
    public static readonly DependencyProperty CategoryProperty = Property(nameof(Category), NotificationCategory.Teams);
    public static readonly DependencyProperty StatusProperty = Property(nameof(Status), string.Empty);
    public static readonly DependencyProperty StatusKindProperty = Property(nameof(StatusKind), StatusKind.Neutral);
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool), typeof(SourceRow),
        new PropertyMetadata(false, (row, _) => ((SourceRow)row).OnIsOnChanged()));

    private bool _showing;

    /// <summary>The user flipped the switch (not raised by <see cref="Show"/>).</summary>
    public event EventHandler? Flipped;

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public NotificationCategory Category { get => (NotificationCategory)GetValue(CategoryProperty); set => SetValue(CategoryProperty, value); }
    public string Status { get => (string)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }
    public StatusKind StatusKind { get => (StatusKind)GetValue(StatusKindProperty); set => SetValue(StatusKindProperty, value); }
    public bool IsOn { get => (bool)GetValue(IsOnProperty); set => SetValue(IsOnProperty, value); }

    /// <summary>Shows whether the source is running, without treating it as the user's choice.</summary>
    public void Show(bool on)
    {
        _showing = true;
        IsOn = on;
        _showing = false;
    }

    public void Say(string status, StatusKind kind = StatusKind.Neutral)
    {
        Status = status;
        StatusKind = kind;
    }

    private void OnIsOnChanged()
    {
        if (!_showing)
            Flipped?.Invoke(this, EventArgs.Empty);
    }

    private static DependencyProperty Property<T>(string name, T initial) =>
        DependencyProperty.Register(name, typeof(T), typeof(SourceRow), new PropertyMetadata(initial));
}
