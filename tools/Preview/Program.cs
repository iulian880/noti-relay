using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NotiRelay;

internal static class Program
{
    // Render only the dialog with sample data. Do not start the tray app or open any delivery source.
    [STAThread]
    static void Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        var dialog = new MissedMessagesDialog(MissedMessages.LaunchPrompt(
            MissedMessages.Describe(1, 1, 0, null, new DateTime(2026, 12, 19))));
        var content = (UIElement)dialog.Content;
        dialog.Content = null;
        var frame = new System.Windows.Controls.Border
        {
            Background = dialog.Background,
            Child = content,
            Width = dialog.Width
        };
        frame.Measure(new Size(dialog.Width, double.PositiveInfinity));
        frame.Arrange(new Rect(frame.DesiredSize));
        frame.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(frame.ActualWidth * 2),
            (int)Math.Ceiling(frame.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        image.Render(frame);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(args[0]);
        encoder.Save(output);
    }
}
