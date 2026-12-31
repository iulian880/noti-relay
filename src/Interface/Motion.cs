using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NotiRelay;

/// <summary>
/// The few movements in the app. Each one confirms an action or explains a change; pages switch
/// with none. Every animation starts from the value on screen, so it can be turned around halfway.
/// </summary>
internal static class Motion
{
    // From Emil Kowalski's design engineering skill, not approximated.
    private static readonly KeySpline EaseOut = Curve(0.23, 1, 0.32, 1);
    private static readonly KeySpline EaseInOut = Curve(0.77, 0, 0.175, 1);

    /// <summary>
    /// Nothing moves for something done with the keyboard, before it is on screen, or when
    /// "Animation effects" is off in Windows.
    /// </summary>
    public static bool Allowed(UIElement element) =>
        element.IsVisible &&
        SystemParameters.ClientAreaAnimation &&
        InputManager.Current.MostRecentInputDevice is not KeyboardDevice;

    /// <summary>Slides something already on screen, such as a switch's knob.</summary>
    public static void Slide(TranslateTransform transform, double x, bool animate)
    {
        if (animate)
            transform.BeginAnimation(TranslateTransform.XProperty, To(x, 200, EaseInOut));
        else
            Jump(transform, TranslateTransform.XProperty, x);
    }

    public static void Fade(UIElement element, double opacity, bool animate)
    {
        if (animate)
            element.BeginAnimation(UIElement.OpacityProperty, To(opacity, 200, EaseInOut));
        else
            Jump(element, UIElement.OpacityProperty, opacity);
    }

    /// <summary>Marks that a state changed: the new content settles in from 96% of its size.</summary>
    public static void Appear(FrameworkElement element)
    {
        if (!element.IsVisible || !SystemParameters.ClientAreaAnimation)
            return;

        var scale = new ScaleTransform(0.96, 0.96);
        element.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        element.RenderTransform = scale;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, To(1, 200, EaseOut));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, To(1, 200, EaseOut));

        DoubleAnimationUsingKeyFrames fade = To(1, 200, EaseOut);
        fade.KeyFrames.Insert(0, new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        fade.FillBehavior = FillBehavior.Stop;
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>Fades out a picture of the old theme lying over the new one.</summary>
    public static void Dissolve(UIElement picture, Action done)
    {
        DoubleAnimationUsingKeyFrames fade = To(0, 250, EaseOut);
        fade.Completed += (_, _) => done();
        picture.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private static void Jump(IAnimatable target, DependencyProperty property, double value)
    {
        target.BeginAnimation(property, null);
        ((DependencyObject)target).SetValue(property, value);
    }

    private static DoubleAnimationUsingKeyFrames To(double value, int milliseconds, KeySpline curve) => new()
    {
        KeyFrames =
        {
            new SplineDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)), curve)
        }
    };

    private static KeySpline Curve(double x1, double y1, double x2, double y2)
    {
        var curve = new KeySpline(x1, y1, x2, y2);
        curve.Freeze();
        return curve;
    }
}
