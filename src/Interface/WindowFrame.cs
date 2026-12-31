using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace NotiRelay;

/// <summary>
/// Lets the window draw its own title bar, so the sidebar runs the full height, while Windows
/// keeps the shadow, the rounded corners, resizing and the snap layouts on the maximise button.
/// </summary>
internal static class WindowFrame
{
    private const int WmNcHitTest = 0x0084;
    private const int WmNcMouseLeave = 0x02A2;
    private const int WmNcLeftDown = 0x00A1;
    private const int WmNcLeftUp = 0x00A2;
    private const int HitMaximizeButton = 9;

    private const int DwmDarkMode = 20;
    private const int DwmCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmRoundCorners = 2;

    /// <param name="titleHeight">The strip at the top that drags the window.</param>
    public static void Apply(Window window, double titleHeight, FrameworkElement? maximizeButton = null)
    {
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = titleHeight,
            ResizeBorderThickness = window.ResizeMode == ResizeMode.NoResize ? new Thickness(0) : new Thickness(6),
            // One line of real frame is what makes Windows draw the shadow.
            GlassFrameThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });

        void Colour() => ApplyColours(new WindowInteropHelper(window).Handle);

        window.SourceInitialized += (_, _) =>
        {
            Colour();
            if (maximizeButton is not null)
                HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)
                    ?.AddHook(new MaximizeButton(window, maximizeButton).Handle);
        };
        Appearance.Changed += Colour;
        window.Closed += (_, _) => Appearance.Changed -= Colour;

        // A maximised window is larger than the screen by its resize border: keep the content in.
        window.StateChanged += (_, _) =>
        {
            if (window.Content is FrameworkElement root)
            {
                root.Margin = window.WindowState == WindowState.Maximized
                    ? new Thickness(
                        SystemParameters.WindowResizeBorderThickness.Left + SystemParameters.FixedFrameVerticalBorderWidth)
                    : new Thickness(0);
            }
        };
    }

    /// <summary>Also used by the tray menu, which is not a WPF window.</summary>
    public static void ApplyColours(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
            return;

        // Ignored by Windows versions that do not know them.
        Set(handle, DwmDarkMode, Appearance.IsDark ? 1 : 0);
        Set(handle, DwmCornerPreference, DwmRoundCorners);

        if (System.Windows.Application.Current.TryFindResource("FieldBorderBrush") is SolidColorBrush { Color: var c })
            Set(handle, DwmBorderColor, c.R | c.G << 8 | c.B << 16);
    }

    private static void Set(IntPtr handle, int attribute, int value) =>
        _ = DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    /// <summary>
    /// Windows 11 offers its snap layouts only over a button that says it is the maximise button.
    /// Saying so also takes the mouse away from WPF, so hover and click are handled here.
    /// </summary>
    private sealed class MaximizeButton(Window window, FrameworkElement button)
    {
        public IntPtr Handle(IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (message)
            {
                case WmNcHitTest:
                    bool over = IsOver(lParam);
                    Look.SetIsHot(button, over);
                    if (!over)
                        break;
                    handled = true;
                    return HitMaximizeButton;

                case WmNcMouseLeave:
                    Look.SetIsHot(button, false);
                    break;

                case WmNcLeftDown when wParam == HitMaximizeButton:
                    handled = true;
                    break;

                case WmNcLeftUp when wParam == HitMaximizeButton:
                    handled = true;
                    Look.SetIsHot(button, false);
                    window.WindowState = window.WindowState == WindowState.Maximized
                        ? WindowState.Normal
                        : WindowState.Maximized;
                    break;
            }

            return IntPtr.Zero;
        }

        private bool IsOver(IntPtr position)
        {
            if (!button.IsVisible)
                return false;

            long packed = position.ToInt64();
            var screen = new System.Windows.Point((short)(packed & 0xFFFF), (short)(packed >> 16 & 0xFFFF));
            System.Windows.Point local = button.PointFromScreen(screen);
            return local.X >= 0 && local.Y >= 0 && local.X < button.ActualWidth && local.Y < button.ActualHeight;
        }
    }
}
