using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace NotiRelay;

/// <summary>An on/off switch. Its position is set at once when it first appears and slides after that.</summary>
public sealed class Switch : ToggleButton
{
    private const double Travel = 16;

    private UIElement? _on;
    private TranslateTransform? _knob;
    private bool _showing;

    /// <summary>The user flipped it (not raised by <see cref="Show(bool)"/>).</summary>
    public event EventHandler? Flipped;

    /// <summary>Shows a state without treating it as the user's choice.</summary>
    public void Show(bool on)
    {
        _showing = true;
        IsChecked = on;
        _showing = false;
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _on = GetTemplateChild("PART_On") as UIElement;
        _knob = GetTemplateChild("PART_Knob") as TranslateTransform;
        Place(animate: false);
    }

    protected override void OnChecked(RoutedEventArgs e)
    {
        base.OnChecked(e);
        OnFlipped();
    }

    protected override void OnUnchecked(RoutedEventArgs e)
    {
        base.OnUnchecked(e);
        OnFlipped();
    }

    private void OnFlipped()
    {
        Place(Motion.Allowed(this));
        if (!_showing)
            Flipped?.Invoke(this, EventArgs.Empty);
    }

    private void Place(bool animate)
    {
        if (_on is null || _knob is null)
            return;

        bool on = IsChecked == true;
        Motion.Fade(_on, on ? 1 : 0, animate);
        Motion.Slide(_knob, on ? Travel : 0, animate);
    }
}
