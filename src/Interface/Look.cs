using System.Windows;
using Brush = System.Windows.Media.Brush;

namespace NotiRelay;

/// <summary>Small extras the control styles need on top of WPF's own properties.</summary>
public static class Look
{
    public static readonly DependencyProperty HoverBrushProperty = Attached<Brush>("HoverBrush");
    public static Brush GetHoverBrush(DependencyObject target) => (Brush)target.GetValue(HoverBrushProperty);
    public static void SetHoverBrush(DependencyObject target, Brush value) => target.SetValue(HoverBrushProperty, value);

    public static readonly DependencyProperty HoverForegroundProperty = Attached<Brush>("HoverForeground");
    public static Brush GetHoverForeground(DependencyObject target) => (Brush)target.GetValue(HoverForegroundProperty);
    public static void SetHoverForeground(DependencyObject target, Brush value) => target.SetValue(HoverForegroundProperty, value);

    /// <summary>The pointer is over the maximise button, which Windows tracks instead of WPF.</summary>
    public static readonly DependencyProperty IsHotProperty = Attached<bool>("IsHot");
    public static bool GetIsHot(DependencyObject target) => (bool)target.GetValue(IsHotProperty);
    public static void SetIsHot(DependencyObject target, bool value) => target.SetValue(IsHotProperty, value);

    /// <summary>Text shown in an empty field.</summary>
    public static readonly DependencyProperty HintProperty = Attached<string>("Hint");
    public static string GetHint(DependencyObject target) => (string)target.GetValue(HintProperty);
    public static void SetHint(DependencyObject target, string value) => target.SetValue(HintProperty, value);

    private static DependencyProperty Attached<T>(string name) =>
        DependencyProperty.RegisterAttached(name, typeof(T), typeof(Look), new PropertyMetadata(default(T)));
}
