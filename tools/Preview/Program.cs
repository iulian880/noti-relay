using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NotiRelay;

/// <summary>
/// Draws the "send what you missed?" dialog with sample counts into a PNG:
/// <c>Preview recovery.png</c>, or <c>Preview recovery-dark.png dark</c>.
/// </summary>
internal static class Program
{
    // Twice the size on screen, so the picture stays sharp on high-resolution displays.
    private const double Scale = 2;

    // Only the dialog, with sample data: the tray app does not start and no source is opened.
    [STAThread]
    private static void Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        if (args.Length > 1 && args[1].Equals("dark", StringComparison.OrdinalIgnoreCase))
        {
            app.Resources.MergedDictionaries[0] = new ResourceDictionary
            {
                Source = new Uri("/NotiRelay;component/Interface/Themes/Dark.xaml", UriKind.Relative)
            };
        }

        var dialog = new MissedMessagesDialog(MissedMessages.LaunchPrompt(
            MissedMessages.Describe(1, 1, 0, null, new DateTime(2026, 12, 19))));
        var content = (FrameworkElement)dialog.Content;
        dialog.Content = null;

        // Windows 11 draws the real window's thin border and round corners.
        var border = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
        border.SetResourceReference(Border.BorderBrushProperty, "HairlineBrush");
        var window = new Grid { Children = { content, border } };

        // Outside its window the content no longer inherits the window's text settings.
        var frame = new ContentControl
        {
            Content = window,
            Width = dialog.Width,
            Foreground = dialog.Foreground,
            FontFamily = dialog.FontFamily,
            FontSize = dialog.FontSize,
            UseLayoutRounding = true
        };
        frame.Measure(new Size(dialog.Width, double.PositiveInfinity));
        frame.Arrange(new Rect(frame.DesiredSize));
        frame.UpdateLayout();

        content.Clip = new RectangleGeometry(new Rect(content.RenderSize), 8, 8);

        var image = new RenderTargetBitmap(
            (int)Math.Ceiling(frame.ActualWidth * Scale), (int)Math.Ceiling(frame.ActualHeight * Scale),
            96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        image.Render(frame);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using FileStream output = File.Create(args[0]);
        encoder.Save(output);
    }
}
