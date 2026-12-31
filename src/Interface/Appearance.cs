using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace NotiRelay;

public enum ThemeChoice
{
    /// <summary>Follows the colour mode chosen in Windows.</summary>
    Auto,
    Light,
    Dark
}

/// <summary>Light or dark: swaps the colour dictionary of the whole app while it runs.</summary>
internal static class Appearance
{
    private static ThemeChoice _choice;
    private static bool _following;

    public static bool IsDark { get; private set; }

    /// <summary>Raised after the colours changed, for what does not read them from WPF resources.</summary>
    public static event Action? Changed;

    public static void Choose(ThemeChoice choice)
    {
        _choice = choice;

        if (!_following)
        {
            _following = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General)
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(Refresh);
            };
        }

        Refresh();
    }

    private static void Refresh()
    {
        bool dark = _choice == ThemeChoice.Dark || (_choice == ThemeChoice.Auto && WindowsIsDark());

        if (dark == IsDark)
            return;

        IsDark = dark;
        System.Windows.Application app = System.Windows.Application.Current;

        // Eases the jump in brightness: a picture of the old colours fades out over the new ones.
        foreach (Window window in app.Windows)
            Dissolve(window);

        app.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/NotiRelay;component/Interface/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative)
        };

        Changed?.Invoke();
    }

    private static void Dissolve(Window window)
    {
        if (!SystemParameters.ClientAreaAnimation || !window.IsVisible ||
            window.Content is not Grid { ActualWidth: > 0, ActualHeight: > 0 } root)
            return;

        DpiScale dpi = VisualTreeHelper.GetDpi(root);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(root);

        var picture = new System.Windows.Controls.Image
        {
            Source = bitmap,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        Grid.SetRowSpan(picture, Math.Max(1, root.RowDefinitions.Count));
        Grid.SetColumnSpan(picture, Math.Max(1, root.ColumnDefinitions.Count));
        root.Children.Add(picture);
        Motion.Dissolve(picture, () => root.Children.Remove(picture));
    }

    private static bool WindowsIsDark()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return false;
        }
    }
}
