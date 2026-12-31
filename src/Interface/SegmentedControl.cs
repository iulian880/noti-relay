using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NotiRelay;

/// <summary>Two or more equal choices side by side, with one marker that slides between them.</summary>
public sealed class SegmentedControl : System.Windows.Controls.ListBox
{
    private FrameworkElement? _indicator;
    private TranslateTransform? _position;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _indicator = GetTemplateChild("PART_Indicator") as FrameworkElement;
        _position = GetTemplateChild("PART_Position") as TranslateTransform;
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        Place(Motion.Allowed(this));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Place(animate: false);
    }

    private void Place(bool animate)
    {
        if (_indicator is null || _position is null || SelectedIndex < 0 ||
            ItemContainerGenerator.ContainerFromIndex(SelectedIndex) is not FrameworkElement item ||
            item.ActualWidth <= 0)
        {
            return;
        }

        _indicator.Width = item.ActualWidth;
        Motion.Slide(_position, SelectedIndex * item.ActualWidth, animate);
    }
}
